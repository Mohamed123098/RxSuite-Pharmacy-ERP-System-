using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Insurance;
using RxSuite.Domain.Sales;

namespace RxSuite.Application.Features.Sales;

// The insurance part of a sale (BRD 8.10), kept out of the sale handler like the dispensing rules:
//   INS-02/03  a valid card on a valid plan, and an eligibility reference (API or phone)
//   BR-INS-2   contract prices instead of retail prices
//   INS-04     a usable pre-approval of the same card, for items that need one
//   INS-05     the split: the insurer's share becomes an "insurance credit" payment, the patient pays the rest

#region Request and context

/// <param name="EligibilityReference">The reference given by the insurer on the phone when it has no API (INS-03).</param>
public sealed record InsuranceRequest(int CardId, string? EligibilityReference = null, int? PreApprovalId = null);

/// <summary>Everything the sale needs to price and split an insured receipt.</summary>
internal sealed record InsuranceContext(InsuranceCard Card, InsurancePlan Plan, PreApproval? PreApproval,
    string EligibilityReference, decimal InsurerShareThisYear);

internal interface IInsuranceAtTill
{
    Task<Result<InsuranceContext>> PrepareAsync(CreateSaleCommand c, CancellationToken ct);
}

#endregion

#region Implementation

internal sealed class InsuranceAtTill(IInsuranceRepository insurance, IInsuranceEligibilityGateway gateway, IClock clock)
    : IInsuranceAtTill
{
    public async Task<Result<InsuranceContext>> PrepareAsync(CreateSaleCommand c, CancellationToken ct)
    {
        var request = c.Insurance!;

        // Contract prices are the agreed prices: no counter discounts on an insured receipt.
        if (c.InvoiceDiscountPercent != 0 || c.Lines.Any(l => l.DiscountPercent != 0))
            return Error.Validation("Insurance.NoDiscount", "Discounts cannot be given on an insured sale; the contract price applies.");

        var card = await insurance.GetCardAsync(request.CardId, ct);
        if (card is null) return Errors.NotFound("InsuranceCard", request.CardId);
        if (!card.IsValidOn(clock.Today)) return Error.Conflict("Insurance.CardInvalid", "The insurance card is expired or inactive.");

        var plan = (await insurance.GetPlanAsync(card.PlanId, ct))!;
        var insurer = (await insurance.GetInsurerAsync(plan.InsurerId, ct))!;
        if (!plan.IsValidOn(clock.Today) || !insurer.IsActive)
            return Error.Conflict("Insurance.PlanInvalid", "The insurer's plan is not valid today.");

        #region INS-03 eligibility

        var online = await gateway.CheckAsync(insurer.Code, card.MemberId, ct);
        string reference;
        if (online.Checked)
        {
            if (!online.Eligible) return Error.Conflict("Insurance.NotEligible", online.Message ?? "The insurer says the member is not eligible.");
            reference = online.Reference ?? "API";
        }
        else if (string.IsNullOrWhiteSpace(request.EligibilityReference))
            return Error.Validation("Insurance.EligibilityRequired",
                $"Call {insurer.Name} to confirm the member and enter the reference number.");
        else
            reference = request.EligibilityReference.Trim();

        #endregion

        PreApproval? approval = null;
        if (request.PreApprovalId is { } approvalId)
        {
            approval = await insurance.GetPreApprovalAsync(approvalId, ct);
            if (approval is null || approval.CardId != card.Id) return Errors.NotFound("PreApproval", approvalId);
            if (!approval.IsUsable) return Error.Conflict("Insurance.PreApprovalUnusable", $"This pre-approval is {approval.Status} or already used.");
        }

        // The annual limit counts the calendar year in Cairo.
        var yearStart = new DateOnly(clock.Today.Year, 1, 1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddHours(-2);
        var used = await insurance.GetInsurerShareSinceAsync(card.Id, yearStart, ct);

        return new InsuranceContext(card, plan, approval, reference, used);
    }
}

internal static class InsuranceSaleMath
{
    /// <summary>INS-05: the insurer's share is tendered as a credit payment before the patient pays.</summary>
    public static TenderedPayment InsurerPayment(InsuranceSplit split, InsuranceContext ctx) =>
        new(PaymentMethod.InsuranceCredit, split.InsurerTotal, ctx.Card.MemberId);
}

#endregion
