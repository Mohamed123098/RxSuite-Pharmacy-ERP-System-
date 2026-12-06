using RxSuite.Domain.Common;

namespace RxSuite.Domain.Insurance;

// BRD 8.10 claims side: the insured sale (key data "Insurance sale"), the monthly claim batch per
// insurer (INS-07, BR-INS-3) and the insurer's payments and rejections (INS-08, US-INS-3).

#region Enums

public enum InsuranceSaleStatus : byte { Unclaimed = 1, Claimed = 2, Paid = 3, PartiallyPaid = 4, Rejected = 5 }

public enum ClaimBatchStatus : byte { Draft = 1, Submitted = 2, Settled = 3 }

#endregion

#region Insurance sale

/// <summary>
/// The insurer's side of one receipt: who is covered, on which approval, and the split. The insurer
/// share is what the pharmacy will claim; the patient paid the rest at the till.
/// </summary>
public sealed class InsuranceSale : TenantEntity<long>
{
    private readonly List<InsuredLineShare> _lines = [];

    public long SaleId { get; private set; }
    public int BranchId { get; private set; }
    public int CardId { get; private set; }
    public int PlanId { get; private set; }
    public int InsurerId { get; private set; }
    public int? PrescriptionId { get; private set; }
    public int? PreApprovalId { get; private set; }

    /// <summary>INS-03: the insurer's eligibility reference (from its API, or typed after a phone call).</summary>
    public string EligibilityReference { get; private set; } = string.Empty;
    /// <summary>The insurer's share worked out at the till. It never changes.</summary>
    public decimal InsurerShare { get; private set; }
    public decimal PatientShare { get; private set; }

    /// <summary>The amount asked for in the current claim: the share, or what was rejected when resubmitted.</summary>
    public decimal ClaimAmount { get; private set; }
    public InsuranceSaleStatus Status { get; private set; }
    public int? ClaimBatchId { get; private set; }
    /// <summary>Everything the insurer has paid for this sale, over all claims.</summary>
    public decimal PaidAmount { get; private set; }

    /// <summary>The rejected part of the last answer, until it is resubmitted.</summary>
    public decimal RejectedAmount { get; private set; }
    public string? RejectionReason { get; private set; }
    public int ResubmissionCount { get; private set; }
    public DateTime SoldAtUtc { get; private set; }
    public IReadOnlyList<InsuredLineShare> Lines => _lines;

    private InsuranceSale() { }

    public static InsuranceSale Create(int tenantId, long saleId, int branchId, InsuranceCard card, InsurancePlan plan,
        int? prescriptionId, int? preApprovalId, string eligibilityReference, InsuranceSplit split, DateTime soldAtUtc)
    {
        var sale = new InsuranceSale
        {
            TenantId = tenantId, SaleId = saleId, BranchId = branchId, CardId = card.Id, PlanId = plan.Id,
            InsurerId = plan.InsurerId, PrescriptionId = prescriptionId, PreApprovalId = preApprovalId,
            EligibilityReference = eligibilityReference.Trim(), InsurerShare = split.InsurerTotal,
            ClaimAmount = split.InsurerTotal, PatientShare = split.PatientTotal, Status = InsuranceSaleStatus.Unclaimed, SoldAtUtc = soldAtUtc
        };
        sale._lines.AddRange(split.Lines);
        return sale;
    }

    public void LoadLines(IEnumerable<InsuredLineShare> lines) => _lines.AddRange(lines);

    /// <summary>What the insurer still owes: claimed, not yet paid or rejected.</summary>
    public decimal Outstanding => Status is InsuranceSaleStatus.Claimed ? ClaimAmount : 0;

    internal void AddToBatch(int batchId)
    {
        if (Status != InsuranceSaleStatus.Unclaimed) throw new DomainException($"Sale {SaleId} is already {Status}.");
        Status = InsuranceSaleStatus.Claimed;
        ClaimBatchId = batchId;
    }

