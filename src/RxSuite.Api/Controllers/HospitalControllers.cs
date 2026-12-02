using Microsoft.AspNetCore.Mvc;
using RxSuite.Api.Common;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Hospital;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Hospital;

namespace RxSuite.Api.Controllers;

// ENDPOINTS for BRD 8.13, the hospital inpatient pharmacy. Thin: every action sends one request
// through the dispatcher; the permission attributes on the requests decide who may call them.

#region Wards and admissions (HSP-01)

[Route("api/hospital")]
public sealed class HospitalWardsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record WardRequest(int BranchId, string Code, string Name, IReadOnlyList<BedRequest>? Beds);
    public sealed record BedsRequest(IReadOnlyList<BedRequest> Beds);

    [HttpPost("wards")]
    public Task<ActionResult<int>> CreateWard([FromBody] WardRequest r, CancellationToken ct) =>
        SendCreated(new CreateWardCommand(r.BranchId, r.Code, r.Name, r.Beds), ct);

    /// <summary>Returns the ward's bed count.</summary>
    [HttpPost("wards/{wardId:int}/beds")]
    public Task<ActionResult<int>> AddBeds(int wardId, [FromBody] BedsRequest r, CancellationToken ct) =>
        Send(new AddBedsCommand(wardId, r.Beds), ct);

    [HttpGet("wards")]
    public Task<ActionResult<IReadOnlyList<WardDto>>> Wards([FromQuery] int branchId, CancellationToken ct) =>
        Send(new GetWardsQuery(branchId), ct);

    /// <summary>The ward/bed board.</summary>
    [HttpGet("wards/{wardId:int}/board")]
    public Task<ActionResult<IReadOnlyList<BedBoardRow>>> Board(int wardId, CancellationToken ct) => Send(new GetWardBoardQuery(wardId), ct);
}

[Route("api/hospital/admissions")]
public sealed class AdmissionsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record TransferRequest(int WardId, int BedId);

    /// <summary>HL7 A01.</summary>
    [HttpPost]
    public Task<ActionResult<int>> Admit([FromBody] AdmitPatientCommand command, CancellationToken ct) => SendCreated(command, ct);

    [HttpGet("{admissionId:int}")]
    public Task<ActionResult<AdmissionDto>> Get(int admissionId, CancellationToken ct) => Send(new GetAdmissionQuery(admissionId), ct);

    /// <summary>For the HIS interface: the admission of a visit number.</summary>
    [HttpGet("by-visit")]
    public Task<ActionResult<int>> ByVisit([FromQuery] int branchId, [FromQuery] string visit, CancellationToken ct) =>
        Send(new FindAdmissionQuery(branchId, visit), ct);

    /// <summary>HL7 A02.</summary>
    [HttpPost("{admissionId:int}/transfer")]
    public Task<IActionResult> Transfer(int admissionId, [FromBody] TransferRequest r, CancellationToken ct) =>
        SendNoContent(new TransferPatientCommand(admissionId, r.WardId, r.BedId), ct);

    /// <summary>HL7 A03.</summary>
    [HttpPost("{admissionId:int}/discharge")]
    public Task<IActionResult> Discharge(int admissionId, CancellationToken ct) => SendNoContent(new DischargePatientCommand(admissionId), ct);

    /// <summary>HSP-08 / BR-HSP-2.</summary>
    [HttpGet("{admissionId:int}/bill")]
    public Task<ActionResult<AdmissionBillDto>> Bill(int admissionId, CancellationToken ct) => Send(new GetAdmissionBillQuery(admissionId), ct);

    /// <summary>HSP-08: CSV for the HIS billing interface.</summary>
    [HttpGet("{admissionId:int}/bill/export")]
    public async Task<IActionResult> ExportBill(int admissionId, CancellationToken ct)
    {
        var result = await Dispatcher.SendAsync(new ExportAdmissionBillQuery(admissionId), ct);
        if (result.IsFailure) return ToProblem(result.Error);

        Response.Headers.CacheControl = "no-store";
        return File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
    }

    /// <summary>HSP-09: discharge medicines with counselling in English and Arabic.</summary>
    [HttpGet("{admissionId:int}/discharge-summary")]
    public Task<ActionResult<DischargeSummaryDto>> DischargeSummary(int admissionId, CancellationToken ct) =>
        Send(new GetDischargeSummaryQuery(admissionId), ct);
}

