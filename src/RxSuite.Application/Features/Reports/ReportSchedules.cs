using System.Globalization;
using System.Text;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Reports;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Reports;

// USE CASES (BRD 8.14 REP-08, AC-REP-1): reports sent on a schedule by WhatsApp or SMS. A background job
// runs every minute, builds each due summary for its period and queues one message per recipient; the
// message queue sends it (reports to staff go out at any hour).

#region Models

public sealed record ReportScheduleDto(int Id, string Name, ScheduledReport Report, ReportFrequency Frequency, string At, DayOfWeek? DayOfWeek,
    int? DayOfMonth, int? BranchId, MessageChannel Channel, IReadOnlyList<string> Recipients, bool IsActive, DateTime NextRunAtUtc,
    DateTime? LastRunAtUtc);

#endregion

#region Commands and queries

/// <param name="At">Cairo time of day, e.g. 08:00.</param>
/// <param name="BranchId">One branch, or empty for every branch (only for users who see every branch, BR-REP-1).</param>
[RequiresPermission(Permissions.ReportsSchedule)]
public sealed record CreateReportScheduleCommand(string Name, ReportFrequency Frequency, TimeOnly At, IReadOnlyList<string> Recipients,
    MessageChannel Channel = MessageChannel.WhatsApp, DayOfWeek? DayOfWeek = null, int? DayOfMonth = null, int? BranchId = null,
    ScheduledReport Report = ScheduledReport.Summary) : ICommand<int>;

internal sealed class CreateReportScheduleHandler(IReportScheduleRepository schedules, IPlatformRepository platform, ICurrentUser currentUser,
    IClock clock, IAuditTrail audit) : IRequestHandler<CreateReportScheduleCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreateReportScheduleCommand c, CancellationToken ct)
    {
        if (c.BranchId is { } branchId)
        {
            var scope = await ReportScope.ResolveAsync(branchId, platform, currentUser, ct);
            if (scope.IsFailure) return scope.Error;
        }
        else if (!await ReportScope.SeesEveryBranchAsync(platform, currentUser, ct))
            return Error.Validation("Schedule.Branch", "Choose the branch: you do not see every branch.");

        var schedule = ReportSchedule.Create(currentUser.TenantId, c.Name, c.Report, c.Frequency, c.At, c.DayOfWeek, c.DayOfMonth, c.BranchId,
            c.Channel, c.Recipients ?? [], currentUser.UserId, clock.UtcNow);
        var id = await schedules.AddAsync(schedule, ct);
        await audit.RecordAsync("Reports", "ScheduleCreated", id, newValue: $"{schedule.Name}: {schedule.Frequency} at {c.At:HH\\:mm}, " +
            $"{schedule.Recipients.Count} recipient(s)", branchId: c.BranchId, ct: ct);
        return id;
    }
}

[RequiresPermission(Permissions.ReportsSchedule)]
public sealed record GetReportSchedulesQuery : IQuery<IReadOnlyList<ReportScheduleDto>>;

internal sealed class GetReportSchedulesHandler(IReportScheduleRepository schedules, ICurrentUser currentUser)
    : IRequestHandler<GetReportSchedulesQuery, IReadOnlyList<ReportScheduleDto>>
{
    public async Task<Result<IReadOnlyList<ReportScheduleDto>>> HandleAsync(GetReportSchedulesQuery q, CancellationToken ct) =>
        (await schedules.GetAllAsync(ct))
            .Where(s => s.BranchId is null || currentUser.CanAccessBranch(s.BranchId.Value))
            .Select(s => new ReportScheduleDto(s.Id, s.Name, s.Report, s.Frequency, $"{s.LocalMinutes / 60:00}:{s.LocalMinutes % 60:00}",
                s.DayOfWeek is { } d ? (DayOfWeek)d : null, s.DayOfMonth, s.BranchId, s.Channel, s.Recipients, s.IsActive, s.NextRunAtUtc,
                s.LastRunAtUtc))
            .ToList();
}

[RequiresPermission(Permissions.ReportsSchedule)]
public sealed record DisableReportScheduleCommand(int ScheduleId) : ICommand<Unit>;

internal sealed class DisableReportScheduleHandler(IReportScheduleRepository schedules, ICurrentUser currentUser, IAuditTrail audit)
    : IRequestHandler<DisableReportScheduleCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(DisableReportScheduleCommand c, CancellationToken ct)
    {
        var schedule = await schedules.GetAsync(c.ScheduleId, ct);
        if (schedule is null || (schedule.BranchId is { } b && !currentUser.CanAccessBranch(b))) return Errors.NotFound("ReportSchedule", c.ScheduleId);

        schedule.Disable();
        await schedules.UpdateAsync(schedule, ct);
        await audit.RecordAsync("Reports", "ScheduleDisabled", schedule.Id, ct: ct);
        return Unit.Value;
    }
}

/// <summary>Sends the report of a schedule now, for the period it would cover now (a test); the schedule itself does not move.</summary>
[RequiresPermission(Permissions.ReportsSchedule)]
public sealed record SendReportNowCommand(int ScheduleId) : ICommand<int>;

