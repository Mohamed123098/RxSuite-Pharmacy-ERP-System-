using Microsoft.AspNetCore.Mvc;
using RxSuite.Api.Common;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Customers;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Sales;

namespace RxSuite.Api.Controllers;

#region Customers: profile, consents, history, points, account, privacy (BRD 8.11)

[Route("api/customers")]
public sealed class CustomersController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    #region Request bodies

    public sealed record ProfileRequest(string FullName, string? Mobile, Gender Gender, DateOnly? BirthDate, string? NationalId, string? Address,
        string? Notes);
    public sealed record ConditionRequest(string ConditionCode, string? Note);
    public sealed record PointsAdjustmentRequest(int Points, string Reason);
    public sealed record CreditLimitRequest(decimal? Limit);
    public sealed record CreditPaymentRequest(int BranchId, decimal Amount, PaymentMethod Method, string? Reference);
    public sealed record CreditAdjustmentRequest(decimal Amount, string Reason);
    public sealed record AnonymiseRequest(string Reason);

    #endregion

    #region Profile (CRM-01, CRM-02, US-CRM-1)

    [HttpPost]
    public Task<ActionResult<int>> Create([FromBody] CreateCustomerCommand command, CancellationToken ct) => SendCreated(command, ct);

    /// <summary>US-CRM-1: by mobile (any format), name or national ID.</summary>
    [HttpGet]
    public Task<ActionResult<IReadOnlyList<CustomerSummaryDto>>> Find([FromQuery] string term, CancellationToken ct) =>
        Send(new FindCustomersQuery(term), ct);

    /// <summary>Allergies and conditions are included only for pharmacists and the owner (BR-CRM-2).</summary>
    [HttpGet("{patientId:int}")]
    public Task<ActionResult<CustomerProfileDto>> Get(int patientId, CancellationToken ct) => Send(new GetCustomerQuery(patientId), ct);

    [HttpPut("{patientId:int}")]
    public Task<IActionResult> Update(int patientId, [FromBody] ProfileRequest r, CancellationToken ct) =>
        SendNoContent(new UpdateCustomerCommand(patientId, r.FullName, r.Mobile, r.Gender, r.BirthDate, r.NationalId, r.Address, r.Notes), ct);

    [HttpPost("{patientId:int}/consents")]
    public Task<ActionResult<bool>> RecordConsent(int patientId, [FromBody] ConsentRequest r, CancellationToken ct) =>
        Send(new RecordConsentCommand(patientId, r.Type, r.Granted, r.Channel), ct);

    [HttpGet("{patientId:int}/consents")]
    public Task<ActionResult<IReadOnlyList<PatientConsent>>> GetConsents(int patientId, CancellationToken ct) =>
        Send(new GetConsentHistoryQuery(patientId), ct);

    [HttpPost("{patientId:int}/conditions")]
    public Task<IActionResult> AddCondition(int patientId, [FromBody] ConditionRequest r, CancellationToken ct) =>
        SendNoContent(new AddChronicConditionCommand(patientId, r.ConditionCode, r.Note), ct);

    [HttpDelete("{patientId:int}/conditions/{conditionCode}")]
    public Task<IActionResult> RemoveCondition(int patientId, string conditionCode, CancellationToken ct) =>
        SendNoContent(new RemoveChronicConditionCommand(patientId, conditionCode), ct);

    /// <summary>CRM-03: purchases in every branch.</summary>
    [HttpGet("{patientId:int}/purchases")]
    public Task<ActionResult<IReadOnlyList<PurchaseHistoryLine>>> GetPurchases(int patientId, [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to, CancellationToken ct) =>
        Send(new GetPurchaseHistoryQuery(patientId, from, to), ct);

    #endregion

    #region Points (CRM-04)

    [HttpGet("{patientId:int}/points")]
    public Task<ActionResult<IReadOnlyList<LoyaltyEntryDto>>> GetPoints(int patientId, CancellationToken ct) =>
        Send(new GetLoyaltyHistoryQuery(patientId), ct);

    [HttpPost("{patientId:int}/points/adjustments")]
    public Task<ActionResult<int>> AdjustPoints(int patientId, [FromBody] PointsAdjustmentRequest r, CancellationToken ct) =>
        Send(new AdjustLoyaltyPointsCommand(patientId, r.Points, r.Reason), ct);

    #endregion

    #region Account (CRM-06)

    /// <summary>Opens, changes or (with null) closes the credit account.</summary>
    [HttpPut("{patientId:int}/credit-limit")]
    public Task<IActionResult> SetCreditLimit(int patientId, [FromBody] CreditLimitRequest r, CancellationToken ct) =>
        SendNoContent(new SetCreditLimitCommand(patientId, r.Limit), ct);

    /// <summary>Cash goes into the cashier's open shift as a pay-in. Returns the new balance.</summary>
    [HttpPost("{patientId:int}/credit/payments")]
    public Task<ActionResult<decimal>> CollectPayment(int patientId, [FromBody] CreditPaymentRequest r, CancellationToken ct) =>
        Send(new CollectCreditPaymentCommand(patientId, r.BranchId, r.Amount, r.Method, r.Reference), ct);

    [HttpPost("{patientId:int}/credit/adjustments")]
    public Task<ActionResult<decimal>> AdjustCredit(int patientId, [FromBody] CreditAdjustmentRequest r, CancellationToken ct) =>
        Send(new AdjustCreditCommand(patientId, r.Amount, r.Reason), ct);

    [HttpGet("{patientId:int}/credit/statement")]
    public Task<ActionResult<CreditStatementDto>> GetStatement(int patientId, [FromQuery] DateOnly from, [FromQuery] DateOnly to,
        CancellationToken ct) =>
        Send(new GetCreditStatementQuery(patientId, from, to), ct);

    [HttpGet("credit-balances")]
    public Task<ActionResult<IReadOnlyList<CreditBalanceLine>>> GetBalances(CancellationToken ct) => Send(new GetCreditBalancesQuery(), ct);

    #endregion

    #region Privacy requests (CRM-08)

    /// <summary>Everything held about the customer, as JSON. Audited, never cached.</summary>
    [HttpGet("{patientId:int}/data-export")]
    public async Task<IActionResult> ExportData(int patientId, CancellationToken ct)
    {
        var result = await Dispatcher.SendAsync(new ExportCustomerDataQuery(patientId), ct);
        if (result.IsFailure) return ToProblem(result.Error);

        Response.Headers.CacheControl = "no-store";
        return File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
    }

    [HttpPost("{patientId:int}/anonymise")]
    public Task<IActionResult> Anonymise(int patientId, [FromBody] AnonymiseRequest r, CancellationToken ct) =>
        SendNoContent(new AnonymiseCustomerCommand(patientId, r.Reason), ct);

    #endregion
}

