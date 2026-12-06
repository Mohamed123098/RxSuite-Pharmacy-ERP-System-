using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Reports;
using RxSuite.Domain.Reports;
using RxSuite.Domain.Sales;

// In-memory stand-ins for the BRD 8.14 repositories (14_Reports.sql). The sales report and the KPIs are
// computed from the in-memory receipts the same way the SQL does (BR-REP-2: line total without VAT minus
// the cost of the batches sold); other library reports return no rows.
partial class Db : IReportRepository, IReportScheduleRepository
{
    public List<ReportArguments> ReportCalls = new(); public List<ReportSchedule> Schedules = new();

    IEnumerable<(Sale S, SaleLine L)> SoldLines(int tenantId, IReadOnlyList<int>? branches, DateTime from, DateTime to) =>
        Sales.Where(s => s.TenantId == tenantId && (branches is null || branches.Contains(s.BranchId)) && s.SoldAtUtc >= from && s.SoldAtUtc < to)
             .SelectMany(s => s.Lines.Select(l => (s, l)));
    static decimal CostOf(SaleLine l) => Math.Round(l.Allocations.Sum(a => a.Quantity * a.UnitCost), 2);

    KpiRow Kpi(string period, IEnumerable<(Sale S, SaleLine L)> lines) { var x = lines.ToList(); return new KpiRow { Period = period, Sales = x.Sum(v => v.L.LineTotal), NetSales = x.Sum(v => v.L.LineTotal - v.L.VatAmount), Cost = x.Sum(v => CostOf(v.L)), Transactions = x.Select(v => v.S.Id).Distinct().Count() }; }

    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> IReportRepository.RunAsync(string procedure, ReportArguments a, CancellationToken ct)
    {
        ReportCalls.Add(a);
        if (procedure != "dbo.usp_Report_Lib_Sales") return Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>([]);
        var rows = SoldLines(Me.TenantId, a.BranchIds, a.FromUtc!.Value, a.ToUtc!.Value).Where(v => a.ItemId is null || v.L.ItemId == a.ItemId)
            .GroupBy(v => a.GroupBy == "branch" ? Branches.First(b => b.Id == v.S.BranchId).NameEn : v.L.ItemName)
            .Select(g => { var net = g.Sum(v => v.L.LineTotal - v.L.VatAmount); var cost = g.Sum(v => CostOf(v.L));
                return (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["GroupName"] = g.Key, ["Transactions"] = g.Select(v => v.S.Id).Distinct().Count(),
                    ["Units"] = g.Sum(v => v.L.Quantity * v.L.BaseUnitsPerUnit), ["Sales"] = g.Sum(v => v.L.LineTotal), ["Discount"] = g.Sum(v => v.L.Quantity * v.L.UnitPrice - v.L.LineTotal), ["Returns"] = 0m,
                    ["NetSales"] = net, ["Cost"] = cost, ["Profit"] = net - cost, ["MarginPercent"] = net == 0 ? 0m : Math.Round(100 * (net - cost) / net, 2) }; })
            .OrderByDescending(r => (decimal)r["Sales"]!).ToList();
        return Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>(rows);
    }

    Task<DashboardData> IReportRepository.GetDashboardAsync(IReadOnlyList<int> branchIds, DashboardWindow w, CancellationToken ct)
    {
        ReportCalls.Add(new ReportArguments(branchIds, w.MonthFromUtc, w.TodayToUtc, null, null, w.Today, null, null, null, null, null));
        var month = SoldLines(Me.TenantId, branchIds, w.MonthFromUtc, w.TodayToUtc).ToList();
        var today = month.Where(v => v.S.SoldAtUtc >= w.TodayFromUtc).ToList();
        return Task.FromResult(new DashboardData([Kpi("Today", today), Kpi("Month", month)],
            today.GroupBy(v => RxSuite.Domain.Common.CairoTime.ToLocal(v.S.SoldAtUtc).Hour).Select(g => new HourRow { Hour = g.Key, Sales = g.Sum(v => v.L.LineTotal), Transactions = g.Select(v => v.S.Id).Distinct().Count() }).OrderBy(h => h.Hour).ToList(),
            month.GroupBy(v => v.L.ItemId).Select(g => new TopItemRow { ItemId = g.Key, ItemName = g.First().L.ItemName, Units = g.Sum(v => v.L.Quantity * v.L.BaseUnitsPerUnit), Sales = g.Sum(v => v.L.LineTotal), Profit = g.Sum(v => v.L.LineTotal - v.L.VatAmount - CostOf(v.L)) }).OrderByDescending(t => t.Sales).Take(10).ToList(),
            Branches.Where(b => branchIds.Contains(b.Id)).Select(b => new BranchRow { BranchId = b.Id, BranchName = b.NameEn, Sales = month.Where(v => v.S.BranchId == b.Id).Sum(v => v.L.LineTotal) }).ToList(),
            new AlertsRow { StockValue = Batches.Where(x => branchIds.Contains(x.BranchId)).Sum(x => x.Quantity * x.UnitCost) }));
    }

    public AlertsRow SummaryAlerts = new() { LowStockItems = 4, NearExpiryValue = 1250.5m, EtaPending = 2 };
    Task<SummaryData> IReportRepository.GetSummaryAsync(int tenantId, IReadOnlyList<int>? branchIds, ReportPeriod p, DateOnly today, DateOnly until, CancellationToken ct)
    {
        var lines = SoldLines(tenantId, branchIds, p.FromUtc, p.ToUtc).ToList();
        var top = lines.GroupBy(v => v.L.ItemName).OrderByDescending(g => g.Sum(v => v.L.LineTotal)).FirstOrDefault();
        return Task.FromResult(new SummaryData(Kpi("Summary", lines), lines.Sum(v => v.L.Quantity * v.L.UnitPrice - v.L.LineTotal),
            top is null ? null : new SummaryTopItem(top.Key, top.Sum(v => v.L.Quantity), top.Sum(v => v.L.LineTotal)), SummaryAlerts));
    }

    Task<int> IReportScheduleRepository.AddAsync(ReportSchedule s, CancellationToken ct) { s.AssignId(Schedules.Count + 1); Schedules.Add(s); return Task.FromResult(s.Id); }
    Task<ReportSchedule?> IReportScheduleRepository.GetAsync(int id, CancellationToken ct) => Task.FromResult(Schedules.FirstOrDefault(s => s.Id == id && s.TenantId == Me.TenantId));
    Task<IReadOnlyList<ReportSchedule>> IReportScheduleRepository.GetAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ReportSchedule>>(Schedules.Where(s => s.TenantId == Me.TenantId).ToList());
    Task<IReadOnlyList<ReportSchedule>> IReportScheduleRepository.GetDueAsync(DateTime now, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<ReportSchedule>>(Schedules.Where(s => s.IsDue(now)).OrderBy(s => s.NextRunAtUtc).Take(max).ToList());
    Task IReportScheduleRepository.UpdateAsync(ReportSchedule s, CancellationToken ct) => Task.CompletedTask;
}
