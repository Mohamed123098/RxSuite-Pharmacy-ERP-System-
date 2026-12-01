using Microsoft.AspNetCore.Mvc;
using RxSuite.Api.Common;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Insurance;

namespace RxSuite.Api.Controllers;

#region Insurers, plans and cards (BRD 8.10 INS-01..INS-03)

[Route("api/insurance")]
public sealed class InsuranceController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    /// <summary>Largest upload accepted by the server; the business rule (Clinical:MaxImageBytes) is checked by the use case.</summary>
    private const long MaxUploadBytes = 10 * 1024 * 1024;

    [HttpPost("insurers")]
    public Task<ActionResult<int>> CreateInsurer([FromBody] CreateInsurerCommand command, CancellationToken ct) => SendCreated(command, ct);

    [HttpGet("insurers")]
    public Task<ActionResult<IReadOnlyList<InsurerDto>>> GetInsurers(CancellationToken ct) => Send(new GetInsurersQuery(), ct);

    /// <summary>A contract plan: coverage per category, co-pay, limits, formulary and contract prices.</summary>
    [HttpPost("plans")]
    public Task<ActionResult<int>> CreatePlan([FromBody] CreatePlanCommand command, CancellationToken ct) => SendCreated(command, ct);

    [HttpPost("cards")]
    public Task<ActionResult<int>> CreateCard([FromBody] CreateInsuranceCardCommand command, CancellationToken ct) =>
        SendCreated(command, ct);

    [HttpGet("patients/{patientId:int}/cards")]
    public Task<ActionResult<IReadOnlyList<InsuranceCardDto>>> GetPatientCards(int patientId, CancellationToken ct) =>
        Send(new GetPatientCardsQuery(patientId), ct);

    /// <summary>A photo of the card (multipart field "file"). Stored encrypted.</summary>
    [HttpPost("cards/{cardId:int}/image")]
    [RequestSizeLimit(MaxUploadBytes)]
    public async Task<IActionResult> AddCardImage(int cardId, IFormFile file, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        return await SendNoContent(new AddInsuranceCardImageCommand(cardId, file.ContentType, buffer.ToArray()), ct);
    }

    /// <summary>INS-03: card and plan dates, then the insurer's API when there is one.</summary>
    [HttpGet("cards/{cardId:int}/eligibility")]
    public Task<ActionResult<EligibilityDto>> CheckEligibility(int cardId, CancellationToken ct) =>
        Send(new CheckEligibilityQuery(cardId), ct);
}

#endregion

#region Pre-approvals (INS-04, INS-06)

[Route("api/insurance/pre-approvals")]
public sealed class PreApprovalsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    private const long MaxUploadBytes = 10 * 1024 * 1024;

    public sealed record DecisionRequest(IReadOnlyList<PreApprovalItemRequest> Approved, string? ApprovalNumber, string? Note);

    [HttpPost]
    public Task<ActionResult<int>> CreateRequest([FromBody] RequestPreApprovalCommand command, CancellationToken ct) =>
        SendCreated(command, ct);

    [HttpGet]
    public Task<ActionResult<IReadOnlyList<PreApprovalSummaryDto>>> Get([FromQuery] PreApprovalStatus? status, CancellationToken ct) =>
        Send(new GetPreApprovalsQuery(status), ct);

    /// <summary>The insurer's answer: granted quantity per item (0 = refused) and the approval number.</summary>
    [HttpPost("{preApprovalId:int}/decision")]
    public Task<ActionResult<PreApprovalStatus>> Decide(int preApprovalId, [FromBody] DecisionRequest request, CancellationToken ct) =>
        Send(new RecordPreApprovalDecisionCommand(preApprovalId, request.Approved, request.ApprovalNumber, request.Note), ct);

    /// <summary>The insurer's approval letter (multipart field "file"). Stored encrypted.</summary>
    [HttpPost("{preApprovalId:int}/document")]
    [RequestSizeLimit(MaxUploadBytes)]
    public async Task<IActionResult> AddDocument(int preApprovalId, IFormFile file, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        return await SendNoContent(new AddPreApprovalDocumentCommand(preApprovalId, file.ContentType, buffer.ToArray()), ct);
    }
}

#endregion

#region Claims, payments and reports (INS-07..INS-09)

[Route("api/insurance/claims")]
public sealed class InsuranceClaimsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record PaymentRequest(decimal Amount, string Reference, DateOnly ReceivedOn, IReadOnlyList<ClaimSettlementLine> Lines);

    /// <summary>Builds the month's batch of one insurer; sales without a prescription image are listed as excluded.</summary>
    [HttpPost("batches")]
    public Task<ActionResult<ClaimBatchCreated>> Generate([FromBody] GenerateClaimBatchCommand command, CancellationToken ct) =>
        Send(command, ct);

    [HttpGet("batches/{batchId:int}")]
    public Task<ActionResult<ClaimBatchDto>> GetBatch(int batchId, CancellationToken ct) => Send(new GetClaimBatchQuery(batchId), ct);

    [HttpPost("batches/{batchId:int}/submit")]
    public Task<IActionResult> Submit(int batchId, CancellationToken ct) => SendNoContent(new SubmitClaimBatchCommand(batchId), ct);

    /// <summary>The claim file for the insurer (CSV, Excel opens it). Holds patient data: audited and never cached.</summary>
    [HttpGet("batches/{batchId:int}/export")]
    public async Task<IActionResult> Export(int batchId, CancellationToken ct)
    {
        var result = await Dispatcher.SendAsync(new ExportClaimBatchQuery(batchId), ct);
        if (result.IsFailure) return ToProblem(result.Error);

        Response.Headers.CacheControl = "no-store";
        return File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
    }

    /// <summary>INS-08: a transfer from the insurer with the paid and rejected amount of each sale.</summary>
    [HttpPost("batches/{batchId:int}/payments")]
    public Task<ActionResult<ClaimBatchDto>> RecordPayment(int batchId, [FromBody] PaymentRequest request, CancellationToken ct) =>
        Send(new RecordInsurerPaymentCommand(batchId, request.Amount, request.Reference, request.ReceivedOn, request.Lines), ct);

    /// <summary>Rejected amounts go back to unclaimed and join the insurer's next batch.</summary>
    [HttpPost("resubmit")]
    public Task<ActionResult<int>> Resubmit([FromBody] ResubmitRejectedClaimsCommand command, CancellationToken ct) => Send(command, ct);

    /// <summary>Per insurer: share, paid, rejected, outstanding and rejection rate; the top rejection reasons.</summary>
    [HttpGet("report")]
    public Task<ActionResult<InsuranceReportDto>> GetReport([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct) =>
        Send(new GetInsuranceReportQuery(from, to), ct);

    /// <summary>Unanswered claims by days since submission: 0-30, 31-60, 61-90, over 90.</summary>
    [HttpGet("ageing")]
    public Task<ActionResult<IReadOnlyList<AgeingLine>>> GetAgeing(CancellationToken ct) => Send(new GetInsuranceAgeingQuery(), ct);
}

#endregion