#endregion

#region Loyalty settings, refill reminders, campaigns

[Route("api/loyalty")]
public sealed class LoyaltyController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    [HttpGet("program")]
    public Task<ActionResult<LoyaltyProgramDto>> Get(CancellationToken ct) => Send(new GetLoyaltyProgramQuery(), ct);

    [HttpPut("program")]
    public Task<IActionResult> Configure([FromBody] ConfigureLoyaltyCommand command, CancellationToken ct) => SendNoContent(command, ct);
}

[Route("api/refill-reminders")]
public sealed class RefillRemindersController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    /// <summary>A reminder for a medicine sold without a dosed prescription.</summary>
    [HttpPost]
    public Task<ActionResult<long>> Schedule([FromBody] ScheduleRefillReminderCommand command, CancellationToken ct) => Send(command, ct);

    [HttpGet]
    public Task<ActionResult<IReadOnlyList<RefillReminderDto>>> Get([FromQuery] DateOnly from, [FromQuery] DateOnly to,
        [FromQuery] RefillReminderStatus? status, CancellationToken ct) =>
        Send(new GetRefillRemindersQuery(from, to, status), ct);
}

[Route("api/campaigns")]
public sealed class CampaignsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    /// <summary>How many customers a segment matches and how many may be messaged (BR-CRM-1).</summary>
    [HttpPost("preview")]
    public Task<ActionResult<SegmentPreviewDto>> Preview([FromBody] SegmentCriteria criteria, CancellationToken ct) =>
        Send(new PreviewSegmentQuery(criteria), ct);

    [HttpPost]
    public Task<ActionResult<int>> Create([FromBody] CreateCampaignCommand command, CancellationToken ct) => SendCreated(command, ct);

    [HttpPost("{campaignId:int}/send")]
    public Task<ActionResult<int>> SendCampaign(int campaignId, CancellationToken ct) => Send(new SendCampaignCommand(campaignId), ct);

    [HttpGet]
    public Task<ActionResult<IReadOnlyList<CampaignDto>>> Get(CancellationToken ct) => Send(new GetCampaignsQuery(), ct);
}

#endregion