internal sealed class SendReportNowHandler(IReportScheduleRepository schedules, IReportRepository reports, IPlatformRepository platform,
    IMessagingRepository messaging, ICurrentUser currentUser, IClock clock, BusinessRules rules) : IRequestHandler<SendReportNowCommand, int>
{
    public async Task<Result<int>> HandleAsync(SendReportNowCommand c, CancellationToken ct)
    {
        var schedule = await schedules.GetAsync(c.ScheduleId, ct);
        if (schedule is null || (schedule.BranchId is { } b && !currentUser.CanAccessBranch(b))) return Errors.NotFound("ReportSchedule", c.ScheduleId);
        return await ScheduledReports.SendAsync(schedule, clock.UtcNow, reports, platform, messaging, clock, rules, ct);
    }
}

/// <summary>The background job: every tenant's due schedules, oldest first. A late run (server down) runs once.</summary>
[NoUserRequired]
public sealed record RunDueReportSchedulesCommand(int Max = 50) : ICommand<int>;

internal sealed class RunDueReportSchedulesHandler(IReportScheduleRepository schedules, IReportRepository reports, IPlatformRepository platform,
    IMessagingRepository messaging, IClock clock, BusinessRules rules) : IRequestHandler<RunDueReportSchedulesCommand, int>
{
    public async Task<Result<int>> HandleAsync(RunDueReportSchedulesCommand c, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var due = await schedules.GetDueAsync(now, c.Max, ct);
        foreach (var schedule in due)
        {
            await ScheduledReports.SendAsync(schedule, now, reports, platform, messaging, clock, rules, ct);
            schedule.MarkRun(now);
            await schedules.UpdateAsync(schedule, ct);
        }
        return due.Count;
    }
}

#endregion

#region Building and queuing the summary

internal static class ScheduledReports
{
    private static readonly CultureInfo Arabic = CultureInfo.GetCultureInfo("ar-EG");

    public static async Task<int> SendAsync(ReportSchedule schedule, DateTime nowUtc, IReportRepository reports, IPlatformRepository platform,
        IMessagingRepository messaging, IClock clock, BusinessRules rules, CancellationToken ct)
    {
        var period = schedule.PeriodFor(nowUtc);
        var today = CairoTime.DateOf(nowUtc);
        var data = await reports.GetSummaryAsync(schedule.TenantId, schedule.BranchId is { } b ? [b] : null, period, today,
            today.AddDays(rules.Inventory.NearExpiryDays), ct);
        var branchName = schedule.BranchId is { } id
            ? (await platform.GetBranchesAsync(schedule.TenantId, ct)).FirstOrDefault(x => x.Id == id)?.NameAr
            : null;

        var body = Compose(schedule.Name, branchName, period, data, rules.Inventory.NearExpiryDays);
        var messages = schedule.Recipients
            .Select(m => OutboundMessage.QueueToStaff(schedule.TenantId, schedule.Channel, m, body, schedule.Id, nowUtc, [schedule.Name, body]))
            .ToList();
        await messaging.AddMessagesAsync(messages, ct);
        return messages.Count;
    }

    /// <summary>The message: the figures of the period first, then what needs attention today (AC-REP-1).</summary>
    public static string Compose(string title, string? branchName, ReportPeriod period, SummaryData d, int nearExpiryDays)
    {
        var k = KpiDto.From(d.Figures);
        var when = period.Days == 1
            ? period.From.ToString("dddd d MMMM yyyy", Arabic)
            : $"{period.From.ToString("d MMMM", Arabic)} – {period.To.ToString("d MMMM yyyy", Arabic)}";

        var text = new StringBuilder();
        text.AppendLine($"📊 {title}");
        text.AppendLine($"{when} · {branchName ?? "كل الفروع"}");
        text.AppendLine();
        text.AppendLine($"المبيعات: {Egp(k.Sales)} ({k.Transactions} فاتورة، متوسط {Egp(k.AverageBasket)})");
        if (k.Returns > 0) text.AppendLine($"المرتجعات: {Egp(k.Returns)}");
        if (d.Discounts > 0) text.AppendLine($"الخصومات: {Egp(d.Discounts)}");
        text.AppendLine($"الصافي بدون الضريبة: {Egp(k.NetSales)}");
        text.AppendLine($"مجمل الربح: {Egp(k.GrossProfit)} (هامش {k.MarginPercent.ToString("0.#", CultureInfo.InvariantCulture)}%)");
        if (d.TopItem is { } top) text.AppendLine($"الأكثر مبيعًا: {top.ItemName} ({Egp(top.Sales)})");

        var alerts = new List<string>();
        if (d.Alerts.LowStockItems > 0) alerts.Add($"⚠️ {d.Alerts.LowStockItems} صنف وصل لحد الطلب");
        if (d.Alerts.NearExpiryValue > 0) alerts.Add($"⚠️ أدوية تنتهي خلال {nearExpiryDays} يوم: {Egp(d.Alerts.NearExpiryValue)} بالتكلفة");
        if (d.Alerts.EtaPending > 0) alerts.Add($"⚠️ {d.Alerts.EtaPending} إيصال إلكتروني لم تقبله المصلحة بعد");
        if (d.Alerts.InsuranceOutstanding > 0) alerts.Add($"مستحقات التأمين: {Egp(d.Alerts.InsuranceOutstanding)}");
        if (alerts.Count > 0)
        {
            text.AppendLine();
            foreach (var a in alerts) text.AppendLine(a);
        }

        var body = text.ToString().Trim();
        return body.Length <= 1000 ? body : body[..997] + "…";
    }

    private static string Egp(decimal value) => value.ToString("#,0.00", CultureInfo.InvariantCulture) + " ج.م";
}

#endregion