    /// <summary>INS-08: the insurer's answer for this sale. Paid plus rejected must equal the amount claimed.</summary>
    public void Settle(decimal paid, decimal rejected, string? reason)
    {
        if (Status != InsuranceSaleStatus.Claimed) throw new DomainException($"Sale {SaleId} is not waiting for payment ({Status}).");
        if (paid < 0 || rejected < 0 || paid + rejected != ClaimAmount)
            throw new DomainException($"Sale {SaleId}: paid and rejected must add up to the claimed {ClaimAmount:0.00} EGP.");
        if (rejected > 0 && string.IsNullOrWhiteSpace(reason)) throw new DomainException($"Sale {SaleId}: the rejection reason is required.");

        PaidAmount += paid;
        RejectedAmount = rejected;
        RejectionReason = rejected > 0 ? reason!.Trim() : null;
        Status = rejected == 0 ? InsuranceSaleStatus.Paid
            : PaidAmount == 0 ? InsuranceSaleStatus.Rejected
            : InsuranceSaleStatus.PartiallyPaid;
    }

    /// <summary>INS-08 resubmission: a rejected amount goes into the next batch as a new claim for that amount.</summary>
    public void Resubmit()
    {
        if (Status is not (InsuranceSaleStatus.Rejected or InsuranceSaleStatus.PartiallyPaid))
            throw new DomainException($"Only rejected claims can be resubmitted (sale {SaleId} is {Status}).");

        ClaimAmount = RejectedAmount;
        RejectedAmount = 0;
        RejectionReason = null;
        ClaimBatchId = null;
        ResubmissionCount++;
        Status = InsuranceSaleStatus.Unclaimed;
    }
}

#endregion

#region Claim batch

/// <summary>A sale that could not go into a batch, and why (BR-INS-3).</summary>
public sealed record ClaimExclusion(long SaleId, string Reason);

/// <summary>
/// AGGREGATE ROOT. One insurer's claim for a month (INS-07). Built from the unclaimed insured sales
/// of the period; sales without a prescription image are left out (BR-INS-3).
/// </summary>
public sealed class ClaimBatch : TenantEntity<int>
{
    public int InsurerId { get; private set; }
    public int Year { get; private set; }
    public int Month { get; private set; }
    public ClaimBatchStatus Status { get; private set; }
    public int SaleCount { get; private set; }
    public decimal ClaimedTotal { get; private set; }
    public decimal PaidTotal { get; private set; }
    public decimal RejectedTotal { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? SubmittedAtUtc { get; private set; }

    private ClaimBatch() { }

    /// <param name="hasPrescriptionImage">Whether each sale has a prescription with an image attached.</param>
    public static (ClaimBatch Batch, IReadOnlyList<ClaimExclusion> Excluded) Create(int tenantId, int insurerId, int year, int month,
        IReadOnlyList<InsuranceSale> candidates, Func<InsuranceSale, bool> hasPrescriptionImage, DateTime nowUtc)
    {
        if (month is < 1 or > 12) throw new DomainException("The month is not valid.");

        var excluded = candidates.Where(s => !hasPrescriptionImage(s))
            .Select(s => new ClaimExclusion(s.SaleId, "No prescription image attached (BR-INS-3).")).ToList();
        var included = candidates.Where(hasPrescriptionImage).ToList();
        if (included.Count == 0) throw new DomainException("No sale of this insurer and month can be claimed.");

        var batch = new ClaimBatch
        {
            TenantId = tenantId, InsurerId = insurerId, Year = year, Month = month, Status = ClaimBatchStatus.Draft,
            SaleCount = included.Count, ClaimedTotal = included.Sum(s => s.ClaimAmount), CreatedAtUtc = nowUtc
        };
        return (batch, excluded);
    }

    /// <summary>Marks the sales as claimed once the batch has its Id.</summary>
    public void Claim(IEnumerable<InsuranceSale> sales)
    {
        foreach (var sale in sales) sale.AddToBatch(Id);
    }

    public void Submit(DateTime nowUtc)
    {
        if (Status != ClaimBatchStatus.Draft) throw new DomainException($"This batch is already {Status}.");
        Status = ClaimBatchStatus.Submitted;
        SubmittedAtUtc = nowUtc;
    }

    /// <summary>INS-08: adds a payment's results; the batch is settled when every sale has an answer.</summary>
    public void RecordResults(decimal paid, decimal rejected, bool allSalesAnswered)
    {
        if (Status == ClaimBatchStatus.Draft) throw new DomainException("Submit the batch before recording payments.");
        PaidTotal += paid;
        RejectedTotal += rejected;
        if (allSalesAnswered) Status = ClaimBatchStatus.Settled;
    }
}

#endregion
