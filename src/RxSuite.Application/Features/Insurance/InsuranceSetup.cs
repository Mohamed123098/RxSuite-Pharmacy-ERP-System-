using System.Globalization;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Insurance;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Insurance;

// USE CASES (BRD 8.10): insurers and plans (INS-01), patient cards and the eligibility check
// (INS-02, INS-03), pre-approvals with their documents (INS-04, INS-06).

#region Read models

public sealed class InsurerDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public int PlanCount { get; set; }
}

public sealed class InsuranceCardDto
{
    public int Id { get; set; }
    public int PlanId { get; set; }
    public string PlanName { get; set; } = string.Empty;
    public string InsurerName { get; set; } = string.Empty;
    public string MemberId { get; set; } = string.Empty;
    public DateOnly ValidFrom { get; set; }
    public DateOnly ValidTo { get; set; }
    public string? PrincipalMemberId { get; set; }
    public string? Relationship { get; set; }
    public bool HasImage { get; set; }
}

public sealed class PreApprovalSummaryDto
{
    public int Id { get; set; }
    public int CardId { get; set; }
    public string PatientName { get; set; } = string.Empty;
    public string InsurerName { get; set; } = string.Empty;
    public PreApprovalStatus Status { get; set; }
    public string? ApprovalNumber { get; set; }
    public DateTime RequestedAtUtc { get; set; }
    public DateTime? DecidedAtUtc { get; set; }
    public long? UsedBySaleId { get; set; }
}

/// <summary>The counter's answer to "is this card good today, and what does it cover?".</summary>
public sealed record EligibilityDto(int CardId, bool CardValid, bool PlanValid, bool CheckedOnline, bool? Eligible,
    string? Reference, string Message);

#endregion

#region Insurers and plans (INS-01)

[RequiresPermission(Permissions.InsuranceManage)]
public sealed record CreateInsurerCommand(string Name, string Code) : ICommand<int>;

internal sealed class CreateInsurerHandler(IInsuranceRepository insurance, ICurrentUser currentUser, IAuditTrail audit)
    : IRequestHandler<CreateInsurerCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreateInsurerCommand c, CancellationToken ct)
    {
        var insurer = Insurer.Create(currentUser.TenantId, c.Name, c.Code);
        if ((await insurance.GetInsurersAsync(ct)).Any(i => i.Code == insurer.Code))
            return Error.Conflict("Insurer.CodeTaken", $"The code {insurer.Code} is already used.");

        var id = await insurance.AddInsurerAsync(insurer, ct);
        await audit.RecordAsync("Insurance", "InsurerCreated", id, newValue: insurer.Name, ct: ct);
        return id;
    }
}

[RequiresPermission(Permissions.InsuranceCards)]
public sealed record GetInsurersQuery : IQuery<IReadOnlyList<InsurerDto>>;

internal sealed class GetInsurersHandler(IInsuranceRepository insurance) : IRequestHandler<GetInsurersQuery, IReadOnlyList<InsurerDto>>
{
    public async Task<Result<IReadOnlyList<InsurerDto>>> HandleAsync(GetInsurersQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<InsurerDto>>.Success(await insurance.GetInsurersAsync(ct));
}

/// <summary>A plan of an insurer's contract: coverage, co-pay, limits, formulary and contract prices.</summary>
[RequiresPermission(Permissions.InsuranceManage)]
public sealed record CreatePlanCommand(int InsurerId, string Name, DateOnly ValidFrom, DateOnly ValidTo,
    decimal PrescriptionCoverage, decimal OverTheCounterCoverage, decimal ControlledCoverage, decimal FixedCoPayPerVisit,
    decimal? PerVisitLimit, decimal? AnnualLimit, FormularyMode FormularyMode, decimal ContractDiscountPercent,
    IReadOnlyList<PlanItem>? Items) : ICommand<int>;

internal sealed class CreatePlanHandler(IInsuranceRepository insurance, IItemRepository items, ICurrentUser currentUser,
    IAuditTrail audit) : IRequestHandler<CreatePlanCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreatePlanCommand c, CancellationToken ct)
    {
        if (await insurance.GetInsurerAsync(c.InsurerId, ct) is null) return Errors.NotFound("Insurer", c.InsurerId);

        var planItems = c.Items ?? [];
        var known = (await items.GetByIdsAsync(planItems.Select(i => i.ItemId).Distinct(), ct)).Select(i => i.Id).ToHashSet();
        if (planItems.FirstOrDefault(i => !known.Contains(i.ItemId)) is { } unknown) return Errors.NotFound("Item", unknown.ItemId);

        var plan = InsurancePlan.Create(currentUser.TenantId, c.InsurerId, c.Name, c.ValidFrom, c.ValidTo, c.PrescriptionCoverage,
            c.OverTheCounterCoverage, c.ControlledCoverage, c.FixedCoPayPerVisit, c.PerVisitLimit, c.AnnualLimit, c.FormularyMode,
            c.ContractDiscountPercent, planItems);

        var id = await insurance.AddPlanAsync(plan, ct);
        await audit.RecordAsync("Insurance", "PlanCreated", id, newValue: plan.Name, ct: ct);
        return id;
    }
}