#endregion

#region Orders and verification (HSP-02, HSP-03)

[Route("api/hospital/orders")]
public sealed class MedicationOrdersController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record VerifyRequest(IReadOnlyList<AlertOverride>? Overrides);
    public sealed record RejectRequest(string Reason);

    [HttpPost]
    public Task<ActionResult<int>> Create([FromBody] CreateMedicationOrderCommand command, CancellationToken ct) => SendCreated(command, ct);

    [HttpPost("{orderId:int}/stop")]
    public Task<IActionResult> Stop(int orderId, CancellationToken ct) => SendNoContent(new StopMedicationOrderCommand(orderId), ct);

    /// <summary>The pharmacist's queue: overdue STAT first.</summary>
    [HttpGet("verification-queue")]
    public Task<ActionResult<IReadOnlyList<VerificationItemDto>>> Queue([FromQuery] int branchId, CancellationToken ct) =>
        Send(new GetVerificationQueueQuery(branchId), ct);

    [HttpPost("{orderId:int}/verify")]
    public Task<IActionResult> Verify(int orderId, [FromBody] VerifyRequest? r, CancellationToken ct) =>
        SendNoContent(new VerifyMedicationOrderCommand(orderId, r?.Overrides), ct);

    [HttpPost("{orderId:int}/reject")]
    public Task<IActionResult> Reject(int orderId, [FromBody] RejectRequest r, CancellationToken ct) =>
        SendNoContent(new RejectMedicationOrderCommand(orderId, r.Reason), ct);

    /// <summary>BR-HSP-1: a STAT dose now (even before verification), or a PRN dose of a verified order.</summary>
    [HttpPost("{orderId:int}/doses")]
    public Task<ActionResult<long>> IssueDose(int orderId, [FromQuery] SingleDoseKind kind, CancellationToken ct) =>
        SendCreated(new IssueSingleDoseCommand(orderId, kind), ct);
}

#endregion

#region Carts, MAR, returns (HSP-04, HSP-06, HSP-07)

[Route("api/hospital")]
public sealed class WardDispensingController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record IssueCartRequest(DateTime FromUtc);
    public sealed record AdministrationRequest(DoseStatus Status, string? Reason, DateTime? AtUtc);
    public sealed record ReturnRequest(IReadOnlyList<long> DoseIds, bool Resaleable = true);

    /// <summary>AC-HSP-1: the next 24 hours' doses with their labels.</summary>
    [HttpGet("wards/{wardId:int}/cart")]
    public Task<ActionResult<CartDto>> Cart(int wardId, [FromQuery] DateTime? fromUtc, CancellationToken ct) =>
        Send(new GetCartQuery(wardId, fromUtc), ct);

    /// <summary>Send the cart: the "fromUtc" of the list that was prepared.</summary>
    [HttpPost("wards/{wardId:int}/cart")]
    public Task<ActionResult<CartIssuedDto>> IssueCart(int wardId, [FromBody] IssueCartRequest r, CancellationToken ct) =>
        Send(new IssueCartCommand(wardId, r.FromUtc), ct);

    [HttpGet("wards/{wardId:int}/mar")]
    public Task<ActionResult<IReadOnlyList<MarRow>>> Mar(int wardId, [FromQuery] DateTime fromUtc, [FromQuery] DateTime toUtc, CancellationToken ct) =>
        Send(new GetMarQuery(wardId, fromUtc, toUtc), ct);

    /// <summary>US-HSP-2: given / held / refused.</summary>
    [HttpPost("doses/{doseId:long}/administration")]
    public Task<IActionResult> Record(long doseId, [FromBody] AdministrationRequest r, CancellationToken ct) =>
        SendNoContent(new RecordAdministrationCommand(doseId, r.Status, r.Reason, r.AtUtc), ct);

    /// <summary>HSP-07: returns the amount credited to the patient's bill.</summary>
    [HttpPost("doses/returns")]
    public Task<ActionResult<decimal>> Return([FromBody] ReturnRequest r, CancellationToken ct) =>
        Send(new ReturnDosesCommand(r.DoseIds, r.Resaleable), ct);
}

#endregion
