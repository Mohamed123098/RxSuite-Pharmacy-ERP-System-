using System.Globalization;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Controlled;
using RxSuite.Domain.Common;
using RxSuite.Domain.Reports;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Reports;

// USE CASES (BRD 8.14): the report library (REP-03 to REP-06), its viewer and its export to Excel or CSV
// (REP-07). Each report needs its own permission, checked here because the report is chosen at run time.

#region Branch scope (BR-REP-1)

internal static class ReportScope
{
    /// <summary>
    /// The branches a report covers: the one asked for, if the user may see it, otherwise every branch the
    /// user may see. A user never gets figures of a branch outside their own.
    /// </summary>
    public static async Task<Result<IReadOnlyList<int>>> ResolveAsync(int? branchId, IPlatformRepository platform, ICurrentUser user,
        CancellationToken ct)
    {
        var branches = await platform.GetBranchesAsync(user.TenantId, ct);
        if (branchId is { } id)
            return branches.Any(b => b.Id == id) && user.CanAccessBranch(id) ? Result<IReadOnlyList<int>>.Success([id]) : Errors.BranchNotAllowed;

        var mine = branches.Where(b => user.CanAccessBranch(b.Id)).Select(b => b.Id).ToList();
        return mine.Count == 0 ? Errors.BranchNotAllowed : mine;
    }

    public static async Task<bool> SeesEveryBranchAsync(IPlatformRepository platform, ICurrentUser user, CancellationToken ct) =>
        (await platform.GetBranchesAsync(user.TenantId, ct)).All(b => user.CanAccessBranch(b.Id));
}

#endregion

#region Query: the library

/// <summary>The reports this user may open, by category.</summary>
public sealed record GetReportLibraryQuery : IQuery<IReadOnlyList<ReportListItem>>;

internal sealed class GetReportLibraryHandler(ICurrentUser currentUser) : IRequestHandler<GetReportLibraryQuery, IReadOnlyList<ReportListItem>>
{
    public Task<Result<IReadOnlyList<ReportListItem>>> HandleAsync(GetReportLibraryQuery q, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<ReportListItem>>.Success(ReportCatalogue.All
            .Where(r => currentUser.Has(r.Permission))
            .Select(r => new ReportListItem(r.Code, r.Category, r.TitleEn, r.TitleAr, r.Filters, r.GroupBy, r.DefaultDays, r.Link))
            .ToList()));
}

#endregion

#region Query: run a report, and export it (REP-07)

/// <param name="From">First day of the period, or of the expiry range (Cairo dates).</param>
/// <param name="Days">Look-back window for dead stock and slow movers.</param>
public sealed record RunReportQuery(string Code, int? BranchId = null, DateOnly? From = null, DateOnly? To = null, string? GroupBy = null,
    int? ItemId = null, int? SupplierId = null, int? CashierId = null, int? Days = null) : IQuery<ReportTable>;

/// <summary>The same report as a file; the download is logged.</summary>
public sealed record ExportReportQuery(RunReportQuery Report, ReportFormat Format = ReportFormat.Xlsx, bool Arabic = true) : IQuery<ExportedFile>;

internal sealed class RunReportHandler(IReportRepository reports, IPlatformRepository platform, ICurrentUser currentUser, IClock clock,
    BusinessRules rules) : IRequestHandler<RunReportQuery, ReportTable>
{
    public Task<Result<ReportTable>> HandleAsync(RunReportQuery q, CancellationToken ct) =>
        ReportRunner.RunAsync(q, reports, platform, currentUser, clock, rules, ct);
}

internal sealed class ExportReportHandler(IReportRepository reports, IPlatformRepository platform, ICurrentUser currentUser, IClock clock,
    BusinessRules rules, IReportFileWriter writer, IAuditTrail audit) : IRequestHandler<ExportReportQuery, ExportedFile>
{
    public async Task<Result<ExportedFile>> HandleAsync(ExportReportQuery q, CancellationToken ct)
    {
        if (q.Report is null) return Error.Validation("Report.Code", "Choose a report.");
        var table = await ReportRunner.RunAsync(q.Report, reports, platform, currentUser, clock, rules, ct);
        if (table.IsFailure) return table.Error;

        await audit.RecordAsync("Reports", "ReportExported", 0, newValue: $"{table.Value.Code} ({q.Format}), {table.Value.Rows.Count} row(s)",
            reason: table.Value.Subtitle, ct: ct);
        return writer.Write(table.Value, q.Format, q.Arabic);
    }
}

internal static class ReportRunner
{
    public const int MaxRows = 50_000;

