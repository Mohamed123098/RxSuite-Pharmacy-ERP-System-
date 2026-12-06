using Microsoft.AspNetCore.Mvc;
using RxSuite.Api.Common;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Reports;

namespace RxSuite.Api.Controllers;

// ENDPOINTS for BRD 8.14: the dashboard, the report library with its viewer and export, and report
// schedules. Every figure is limited to the caller's branches (BR-REP-1).

#region Dashboard and library

[Route("api/reports")]
public sealed class ReportsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    /// <summary>REP-01/02: today, month to date, by hour, top items, branches, alerts.</summary>
    [HttpGet("dashboard")]
    public Task<ActionResult<DashboardDto>> Dashboard([FromQuery] int? branchId, CancellationToken ct) => Send(new GetDashboardQuery(branchId), ct);

    /// <summary>The reports this user may open.</summary>
    [HttpGet]
    public Task<ActionResult<IReadOnlyList<ReportListItem>>> Library(CancellationToken ct) => Send(new GetReportLibraryQuery(), ct);

    /// <summary>Runs a report for the viewer: e.g. /api/reports/sales?from=2026-11-01&amp;to=2026-11-30&amp;groupBy=cashier.</summary>
    [HttpGet("{code}")]
    public Task<ActionResult<ReportTable>> Run(string code, [FromQuery] ReportFilter f, CancellationToken ct) => Send(f.ToQuery(code), ct);

    /// <summary>REP-07: the same report as an Excel workbook (default) or a CSV; Arabic headings unless lang=en.</summary>
    [HttpGet("{code}/export")]
    public async Task<IActionResult> Export(string code, [FromQuery] ReportFilter f, [FromQuery] ReportFormat format = ReportFormat.Xlsx,
        [FromQuery] string lang = "ar", CancellationToken ct = default)
    {
        var result = await Dispatcher.SendAsync(new ExportReportQuery(f.ToQuery(code), format, lang != "en"), ct);
        if (result.IsFailure) return ToProblem(result.Error);

        Response.Headers.CacheControl = "no-store";
        return File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
    }

    public sealed record ReportFilter(int? BranchId, DateOnly? From, DateOnly? To, string? GroupBy, int? ItemId, int? SupplierId, int? CashierId,
        int? Days)
    {
        public RunReportQuery ToQuery(string code) => new(code, BranchId, From, To, GroupBy, ItemId, SupplierId, CashierId, Days);
    }
}

#endregion

#region Schedules (REP-08)

[Route("api/reports/schedules")]
public sealed class ReportSchedulesController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    [HttpGet]
    public Task<ActionResult<IReadOnlyList<ReportScheduleDto>>> List(CancellationToken ct) => Send(new GetReportSchedulesQuery(), ct);

    /// <summary>AC-REP-1: e.g. the daily summary at 08:00 to the owner by WhatsApp.</summary>
    [HttpPost]
    public Task<ActionResult<int>> Create([FromBody] CreateReportScheduleCommand command, CancellationToken ct) => SendCreated(command, ct);

    /// <summary>Sends the report now (a test); the schedule keeps its next time. Returns the messages queued.</summary>
    [HttpPost("{scheduleId:int}/send-now")]
    public Task<ActionResult<int>> SendNow(int scheduleId, CancellationToken ct) => Send(new SendReportNowCommand(scheduleId), ct);

    [HttpPost("{scheduleId:int}/disable")]
    public Task<IActionResult> Disable(int scheduleId, CancellationToken ct) => SendNoContent(new DisableReportScheduleCommand(scheduleId), ct);
}

#endregion