#endregion

#region Patient cards and eligibility (INS-02, INS-03)

[RequiresPermission(Permissions.InsuranceCards)]
public sealed record CreateInsuranceCardCommand(int PatientId, int PlanId, string MemberId, DateOnly ValidFrom, DateOnly ValidTo,
    string? PrincipalMemberId, string? Relationship) : ICommand<int>;

internal sealed class CreateInsuranceCardHandler(IInsuranceRepository insurance, IPatientRepository patients,
    ICurrentUser currentUser, IAuditTrail audit) : IRequestHandler<CreateInsuranceCardCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreateInsuranceCardCommand c, CancellationToken ct)
    {
        if (await patients.GetByIdAsync(c.PatientId, ct) is null) return Errors.NotFound("Patient", c.PatientId);
        if (await insurance.GetPlanAsync(c.PlanId, ct) is null) return Errors.NotFound("Plan", c.PlanId);

        var card = InsuranceCard.Create(currentUser.TenantId, c.PatientId, c.PlanId, c.MemberId, c.ValidFrom, c.ValidTo,
            c.PrincipalMemberId, c.Relationship);
        var id = await insurance.AddCardAsync(card, ct);
        await audit.RecordAsync("Insurance", "CardRegistered", id, newValue: card.MemberId, ct: ct);
        return id;
    }
}

/// <summary>INS-02: the photo of the card, stored encrypted like prescription images.</summary>
[RequiresPermission(Permissions.InsuranceCards)]
public sealed record AddInsuranceCardImageCommand(int CardId, string ContentType, byte[] Content) : ICommand<Unit>;

internal sealed class AddInsuranceCardImageHandler(IInsuranceRepository insurance, IPrescriptionImageStore store,
    ICurrentUser currentUser, BusinessRules rules) : IRequestHandler<AddInsuranceCardImageCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(AddInsuranceCardImageCommand c, CancellationToken ct)
    {
        if (DocumentChecks.Validate(c.Content, c.ContentType, rules) is { } invalid) return invalid;
        if (await insurance.GetCardAsync(c.CardId, ct) is null) return Errors.NotFound("InsuranceCard", c.CardId);

        await insurance.SetCardImageAsync(c.CardId, await store.SaveAsync(currentUser.TenantId, c.Content, ct), ct);
        return Unit.Value;
    }
}

[RequiresPermission(Permissions.InsuranceCards)]
public sealed record GetPatientCardsQuery(int PatientId) : IQuery<IReadOnlyList<InsuranceCardDto>>;

