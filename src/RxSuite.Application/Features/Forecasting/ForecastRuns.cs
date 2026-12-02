using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Forecasting;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Forecasting;

// USE CASES (BRD 8.15): a forecast run for a branch — at night for every branch, or on demand. It reads
// the weekly sales, learns each category's seasons, forecasts each item, classifies it and turns the
// result into reorder suggestions for a user to decide (BR-AI-2).

#region The run

internal static class BranchForecast
{
    public static async Task<ForecastRun> RunAsync(int tenantId, int branchId, DateTime nowUtc, int horizonWeeks, IForecastRepository repo,
        BusinessRules rules, CancellationToken ct)
    {
        var r = rules.Forecasting;
        var today = CairoTime.DateOf(nowUtc);
        var thisWeek = ForecastWeek.StartOf(today);   // not complete yet: history stops the week before
        var sales = await repo.GetWeeklySalesAsync(tenantId, branchId, thisWeek.AddDays(-7 * r.MaxHistoryWeeks), thisWeek, null, ct);
        var items = await repo.GetItemContextAsync(tenantId, branchId, today, ct);
        var decisions = await repo.GetDecisionsAsync(tenantId, branchId, nowUtc.AddDays(-180), ct);

        // Weekly series per item, from its first week with a sale to the last complete week.
        var byItem = sales.GroupBy(s => s.ItemId).ToDictionary(g => g.Key, g => g.ToDictionary(s => DateOnly.FromDateTime(s.WeekStart), s => (double)s.Units));
        var branchFirst = sales.Count == 0 ? thisWeek : DateOnly.FromDateTime(sales.Min(s => s.WeekStart));
        var branchWeeks = (thisWeek.DayNumber - branchFirst.DayNumber) / 7;
        var hasHistory = branchWeeks >= r.MinHistoryWeeks;   // BR-AI-1

        (DateOnly First, double[] Series) SeriesOf(int itemId)
        {
            var weeks = byItem[itemId];
            var first = weeks.Keys.Min();
            var n = (thisWeek.DayNumber - first.DayNumber) / 7;
            return (first, Enumerable.Range(0, n).Select(t => weeks.GetValueOrDefault(first.AddDays(7 * t))).ToArray());
        }

        // AI-02: seasons per category, learned from all the category's items together.
        var categoryOf = items.ToDictionary(i => i.ItemId, i => i.CategoryKey);
        var profiles = new Dictionary<string, SeasonalProfile>();
        foreach (var category in byItem.Keys.GroupBy(id => categoryOf.GetValueOrDefault(id, "OTHER")))
        {
            var totals = new double[branchWeeks];
            foreach (var id in category)
                foreach (var (week, units) in byItem[id])
                    totals[(week.DayNumber - branchFirst.DayNumber) / 7] += units;
            profiles[category.Key] = DemandForecaster.LearnProfile(totals, branchFirst);
        }

        var options = new ForecastOptions(HorizonWeeks: horizonWeeks, MinHistoryWeeks: r.MinHistoryWeeks);
        var forecasts = new Dictionary<int, ItemForecast>();
        if (hasHistory)
            foreach (var id in byItem.Keys)
            {
                var (first, series) = SeriesOf(id);
                if (DemandForecaster.Forecast(id, series, first, profiles.GetValueOrDefault(categoryOf.GetValueOrDefault(id, "OTHER"), SeasonalProfile.None),
                        options) is { } f)
                    forecasts[id] = f;
            }

        // AI-04: ABC by sales value, XYZ by weekly variability over the last half year, dead and slow stock.
        var abc = StockClassifier.Abc(items.Select(i => (i.ItemId, i.SalesValue)));
        var stats = items.Select(i =>
        {
            var series = byItem.ContainsKey(i.ItemId) ? SeriesOf(i.ItemId).Series : [];
            var recent = series.TakeLast(26).ToList();
            var (xyz, cv) = StockClassifier.Xyz(recent);
            var average = series.Length == 0 ? 0 : series.TakeLast(13).Average();
            var (dead, slow, cover) = StockClassifier.Movement(i.OnHandUnits, i.LastSoldAtUtc, average, nowUtc, r.DeadStockDays, r.SlowCoverDays);
            var f = forecasts.GetValueOrDefault(i.ItemId);
            return new ItemStats
            {
                ItemId = i.ItemId, ItemName = i.ItemName, Method = f?.Method, WeeksOfHistory = series.Length, AverageWeekly = (decimal)Math.Round(average, 2),
                Cv = (decimal?)cv, Mape = (decimal?)f?.Mape, Wape = (decimal?)f?.Wape, Abc = abc.GetValueOrDefault(i.ItemId, AbcClass.C), Xyz = xyz,
                IsDead = dead, IsSlow = slow, DaysOfCover = (decimal?)cover, OnHandUnits = i.OnHandUnits, StockValue = i.StockValue,
                SalesValue = i.SalesValue, LastSoldAtUtc = i.LastSoldAtUtc
            };
        }).ToList();

        // AI-03 with AI-06's feedback.
        var feedback = decisions.GroupBy(d => d.ItemId).ToDictionary(g => g.Key,
            g => ReorderSuggestion.BiasFrom(g.OrderBy(d => d.DecidedAtUtc)
                .Select(d => d.Status == SuggestionStatus.Rejected ? 0 : (double)(d.FinalBoxes ?? d.SuggestedBoxes) / Math.Max(1, d.SuggestedBoxes)).ToList()));
        var suggestions = new List<ReorderSuggestion>();
        foreach (var i in items.Where(i => i.UnitsPerBox > 0))
        {
            var (bias, count) = feedback.GetValueOrDefault(i.ItemId, (1, 0));
            var input = new ReorderInput(i.ItemId, i.ItemName, i.UnitsPerBox, i.OnHandUnits, i.OnOrderUnits, i.MinStock, i.MaxStock,
                i.LeadTimeDays ?? r.DefaultLeadTimeDays, r.ReviewDays, Math.Max(1, i.MinOrderBoxes ?? 1), forecasts.GetValueOrDefault(i.ItemId), bias, count);
            if (ReorderPlanner.Plan(input, r.ServiceLevelZ, hasHistory) is { } plan)
                suggestions.Add(ReorderSuggestion.Create(tenantId, branchId, i.ItemName, i.SupplierId, plan, input, i.LastCostPerBox ?? 0, nowUtc));
        }

        var scored = stats.Where(s => s.Wape is not null && s.SalesValue > 0).ToList();
        double? wape = scored.Count == 0 ? null
            : Math.Round((double)(scored.Sum(s => s.Wape!.Value * s.SalesValue) / scored.Sum(s => s.SalesValue)), 1);
        var run = new ForecastRun(tenantId, branchId, nowUtc, DemandForecaster.ModelVersion, hasHistory ? SuggestionBasis.Forecast : SuggestionBasis.MinMax,
            branchWeeks, horizonWeeks, forecasts.Count, suggestions.Count, wape);
        await repo.SaveRunAsync(run, forecasts.Values.ToList(), stats, suggestions, ct);
        return run;
    }
}

