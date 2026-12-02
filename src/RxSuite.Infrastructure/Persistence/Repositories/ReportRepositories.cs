using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Reports;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Reports;
using RxSuite.Infrastructure.Persistence.Connection;

namespace RxSuite.Infrastructure.Persistence.Repositories;

// REPOSITORIES for BRD 8.14 (14_Reports.sql).

#region Reports

internal sealed class ReportRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IReportRepository
{
    /// <summary>
    /// Library reports share one parameter list (see 14_Reports.sql), so any of them runs from here. The
    /// procedure name comes from <see cref="ReportCatalogue"/>, never from a request.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> RunAsync(string procedure, ReportArguments a, CancellationToken ct)
    {
        if (ReportCatalogue.All.All(r => r.Procedure != procedure)) throw new InvalidOperationException($"{procedure} is not a library report.");

        var rows = await QueryAsync<dynamic>(procedure, Scoped(new
        {
            BranchIdsJson = Json(a.BranchIds), a.FromUtc, a.ToUtc, a.FromDate, a.ToDate, a.Today, a.GroupBy, a.ItemId, a.SupplierId, a.CashierId,
            a.Days
        }), ct);
        return rows.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>((IDictionary<string, object?>)r,
            StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Result sets: 1 KPIs, 2 by hour, 3 top items, 4 branches, 5 alerts.</summary>
    public Task<DashboardData> GetDashboardAsync(IReadOnlyList<int> branchIds, DashboardWindow w, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_Report_Dashboard", Scoped(new
        {
            BranchIdsJson = Json(branchIds), w.TodayFromUtc, w.TodayToUtc, w.MonthFromUtc, w.Today, w.NearExpiryUntil
        }), async grid => new DashboardData(
            (await grid.ReadAsync<KpiRow>()).ToList(),
            (await grid.ReadAsync<HourRow>()).ToList(),
            (await grid.ReadAsync<TopItemRow>()).ToList(),
            (await grid.ReadAsync<BranchRow>()).ToList(),
            await grid.ReadSingleAsync<AlertsRow>()), ct);

    /// <summary>Result sets: 1 figures (with discounts), 2 the top item, 3 alerts. The tenant is explicit (no user).</summary>
    public Task<SummaryData> GetSummaryAsync(int tenantId, IReadOnlyList<int>? branchIds, ReportPeriod period, DateOnly today,
        DateOnly nearExpiryUntil, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_Report_Summary", new
        {
            TenantId = tenantId, BranchIdsJson = branchIds is null ? null : Json(branchIds), period.FromUtc, period.ToUtc, Today = today,
            NearExpiryUntil = nearExpiryUntil
        }, async grid =>
        {
            var figures = await grid.ReadSingleAsync<SummaryRow>();
            var top = await grid.ReadSingleOrDefaultAsync<TopRow>();
            var alerts = await grid.ReadSingleAsync<AlertsRow>();
            return new SummaryData(new KpiRow
            {
                Period = "Summary", Sales = figures.Sales, Returns = figures.Returns, NetSales = figures.NetSales, Cost = figures.Cost,
                Transactions = figures.Transactions
            }, figures.Discounts, top is null ? null : new SummaryTopItem(top.ItemName, top.Units, top.Sales), alerts);
        }, ct);

    private sealed class SummaryRow
    {
        public decimal Sales { get; set; }
        public decimal Returns { get; set; }
        public decimal NetSales { get; set; }
        public decimal Cost { get; set; }
        public int Transactions { get; set; }
        public decimal Discounts { get; set; }
    }

    private sealed class TopRow
    {
        public string ItemName { get; set; } = string.Empty;
        public int Units { get; set; }
        public decimal Sales { get; set; }
    }
}

#endregion

#region Report schedules

internal sealed class ReportScheduleRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IReportScheduleRepository
{
    public async Task<int> AddAsync(ReportSchedule s, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_ReportSchedule_Insert", Scoped(new
        {
            s.Name, Report = (byte)s.Report, Frequency = (byte)s.Frequency, s.LocalMinutes, s.DayOfWeek, s.DayOfMonth, s.BranchId,
            Channel = (byte)s.Channel, s.IsActive, s.CreatedBy, s.CreatedAtUtc, s.NextRunAtUtc, RecipientsJson = Json(s.Recipients)
        }), ct);
        s.AssignId(id);
        return id;
    }

    public async Task<ReportSchedule?> GetAsync(int scheduleId, CancellationToken ct) =>
        (await ReadAsync(Scoped(new { ScheduleId = scheduleId }), ct)).SingleOrDefault();

    public Task<IReadOnlyList<ReportSchedule>> GetAllAsync(CancellationToken ct) => ReadAsync(Scoped(), ct);

    public Task<IReadOnlyList<ReportSchedule>> GetDueAsync(DateTime nowUtc, int max, CancellationToken ct) =>
        ReadAsync(new { DueBeforeUtc = nowUtc, Max = max }, ct);

    public Task UpdateAsync(ReportSchedule s, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_ReportSchedule_Update", new
        {
            s.TenantId, ScheduleId = s.Id, s.IsActive, s.NextRunAtUtc, s.LastRunAtUtc
        }, ct);

    /// <summary>Result sets: 1 schedules, 2 recipients.</summary>
    private Task<IReadOnlyList<ReportSchedule>> ReadAsync(object parameters, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_ReportSchedule_GetMany", parameters, async grid =>
        {
            var schedules = (await grid.ReadAsync<ReportSchedule>()).ToList();
            var recipients = (await grid.ReadAsync<RecipientRow>()).ToLookup(r => r.ScheduleId, r => r.Mobile);
            foreach (var s in schedules) s.LoadRecipients(recipients[s.Id]);
            return (IReadOnlyList<ReportSchedule>)schedules;
        }, ct);

    private sealed class RecipientRow
    {
        public int ScheduleId { get; set; }
        public string Mobile { get; set; } = string.Empty;
    }
}

#endregion