internal sealed class GetPatientCardsHandler(IInsuranceRepository insurance)
    : IRequestHandler<GetPatientCardsQuery, IReadOnlyList<InsuranceCardDto>>
{
    public async Task<Result<IReadOnlyList<InsuranceCardDto>>> HandleAsync(GetPatientCardsQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<InsuranceCardDto>>.Success(await insurance.GetCardsByPatientAsync(q.PatientId, ct));
}

/// <summary>
/// INS-03: checks the card and plan dates, then asks the insurer's API when there is one. Without
/// an API the cashier calls the insurer and types the reference into the sale.
/// </summary>
[RequiresPermission(Permissions.InsuranceCards)]
public sealed record CheckEligibilityQuery(int CardId) : IQuery<EligibilityDto>;

internal sealed class CheckEligibilityHandler(IInsuranceRepository insurance, IInsuranceEligibilityGateway gateway, IClock clock)
    : IRequestHandler<CheckEligibilityQuery, EligibilityDto>
{
    public async Task<Result<EligibilityDto>> HandleAsync(CheckEligibilityQuery q, CancellationToken ct)
    {
        var card = await insurance.GetCardAsync(q.CardId, ct);
        if (card is null) return Errors.NotFound("InsuranceCard", q.CardId);
        var plan = (await insurance.GetPlanAsync(card.PlanId, ct))!;
        var insurer = (await insurance.GetInsurerAsync(plan.InsurerId, ct))!;

        var cardValid = card.IsValidOn(clock.Today);
        var planValid = plan.IsValidOn(clock.Today) && insurer.IsActive;
        if (!cardValid || !planValid)
            return new EligibilityDto(card.Id, cardValid, planValid, false, false, null,
                !cardValid ? "The card is expired or inactive." : "The insurer's plan is not valid today.");

        var online = await gateway.CheckAsync(insurer.Code, card.MemberId, ct);
        return online.Checked
            ? new EligibilityDto(card.Id, true, true, true, online.Eligible, online.Reference, online.Message ?? (online.Eligible ? "Eligible." : "Not eligible."))
            : new EligibilityDto(card.Id, true, true, false, null, null,
                $"No online check for {insurer.Name}: call the insurer and enter the reference number on the sale.");
    }
}

#endregion

#region Pre-approvals (INS-04, INS-06)

/// <summary>Quantities in the smallest unit.</summary>
public sealed record PreApprovalItemRequest(int ItemId, int Quantity);

[RequiresPermission(Permissions.InsuranceCards)]
public sealed record RequestPreApprovalCommand(int CardId, int? PrescriptionId, IReadOnlyList<PreApprovalItemRequest> Items)
    : ICommand<int>;

internal sealed class RequestPreApprovalHandler(IInsuranceRepository insurance, ICurrentUser currentUser, IClock clock, IAuditTrail audit)
    : IRequestHandler<RequestPreApprovalCommand, int>
{
    public async Task<Result<int>> HandleAsync(RequestPreApprovalCommand c, CancellationToken ct)
    {
        if (await insurance.GetCardAsync(c.CardId, ct) is null) return Errors.NotFound("InsuranceCard", c.CardId);

        var approval = PreApproval.Create(currentUser.TenantId, c.CardId, c.PrescriptionId,
            (c.Items ?? []).Select(i => (i.ItemId, i.Quantity)), clock.UtcNow);
        var id = await insurance.AddPreApprovalAsync(approval, ct);
        await audit.RecordAsync("Insurance", "PreApprovalRequested", id, ct: ct);
        return id;
    }
}

/// <summary>What the insurer answered: granted quantity per item (0 = refused) and the approval number.</summary>
[RequiresPermission(Permissions.InsuranceCards)]
public sealed record RecordPreApprovalDecisionCommand(int PreApprovalId, IReadOnlyList<PreApprovalItemRequest> Approved,
    string? ApprovalNumber, string? Note) : ICommand<PreApprovalStatus>;

internal sealed class RecordPreApprovalDecisionHandler(IInsuranceRepository insurance, IClock clock, IAuditTrail audit)
    : IRequestHandler<RecordPreApprovalDecisionCommand, PreApprovalStatus>
{
    public async Task<Result<PreApprovalStatus>> HandleAsync(RecordPreApprovalDecisionCommand c, CancellationToken ct)
    {
        var approval = await insurance.GetPreApprovalAsync(c.PreApprovalId, ct);
        if (approval is null) return Errors.NotFound("PreApproval", c.PreApprovalId);

        approval.Decide((c.Approved ?? []).ToDictionary(a => a.ItemId, a => a.Quantity), c.ApprovalNumber, c.Note, clock.UtcNow);
        await insurance.UpdatePreApprovalAsync(approval, ct);
        await audit.RecordAsync("Insurance", "PreApprovalDecided", approval.Id, newValue: approval.Status.ToString(),
            reason: approval.ApprovalNumber, ct: ct);
        return approval.Status;
    }
}

[RequiresPermission(Permissions.InsuranceCards)]
public sealed record AddPreApprovalDocumentCommand(int PreApprovalId, string ContentType, byte[] Content) : ICommand<Unit>;

internal sealed class AddPreApprovalDocumentHandler(IInsuranceRepository insurance, IPrescriptionImageStore store,
    ICurrentUser currentUser, BusinessRules rules) : IRequestHandler<AddPreApprovalDocumentCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(AddPreApprovalDocumentCommand c, CancellationToken ct)
    {
        if (DocumentChecks.Validate(c.Content, c.ContentType, rules) is { } invalid) return invalid;

        var approval = await insurance.GetPreApprovalAsync(c.PreApprovalId, ct);
        if (approval is null) return Errors.NotFound("PreApproval", c.PreApprovalId);

        approval.AttachDocument(await store.SaveAsync(currentUser.TenantId, c.Content, ct));
        await insurance.UpdatePreApprovalAsync(approval, ct);
        return Unit.Value;
    }
}

/// <summary>The approvals tracker: filter by status.</summary>
[RequiresPermission(Permissions.InsuranceCards)]
public sealed record GetPreApprovalsQuery(PreApprovalStatus? Status) : IQuery<IReadOnlyList<PreApprovalSummaryDto>>;

internal sealed class GetPreApprovalsHandler(IInsuranceRepository insurance)
    : IRequestHandler<GetPreApprovalsQuery, IReadOnlyList<PreApprovalSummaryDto>>
{
    public async Task<Result<IReadOnlyList<PreApprovalSummaryDto>>> HandleAsync(GetPreApprovalsQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<PreApprovalSummaryDto>>.Success(await insurance.GetPreApprovalsAsync(q.Status, ct));
}

#endregion

#region Shared document checks

/// <summary>Same rules as prescription images: size limit and a type that matches the file's first bytes.</summary>
internal static class DocumentChecks
{
    public static Error? Validate(byte[]? content, string contentType, BusinessRules rules)
    {
        if (content is null || content.Length == 0) return Error.Validation("Image.Empty", "The file is empty.");
        if (content.Length > rules.Clinical.MaxImageBytes)
            return Error.Validation("Image.TooLarge",
                $"The file is larger than {(rules.Clinical.MaxImageBytes / 1024 / 1024).ToString(CultureInfo.InvariantCulture)} MB.");
        return ImageSignature.Detect(content) is { } detected && detected.Equals(contentType, StringComparison.OrdinalIgnoreCase)
            ? null
            : Error.Validation("Image.Type", "Only JPEG, PNG or PDF files are accepted.");
    }
}

#endregion
