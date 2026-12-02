using System.Globalization;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Forecasting;
using RxSuite.Domain.Common;
using RxSuite.Domain.Forecasting;
using RxSuite.Infrastructure.Persistence.Connection;

namespace RxSuite.Infrastructure.Persistence.Repositories;

// REPOSITORY for BRD 8.15 (15_Forecasting.sql). Runs use the tenant they are given (the nightly job has
// no user); the screens use the current user's tenant.

internal sealed class ForecastRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IForecastRepository
{
    #region A run

    public Task<IReadOnlyList<WeeklySales>> GetWeeklySalesAsync(int tenantId, int branchId, DateOnly fromWeek, DateOnly toWeekExclusive, int? itemId,
        CancellationToken ct) =>
        QueryAsync<WeeklySales>("dbo.usp_Forecast_GetWeeklySales", new
        {
            TenantId = tenantId, BranchId = branchId, FromUtc = CairoTime.StartOfDayUtc(fromWeek), ToUtc = CairoTime.StartOfDayUtc(toWeekExclusive),
            ItemId = itemId
        }, ct);

    public Task<IReadOnlyList<ForecastItemContext>> GetItemContextAsync(int tenantId, int branchId, DateOnly today, CancellationToken ct) =>
        QueryAsync<ForecastItemContext>("dbo.usp_Forecast_GetItemContext", new
        {
            TenantId = tenantId, BranchId = branchId, Today = today, SalesFromUtc = CairoTime.StartOfDayUtc(today.AddDays(-364))
        }, ct);

    public Task<IReadOnlyList<SuggestionDecisionRow>> GetDecisionsAsync(int tenantId, int branchId, DateTime sinceUtc, CancellationToken ct) =>
        QueryAsync<SuggestionDecisionRow>("dbo.usp_Forecast_GetDecisions", new { TenantId = tenantId, BranchId = branchId, SinceUtc = sinceUtc }, ct);

    public Task<int> SaveRunAsync(ForecastRun run, IReadOnlyList<ItemForecast> forecasts, IReadOnlyList<ItemStats> stats,
        IReadOnlyList<ReorderSuggestion> suggestions, CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_Forecast_SaveRun", new
        {
            run.TenantId, run.BranchId, run.RunAtUtc, run.ModelVersion, Basis = (byte)run.Basis, run.WeeksOfHistory, run.HorizonWeeks, run.ItemsForecast,
            run.Suggestions, Wape = (decimal?)run.Wape,
            ForecastsJson = Json(forecasts.SelectMany(f => f.Weeks.Select(w => new
            {
                f.ItemId, Method = (byte)f.Method, WeekStart = w.WeekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), w.Quantity, w.Low,
                w.High, w.SeasonalFactor, Events = string.Join(",", w.Events)
            }))),
            StatsJson = Json(stats.Select(s => new
            {
                s.ItemId, s.ItemName, Method = (byte?)s.Method, s.WeeksOfHistory, s.AverageWeekly, s.Cv, s.Mape, s.Wape, Abc = (byte)s.Abc, Xyz = (byte)s.Xyz,
                s.IsDead, s.IsSlow, s.DaysOfCover, s.OnHandUnits, s.StockValue, s.SalesValue, LastSoldAt = Text(s.LastSoldAtUtc)
            })),
            SuggestionsJson = Json(suggestions.Select(s => new
            {
                s.ItemId, s.ItemName, s.SupplierId, Basis = (byte)s.Basis, s.ForecastUnits, s.SafetyStockUnits, s.OnHandUnits, s.OnOrderUnits, s.UnitsPerBox,
                s.SuggestedBoxes, s.UnitCost, s.ReasonEn, s.ReasonAr
            }))
        }, ct);

    public async Task<IReadOnlyList<(int TenantId, int BranchId)>> GetBranchesDueAsync(DateTime noRunSinceUtc, int max, CancellationToken ct) =>
        (await QueryAsync<BranchRow>("dbo.usp_Forecast_GetBranchesDue", new { NoRunSinceUtc = noRunSinceUtc, Max = max }, ct))
            .Select(r => (r.TenantId, r.BranchId)).ToList();

    #endregion

    #region Screens

    public Task<ForecastRunRow?> GetLastRunAsync(int branchId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<ForecastRunRow>("dbo.usp_Forecast_GetLastRun", Scoped(new { BranchId = branchId }), ct);

    public Task<IReadOnlyList<ForecastWeekRow>> GetForecastAsync(int branchId, int itemId, CancellationToken ct) =>
        QueryAsync<ForecastWeekRow>("dbo.usp_Forecast_GetItemWeeks", Scoped(new { BranchId = branchId, ItemId = itemId }), ct);

    public Task<IReadOnlyList<ItemStats>> GetStatsAsync(int branchId, int? itemId, CancellationToken ct) =>
        QueryAsync<ItemStats>("dbo.usp_Forecast_GetStats", Scoped(new { BranchId = branchId, ItemId = itemId }), ct);

    public Task<IReadOnlyList<ReorderSuggestion>> GetSuggestionsAsync(int branchId, bool openOnly, CancellationToken ct) =>
        QueryAsync<ReorderSuggestion>("dbo.usp_ReorderSuggestion_GetMany", Scoped(new
        {
            BranchId = branchId, IdsJson = (string?)null, OpenOnly = openOnly, SinceUtc = DateTime.UtcNow.AddDays(-30)
        }), ct);

    public Task<IReadOnlyList<ReorderSuggestion>> GetSuggestionsByIdsAsync(IEnumerable<int> ids, CancellationToken ct) =>
        QueryAsync<ReorderSuggestion>("dbo.usp_ReorderSuggestion_GetMany", Scoped(new
        {
            BranchId = (int?)null, IdsJson = Json(ids.Distinct()), OpenOnly = false, SinceUtc = (DateTime?)null
        }), ct);

    public Task UpdateSuggestionsAsync(IEnumerable<ReorderSuggestion> suggestions, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_ReorderSuggestion_UpdateMany", Scoped(new
        {
            SuggestionsJson = Json(suggestions.Select(s => new
            {
                s.Id, Status = (byte)s.Status, s.SupplierId, s.UnitCost, s.FinalBoxes, s.DecidedBy, DecidedAt = Text(s.DecidedAtUtc), s.DecisionNote,
                s.PurchaseOrderId
            }))
        }), ct);

    public Task SetSupplierTermsAsync(int supplierId, int itemId, int leadTimeDays, int minOrderBoxes, bool isPreferred, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_SupplierItemTerms_Upsert", Scoped(new
        {
            SupplierId = supplierId, ItemId = itemId, LeadTimeDays = leadTimeDays, MinOrderBoxes = minOrderBoxes, IsPreferred = isPreferred
        }), ct);

    #endregion

    private static string? Text(DateTime? utc) => utc?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    private sealed class BranchRow
    {
        public int TenantId { get; set; }
        public int BranchId { get; set; }
    }
}
