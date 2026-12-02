using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;

namespace RxSuite.Domain.Reports;

// DOMAIN for BRD 8.14 REP-08: a report sent on a schedule to staff by WhatsApp or SMS
// (AC-REP-1: the daily summary at 8:00 AM to the owner).

#region Enums and the report period

public enum ReportFrequency : byte { Daily = 1, Weekly = 2, Monthly = 3 }

/// <summary>The reports that can be scheduled. Others are exported from the library (REP-07).</summary>
public enum ScheduledReport : byte { Summary = 1 }

/// <summary>A period of whole Cairo days, both ends included.</summary>
public sealed record ReportPeriod(DateOnly From, DateOnly To)
{
    public DateTime FromUtc => CairoTime.StartOfDayUtc(From);
    public DateTime ToUtc => CairoTime.StartOfDayUtc(To.AddDays(1));
    public int Days => To.DayNumber - From.DayNumber + 1;

    public static ReportPeriod Of(DateOnly from, DateOnly to)
    {
        if (to < from) throw new DomainException("The period ends before it starts.");
        if (to.DayNumber - from.DayNumber > 366) throw new DomainException("Choose a period of up to one year.");
        return new ReportPeriod(from, to);
    }
}

#endregion

#region Aggregate: ReportSchedule

/// <summary>AGGREGATE ROOT. A scheduled report and its recipients (REP-08).</summary>
public sealed class ReportSchedule : TenantEntity<int>
{
    public const int MaxRecipients = 10;
    private readonly List<string> _recipients = [];

    public string Name { get; private set; } = string.Empty;
    public ScheduledReport Report { get; private set; }
    public ReportFrequency Frequency { get; private set; }

    /// <summary>Cairo time of day, in minutes after midnight.</summary>
    public int LocalMinutes { get; private set; }

    /// <summary>Weekly: 0 Sunday … 6 Saturday.</summary>
    public byte? DayOfWeek { get; private set; }

    /// <summary>Monthly: 1 to 28, so every month has the day.</summary>
    public byte? DayOfMonth { get; private set; }

    /// <summary>One branch, or empty for every branch the creator may see (BR-REP-1).</summary>
    public int? BranchId { get; private set; }
    public MessageChannel Channel { get; private set; }
    public bool IsActive { get; private set; }
    public int CreatedBy { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime NextRunAtUtc { get; private set; }
    public DateTime? LastRunAtUtc { get; private set; }
    public IReadOnlyList<string> Recipients => _recipients;

    private ReportSchedule() { }

    public static ReportSchedule Create(int tenantId, string name, ScheduledReport report, ReportFrequency frequency, TimeOnly at,
        System.DayOfWeek? dayOfWeek, int? dayOfMonth, int? branchId, MessageChannel channel, IEnumerable<string> recipients, int createdBy,
        DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("Give the schedule a name.");
        if (frequency == ReportFrequency.Weekly && dayOfWeek is null) throw new DomainException("Choose the day of the week.");
        if (frequency == ReportFrequency.Monthly && dayOfMonth is not (>= 1 and <= 28))
            throw new DomainException("Choose a day of the month from 1 to 28.");

        var mobiles = (recipients ?? []).Select(Patient.NormaliseMobile).OfType<string>().Distinct().ToList();
        if (mobiles.Count == 0) throw new DomainException("Add at least one mobile number.");
        if (mobiles.Count > MaxRecipients) throw new DomainException($"A schedule has at most {MaxRecipients} recipients.");

        var schedule = new ReportSchedule
        {
            TenantId = tenantId, Name = name.Trim(), Report = report, Frequency = frequency, LocalMinutes = at.Hour * 60 + at.Minute,
            DayOfWeek = frequency == ReportFrequency.Weekly ? (byte)dayOfWeek!.Value : null,
            DayOfMonth = frequency == ReportFrequency.Monthly ? (byte)dayOfMonth!.Value : null,
            BranchId = branchId, Channel = channel, IsActive = true, CreatedBy = createdBy, CreatedAtUtc = nowUtc
        };
        schedule._recipients.AddRange(mobiles);
        schedule.NextRunAtUtc = schedule.NextRunAfter(nowUtc);
        return schedule;
    }

    public void LoadRecipients(IEnumerable<string> mobiles)
    {
        _recipients.Clear();
        _recipients.AddRange(mobiles);
    }

    public bool IsDue(DateTime nowUtc) => IsActive && NextRunAtUtc <= nowUtc;

    /// <summary>
    /// The period a run covers, from the Cairo day it runs: daily = yesterday, weekly = the seven days to
    /// yesterday, monthly = the previous calendar month.
    /// </summary>
    public ReportPeriod PeriodFor(DateTime runUtc)
    {
        var today = CairoTime.DateOf(runUtc);
        var yesterday = today.AddDays(-1);
        return Frequency switch
        {
            ReportFrequency.Daily => new ReportPeriod(yesterday, yesterday),
            ReportFrequency.Weekly => new ReportPeriod(today.AddDays(-7), yesterday),
            _ => new ReportPeriod(new DateOnly(today.Year, today.Month, 1).AddMonths(-1), new DateOnly(today.Year, today.Month, 1).AddDays(-1))
        };
    }

    /// <summary>After a run: the next time comes from the schedule, so a late run does not drift.</summary>
    public void MarkRun(DateTime nowUtc)
    {
        LastRunAtUtc = nowUtc;
        NextRunAtUtc = NextRunAfter(nowUtc);
    }

    public void Disable() => IsActive = false;

    /// <summary>The first scheduled Cairo time strictly after the given moment, in UTC.</summary>
    public DateTime NextRunAfter(DateTime utc)
    {
        var day = CairoTime.DateOf(utc);
        for (var i = 0; i <= 62; i++)
        {
            var candidate = day.AddDays(i);
            if (!Matches(candidate)) continue;
            var at = CairoTime.ToUtc(candidate.ToDateTime(new TimeOnly(LocalMinutes / 60, LocalMinutes % 60)));
            if (at > utc) return at;
        }
        throw new DomainException("The schedule never runs.");
    }

    private bool Matches(DateOnly day) => Frequency switch
    {
        ReportFrequency.Daily => true,
        ReportFrequency.Weekly => (byte)day.DayOfWeek == DayOfWeek,
        _ => day.Day == DayOfMonth
    };
}

#endregion
