using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Reports;

// USE CASE (BRD 8.14 REP-01, REP-02): the owner's dashboard — today and the month so far, sales by hour,
// the top items, the branches side by side and the things that need attention. One query, so a phone
// gets the whole page in one call (REP-10).

#region Models

/// <summary>The Cairo day and month the dashboard covers, in UTC.</summary>
public sealed record DashboardWindow(DateTime TodayFromUtc, DateTime TodayToUtc, DateTime MonthFromUtc, DateOnly Today, DateOnly NearExpiryUntil);

public sealed class KpiRow
{
    public string Period { get; set; } = string.Empty;
    public decimal Sales { get; set; }
    public decimal Returns { get; set; }
    public decimal NetSales { get; set; }
    public decimal Cost { get; set; }
    public int Transactions { get; set; }
}

public sealed class HourRow
{
    public int Hour { get; set; }
    public decimal Sales { get; set; }
    public int Transactions { get; set; }
}

public sealed class TopItemRow
{
    public int ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public int Units { get; set; }
    public decimal Sales { get; set; }
    public decimal Profit { get; set; }
}

public sealed class BranchRow
{
    public int BranchId { get; set; }
    public string BranchName { get; set; } = string.Empty;
    public decimal Sales { get; set; }
    public decimal Profit { get; set; }
    public int Transactions { get; set; }
}

public sealed class AlertsRow
{
    public decimal StockValue { get; set; }
    public decimal NearExpiryValue { get; set; }
    public int LowStockItems { get; set; }

    /// <summary>e-Receipts not yet accepted by the ETA (draft, queued, submitted or invalid).</summary>
    public int EtaPending { get; set; }
    public decimal InsuranceOutstanding { get; set; }
}

public sealed record DashboardData(IReadOnlyList<KpiRow> Kpis, IReadOnlyList<HourRow> ByHour, IReadOnlyList<TopItemRow> TopItems,
    IReadOnlyList<BranchRow> Branches, AlertsRow Alerts);

public sealed record SummaryTopItem(string ItemName, int Units, decimal Sales);

public sealed record SummaryData(KpiRow Figures, decimal Discounts, SummaryTopItem? TopItem, AlertsRow Alerts);

/// <summary>BR-REP-2: profit is net sales (without VAT, after returns) minus the cost of what was sold.</summary>
public sealed record KpiDto(decimal Sales, decimal Returns, decimal NetSales, decimal GrossProfit, decimal MarginPercent, int Transactions,
    decimal AverageBasket)
{
    public static KpiDto From(KpiRow? r)
    {
        if (r is null) return new KpiDto(0, 0, 0, 0, 0, 0, 0);
        var profit = r.NetSales - r.Cost;
        return new KpiDto(r.Sales, r.Returns, r.NetSales, profit, r.NetSales == 0 ? 0 : Money.Round(100 * profit / r.NetSales),
            r.Transactions, r.Transactions == 0 ? 0 : Money.Round(r.Sales / r.Transactions));
    }
}

public sealed record DashboardDto(DateOnly Today, IReadOnlyList<int> BranchIds, KpiDto TodayFigures, KpiDto MonthToDate,
    IReadOnlyList<HourRow> SalesByHour, IReadOnlyList<TopItemRow> TopItems, IReadOnlyList<BranchRow> Branches, AlertsRow Alerts,
    DateTime GeneratedAtUtc);

#endregion

#region Query: the dashboard

/// <param name="BranchId">One branch, or empty for every branch the user may see (BR-REP-1).</param>
[RequiresPermission(Permissions.ReportsDashboard)]
public sealed record GetDashboardQuery(int? BranchId = null) : IQuery<DashboardDto>;

internal sealed class GetDashboardHandler(IReportRepository reports, IPlatformRepository platform, ICurrentUser currentUser, IClock clock,
    BusinessRules rules) : IRequestHandler<GetDashboardQuery, DashboardDto>
{
    public async Task<Result<DashboardDto>> HandleAsync(GetDashboardQuery q, CancellationToken ct)
    {
        var scope = await ReportScope.ResolveAsync(q.BranchId, platform, currentUser, ct);
        if (scope.IsFailure) return scope.Error;

        var today = clock.Today;
        var window = new DashboardWindow(CairoTime.StartOfDayUtc(today), CairoTime.StartOfDayUtc(today.AddDays(1)),
            CairoTime.StartOfDayUtc(new DateOnly(today.Year, today.Month, 1)), today, today.AddDays(rules.Inventory.NearExpiryDays));
        var data = await reports.GetDashboardAsync(scope.Value, window, ct);

        return new DashboardDto(today, scope.Value, KpiDto.From(data.Kpis.FirstOrDefault(k => k.Period == "Today")),
            KpiDto.From(data.Kpis.FirstOrDefault(k => k.Period == "Month")), data.ByHour, data.TopItems, data.Branches, data.Alerts, clock.UtcNow);
    }
}

#endregion