#endregion

#region Commands

/// <summary>Runs the forecast of a branch now (after a big receipt, or to see the effect of new terms).</summary>
[RequiresPermission(Permissions.AiForecast)]
public sealed record RunForecastCommand(int BranchId, int? HorizonWeeks = null) : ICommand<ForecastRun>;

internal sealed class RunForecastHandler(IForecastRepository repo, ICurrentUser currentUser, IClock clock, BusinessRules rules, IAuditTrail audit)
    : IRequestHandler<RunForecastCommand, ForecastRun>
{
    public async Task<Result<ForecastRun>> HandleAsync(RunForecastCommand c, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(c.BranchId)) return Errors.BranchNotAllowed;
        var horizon = c.HorizonWeeks ?? rules.Forecasting.HorizonWeeks;
        if (horizon is < 4 or > 12) return Error.Validation("Forecast.Horizon", "Forecast 4 to 12 weeks ahead.");

        var run = await BranchForecast.RunAsync(currentUser.TenantId, c.BranchId, clock.UtcNow, horizon, repo, rules, ct);
        await audit.RecordAsync("Forecasting", "ForecastRun", c.BranchId, newValue: $"{run.Basis}, {run.ItemsForecast} item(s), {run.Suggestions} suggestion(s)",
            branchId: c.BranchId, ct: ct);
        return run;
    }
}

/// <summary>The nightly job: every dispensing branch not run today. Each run is its own unit, so one failure does not stop the rest.</summary>
[NoUserRequired]
public sealed record RunDueForecastsCommand(int Max = 200) : ICommand<int>;

internal sealed class RunDueForecastsHandler(IForecastRepository repo, IClock clock, BusinessRules rules) : IRequestHandler<RunDueForecastsCommand, int>
{
    public async Task<Result<int>> HandleAsync(RunDueForecastsCommand c, CancellationToken ct)
    {
        var due = await repo.GetBranchesDueAsync(clock.UtcNow.AddHours(-20), c.Max, ct);
        foreach (var (tenantId, branchId) in due)
            await BranchForecast.RunAsync(tenantId, branchId, clock.UtcNow, rules.Forecasting.HorizonWeeks, repo, rules, ct);
        return due.Count;
    }
}

#endregion
