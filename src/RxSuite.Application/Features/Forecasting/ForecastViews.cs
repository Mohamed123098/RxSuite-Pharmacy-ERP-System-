using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Forecasting;
using RxSuite.Domain.Identity;

namespace RxSuite.Application.Features.Forecasting;

// QUERIES (BRD 8.15 main screens): the forecast view per item and the ABC/XYZ analysis with dead and
// slow stock (US-AI-2).

#region Forecast view per item (AI-01, AI-05)

[RequiresPermission(Permissions.AiForecast)]
public sealed record GetItemForecastQuery(int BranchId, int ItemId) : IQuery<ItemForecastDto>;

internal sealed class GetItemForecastHandler(IForecastRepository repo, ICurrentUser currentUser, IClock clock)
    : IRequestHandler<GetItemForecastQuery, ItemForecastDto>
{
    public async Task<Result<ItemForecastDto>> HandleAsync(GetItemForecastQuery q, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(q.BranchId)) return Errors.BranchNotAllowed;

        var stats = (await repo.GetStatsAsync(q.BranchId, q.ItemId, ct)).FirstOrDefault();
        var forecast = await repo.GetForecastAsync(q.BranchId, q.ItemId, ct);
        if (stats is null && forecast.Count == 0) return Errors.NotFound("Forecast", q.ItemId);

        // The last 26 complete weeks, zeros included, next to the forecast.
        var thisWeek = ForecastWeek.StartOf(CairoTime.DateOf(clock.UtcNow));
        var from = thisWeek.AddDays(-7 * 26);
        var sold = (await repo.GetWeeklySalesAsync(currentUser.TenantId, q.BranchId, from, thisWeek, q.ItemId, ct))
            .ToDictionary(s => DateOnly.FromDateTime(s.WeekStart), s => s.Units);
        var history = Enumerable.Range(0, 26).Select(t => from.AddDays(7 * t)).Select(w => new ActualWeek(w, sold.GetValueOrDefault(w))).ToList();

        return new ItemForecastDto(q.BranchId, q.ItemId, stats?.ItemName ?? string.Empty, await repo.GetLastRunAsync(q.BranchId, ct), stats, history,
            forecast);
    }
}

#endregion

#region ABC/XYZ analysis, dead and slow stock (AI-04, US-AI-2)

[RequiresPermission(Permissions.AiForecast)]
public sealed record GetStockAnalysisQuery(int BranchId, AbcClass? Abc = null, XyzClass? Xyz = null, bool DeadOnly = false, bool SlowOnly = false)
    : IQuery<StockAnalysisDto>;

internal sealed class GetStockAnalysisHandler(IForecastRepository repo, ICurrentUser currentUser) : IRequestHandler<GetStockAnalysisQuery, StockAnalysisDto>
{
    public async Task<Result<StockAnalysisDto>> HandleAsync(GetStockAnalysisQuery q, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(q.BranchId)) return Errors.BranchNotAllowed;

        var all = await repo.GetStatsAsync(q.BranchId, null, ct);
        var matrix = (from a in Enum.GetValues<AbcClass>()
                      from x in Enum.GetValues<XyzClass>()
                      let cell = all.Where(s => s.Abc == a && s.Xyz == x).ToList()
                      select new AbcXyzCell(a, x, cell.Count, cell.Sum(s => s.SalesValue), cell.Sum(s => s.StockValue))).ToList();
        var items = all.Where(s => (q.Abc is null || s.Abc == q.Abc) && (q.Xyz is null || s.Xyz == q.Xyz) && (!q.DeadOnly || s.IsDead) && (!q.SlowOnly || s.IsSlow))
            .OrderByDescending(s => s.IsDead).ThenByDescending(s => s.StockValue).ToList();

        return new StockAnalysisDto(q.BranchId, await repo.GetLastRunAsync(q.BranchId, ct), matrix, all.Count(s => s.IsDead),
            all.Where(s => s.IsDead).Sum(s => s.StockValue), all.Count(s => s.IsSlow), all.Where(s => s.IsSlow).Sum(s => s.StockValue), items);
    }
}

#endregion
