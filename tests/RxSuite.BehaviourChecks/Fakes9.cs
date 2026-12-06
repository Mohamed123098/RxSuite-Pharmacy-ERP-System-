using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Forecasting;
using RxSuite.Domain.Forecasting;

// In-memory stand-in for the BRD 8.15 repository (15_Forecasting.sql). The tests feed it weekly sales
// and item context directly; it saves runs the way the procedure does (pending suggestions expire, an
// item accepted and not yet ordered is not suggested again).
partial class Db : IForecastRepository
{
    public List<(int Tenant, int Branch, WeeklySales Row)> FcSales = new();
    public List<(int Tenant, int Branch, ForecastItemContext Item)> FcItems = new();
    public List<(ForecastRun Run, int Id)> FcRuns = new();
    public Dictionary<(int Branch, int Item), List<ForecastWeekRow>> FcWeeks = new();
    public Dictionary<int, List<ItemStats>> FcStats = new();
    public List<ReorderSuggestion> Suggestions = new();
    public List<(int Supplier, int Item, int Lead, int Min, bool Preferred)> Terms = new();

    Task<IReadOnlyList<WeeklySales>> IForecastRepository.GetWeeklySalesAsync(int t, int b, DateOnly from, DateOnly to, int? item, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WeeklySales>>(FcSales.Where(x => x.Tenant == t && x.Branch == b && (item is null || x.Row.ItemId == item)
            && DateOnly.FromDateTime(x.Row.WeekStart) >= from && DateOnly.FromDateTime(x.Row.WeekStart) < to).Select(x => x.Row).ToList());
    Task<IReadOnlyList<ForecastItemContext>> IForecastRepository.GetItemContextAsync(int t, int b, DateOnly today, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ForecastItemContext>>(FcItems.Where(x => x.Tenant == t && x.Branch == b).Select(x => x.Item).ToList());
    Task<IReadOnlyList<SuggestionDecisionRow>> IForecastRepository.GetDecisionsAsync(int t, int b, DateTime since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SuggestionDecisionRow>>(Suggestions.Where(s => s.TenantId == t && s.BranchId == b && s.DecidedAtUtc >= since && s.FeedbackRatio is not null)
            .Select(s => new SuggestionDecisionRow { ItemId = s.ItemId, SuggestedBoxes = s.SuggestedBoxes, FinalBoxes = s.FinalBoxes, Status = s.Status, DecidedAtUtc = s.DecidedAtUtc!.Value }).ToList());

    Task<int> IForecastRepository.SaveRunAsync(ForecastRun run, IReadOnlyList<ItemForecast> forecasts, IReadOnlyList<ItemStats> stats, IReadOnlyList<ReorderSuggestion> suggestions, CancellationToken ct)
    {
        var id = FcRuns.Count + 1; FcRuns.Add((run, id));
        foreach (var k in FcWeeks.Keys.Where(k => k.Branch == run.BranchId).ToList()) FcWeeks.Remove(k);
        foreach (var f in forecasts) FcWeeks[(run.BranchId, f.ItemId)] = f.Weeks.Select(w => new ForecastWeekRow { WeekStart = w.WeekStart.ToDateTime(TimeOnly.MinValue), Quantity = (decimal)w.Quantity, Low = (decimal)w.Low, High = (decimal)w.High, SeasonalFactor = (decimal)w.SeasonalFactor, Events = string.Join(",", w.Events) }).ToList();
        FcStats[run.BranchId] = stats.ToList();
        foreach (var s in Suggestions.Where(s => s.TenantId == run.TenantId && s.BranchId == run.BranchId)) s.Expire();
        foreach (var s in suggestions.Where(n => !Suggestions.Any(o => o.BranchId == run.BranchId && o.ItemId == n.ItemId && o.IsApproved)))
        { s.AssignId(Suggestions.Count + 1); Suggestions.Add(s); }
        return Task.FromResult(id);
    }

    Task<IReadOnlyList<(int TenantId, int BranchId)>> IForecastRepository.GetBranchesDueAsync(DateTime since, int max, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(int, int)>>(FcItems.Select(x => (x.Tenant, x.Branch)).Distinct()
            .Where(k => !FcRuns.Any(r => r.Run.TenantId == k.Tenant && r.Run.BranchId == k.Branch && r.Run.RunAtUtc >= since)).Take(max).ToList());

    Task<ForecastRunRow?> IForecastRepository.GetLastRunAsync(int b, CancellationToken ct) => Task.FromResult(FcRuns.Where(r => r.Run.BranchId == b && r.Run.TenantId == Me.TenantId)
        .Select(r => new ForecastRunRow { Id = r.Id, RunAtUtc = r.Run.RunAtUtc, ModelVersion = r.Run.ModelVersion, Basis = r.Run.Basis, WeeksOfHistory = r.Run.WeeksOfHistory, HorizonWeeks = r.Run.HorizonWeeks, ItemsForecast = r.Run.ItemsForecast, Suggestions = r.Run.Suggestions, Wape = (decimal?)r.Run.Wape })
        .LastOrDefault());
    Task<IReadOnlyList<ForecastWeekRow>> IForecastRepository.GetForecastAsync(int b, int item, CancellationToken ct) => Task.FromResult<IReadOnlyList<ForecastWeekRow>>(FcWeeks.GetValueOrDefault((b, item)) ?? []);
    Task<IReadOnlyList<ItemStats>> IForecastRepository.GetStatsAsync(int b, int? item, CancellationToken ct) => Task.FromResult<IReadOnlyList<ItemStats>>((FcStats.GetValueOrDefault(b) ?? []).Where(s => item is null || s.ItemId == item).ToList());
    Task<IReadOnlyList<ReorderSuggestion>> IForecastRepository.GetSuggestionsAsync(int b, bool open, CancellationToken ct) => Task.FromResult<IReadOnlyList<ReorderSuggestion>>(Suggestions
        .Where(s => s.TenantId == Me.TenantId && s.BranchId == b && (!open || s.Status is SuggestionStatus.Pending or SuggestionStatus.Accepted or SuggestionStatus.Edited)).ToList());
    Task<IReadOnlyList<ReorderSuggestion>> IForecastRepository.GetSuggestionsByIdsAsync(IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<ReorderSuggestion>>(Suggestions.Where(s => ids.Contains(s.Id) && s.TenantId == Me.TenantId).ToList());
    Task IForecastRepository.UpdateSuggestionsAsync(IEnumerable<ReorderSuggestion> s, CancellationToken ct) => Task.CompletedTask;
    Task IForecastRepository.SetSupplierTermsAsync(int s, int i, int lead, int min, bool pref, CancellationToken ct) { Terms.Add((s, i, lead, min, pref)); return Task.CompletedTask; }
}
