using Microsoft.AspNetCore.Mvc;
using RxSuite.Api.Common;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Forecasting;
using RxSuite.Domain.Forecasting;

namespace RxSuite.Api.Controllers;

// ENDPOINTS for BRD 8.15: forecasts, the ABC/XYZ analysis with dead and slow stock, and reorder
// suggestions that a user decides and orders (BR-AI-2: nothing is ordered without a user).

#region Forecasts and analysis

[Route("api/branches/{branchId:int}/forecast")]
public sealed class ForecastController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    /// <summary>Runs the branch's forecast now (it also runs every night).</summary>
    [HttpPost("run")]
    public Task<ActionResult<ForecastRun>> Run(int branchId, [FromQuery] int? horizonWeeks, CancellationToken ct) =>
        Send(new RunForecastCommand(branchId, horizonWeeks), ct);

    /// <summary>Forecast view per item: 26 weeks of history, the forecast with its range, MAPE/WAPE and classes.</summary>
    [HttpGet("items/{itemId:int}")]
    public Task<ActionResult<ItemForecastDto>> Item(int branchId, int itemId, CancellationToken ct) => Send(new GetItemForecastQuery(branchId, itemId), ct);

    /// <summary>ABC/XYZ matrix and items; filter by class, or dead / slow stock only (US-AI-2).</summary>
    [HttpGet("analysis")]
    public Task<ActionResult<StockAnalysisDto>> Analysis(int branchId, [FromQuery] AbcClass? abc, [FromQuery] XyzClass? xyz,
        [FromQuery] bool deadOnly = false, [FromQuery] bool slowOnly = false, CancellationToken ct = default) =>
        Send(new GetStockAnalysisQuery(branchId, abc, xyz, deadOnly, slowOnly), ct);
}

#endregion

#region Reorder suggestions

[Route("api/branches/{branchId:int}/reorder-suggestions")]
public sealed class ReorderSuggestionsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    /// <summary>AC-AI-1: forecast demand, current stock, suggested quantity and the reason, per item.</summary>
    [HttpGet]
    public Task<ActionResult<SuggestionListDto>> List(int branchId, [FromQuery] bool openOnly = true, [FromQuery] string lang = "ar",
        CancellationToken ct = default) =>
        Send(new GetReorderSuggestionsQuery(branchId, openOnly, lang != "en"), ct);

    /// <summary>AI-06: accept, edit or reject suggestions (several at once).</summary>
    [HttpPost("decisions")]
    public Task<ActionResult<int>> Decide(int branchId, [FromBody] DecideSuggestionsCommand command, CancellationToken ct) => Send(command, ct);

    /// <summary>BR-AI-2: the accepted suggestions become purchase orders, one per supplier, for the usual approval.</summary>
    [HttpPost("order")]
    public Task<ActionResult<IReadOnlyList<SuggestedOrder>>> Order(int branchId, CancellationToken ct) =>
        Send(new OrderAcceptedSuggestionsCommand(branchId), ct);
}

[Route("api/suppliers/{supplierId:int}/items/{itemId:int}/terms")]
public sealed class SupplierItemTermsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record TermsRequest(int LeadTimeDays, int MinOrderBoxes = 1, bool IsPreferred = true);

    /// <summary>AI-03: the supplier's lead time and minimum order for the item.</summary>
    [HttpPut]
    public Task<IActionResult> Set(int supplierId, int itemId, [FromBody] TermsRequest r, CancellationToken ct) =>
        SendNoContent(new SetSupplierItemTermsCommand(supplierId, itemId, r.LeadTimeDays, r.MinOrderBoxes, r.IsPreferred), ct);
}

#endregion