    public static async Task<Result<ReportTable>> RunAsync(RunReportQuery q, IReportRepository reports, IPlatformRepository platform,
        ICurrentUser user, IClock clock, BusinessRules rules, CancellationToken ct)
    {
        var def = ReportCatalogue.Find(q.Code);
        if (def is null) return Errors.NotFound("Report", q.Code ?? string.Empty);
        if (!user.Has(def.Permission)) return Errors.MissingPermission(def.Permission);
        if (def.Procedure is null)
            return Error.Validation("Report.Elsewhere", $"This report is served by its own module at {def.Link}.");

        var scope = await ReportScope.ResolveAsync(q.BranchId, platform, user, ct);
        if (scope.IsFailure) return scope.Error;
        if (def.TenantWide && !await ReportScope.SeesEveryBranchAsync(platform, user, ct))
            return Error.Forbidden("Report.TenantWide", "This report covers the whole chain; it is for users who see every branch.");

        var args = BuildArguments(def, q, scope.Value, clock.Today, rules);
        if (args.IsFailure) return args.Error;

        var rows = await reports.RunAsync(def.Procedure, args.Value, ct);
        if (rows.Count > MaxRows)
            return Error.Validation("Report.TooLarge", $"The report has more than {MaxRows:N0} rows; choose a shorter period or one branch.");

        var values = rows.Select(r => (IReadOnlyList<object?>)def.Columns.Select(c => r.TryGetValue(c.Key, out var v) && v is not DBNull ? v : null).ToList())
            .ToList();
        IReadOnlyList<object?>? totals = def.Columns.Any(c => c.Total)
            ? def.Columns.Select((c, i) => c.Total ? values.Sum(v => Convert.ToDecimal(v[i] ?? 0m, CultureInfo.InvariantCulture)) : (object?)null).ToList()
            : null;

        return new ReportTable(def.Code, def.TitleEn, def.TitleAr, Describe(def, q, args.Value), def.Columns, values, totals, clock.UtcNow);
    }

    private static Result<ReportArguments> BuildArguments(ReportDefinition def, RunReportQuery q, IReadOnlyList<int> branches, DateOnly today,
        BusinessRules rules)
    {
        DateTime? fromUtc = null, toUtc = null;
        DateOnly? fromDate = null, toDate = null;
        int? days = null;
        string? groupBy = null;

        if (def.Filters.HasFlag(ReportFilters.Period))
        {
            var from = q.From ?? new DateOnly(today.Year, today.Month, 1);
            var to = q.To ?? today;
            if (to < from || to.DayNumber - from.DayNumber > 366) return Error.Validation("Report.Period", "Choose a period of up to one year, start before end.");
            if (to > today) return Error.Validation("Report.Period", "The period cannot end in the future.");
            var period = ReportPeriod.Of(from, to);
            (fromUtc, toUtc, fromDate, toDate) = (period.FromUtc, period.ToUtc, from, to);
        }

        if (def.Filters.HasFlag(ReportFilters.FutureDates))
        {
            fromDate = q.From ?? today;
            toDate = q.To ?? today.AddDays(rules.Inventory.NearExpiryDays);
            if (toDate < fromDate || toDate.Value.DayNumber - fromDate.Value.DayNumber > 3 * 366)
                return Error.Validation("Report.Dates", "Choose a range of up to three years, start before end.");
        }

        if (def.Filters.HasFlag(ReportFilters.Days))
        {
            days = q.Days ?? def.DefaultDays;
            if (days is < 7 or > 730) return Error.Validation("Report.Days", "The window must be 7 to 730 days.");
            fromUtc = CairoTime.StartOfDayUtc(today.AddDays(-days.Value));
        }

        if (def.GroupBy is { Count: > 0 } options)
        {
            groupBy = string.IsNullOrWhiteSpace(q.GroupBy) ? options[0].Key : q.GroupBy.Trim().ToLowerInvariant();
            if (options.All(o => o.Key != groupBy))
                return Error.Validation("Report.GroupBy", $"Group by one of: {string.Join(", ", options.Select(o => o.Key))}.");
        }

        return new ReportArguments(branches, fromUtc, toUtc, fromDate, toDate, today, groupBy,
            def.Filters.HasFlag(ReportFilters.Item) ? q.ItemId : null,
            def.Filters.HasFlag(ReportFilters.Supplier) ? q.SupplierId : null,
            def.Filters.HasFlag(ReportFilters.Cashier) ? q.CashierId : null, days);
    }

    /// <summary>The line under the title: period, grouping and filters, as printed on the export.</summary>
    private static string Describe(ReportDefinition def, RunReportQuery q, ReportArguments a)
    {
        var parts = new List<string>();
        if (def.Filters.HasFlag(ReportFilters.Period) || def.Filters.HasFlag(ReportFilters.FutureDates)) parts.Add($"{a.FromDate:yyyy-MM-dd} → {a.ToDate:yyyy-MM-dd}");
        if (a.Days is { } d) parts.Add($"{d} days");
        if (a.GroupBy is { } g) parts.Add($"by {g}");
        parts.Add(q.BranchId is { } b ? $"branch {b}" : $"{a.BranchIds.Count} branch(es)");
        if (a.ItemId is { } i) parts.Add($"item {i}");
        if (a.SupplierId is { } s) parts.Add($"supplier {s}");
        if (a.CashierId is { } c) parts.Add($"cashier {c}");
        return string.Join(" · ", parts);
    }
}

#endregion
