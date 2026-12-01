using RxSuite.Domain.Catalog;
using RxSuite.Domain.Common;

namespace RxSuite.Domain.Insurance;

// BRD 8.10 "Insurance": insurers and their plans (INS-01), patient cards (INS-02), pre-approvals
// (INS-04) and the split of a receipt between insurer and patient (INS-05, US-INS-1, AC-INS-1).
// Claims and payments live in Claims.cs.

#region Enums

/// <summary>INS-01 coverage by category. Worked out from the item: controlled, Rx-only or over the counter.</summary>
public enum CoverageCategory : byte { Prescription = 1, OverTheCounter = 2, Controlled = 3 }

/// <summary>Open: every item is covered unless excluded. Closed: only the items listed are covered.</summary>
public enum FormularyMode : byte { Open = 1, Closed = 2 }

public enum PlanItemRule : byte { Covered = 1, Excluded = 2, RequiresApproval = 3 }

public enum PreApprovalStatus : byte { Pending = 1, Approved = 2, Partial = 3, Rejected = 4 }

#endregion

#region Insurer

/// <summary>An insurance company, syndicate, corporate scheme or TPA.</summary>
public sealed class Insurer : TenantEntity<int>
{
    public string Name { get; private set; } = string.Empty;

    /// <summary>Short code used in claim files and by an eligibility API.</summary>
    public string Code { get; private set; } = string.Empty;
    public bool IsActive { get; private set; }

    private Insurer() { }

    public static Insurer Create(int tenantId, string name, string code)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("The insurer's name is required.");
        if (string.IsNullOrWhiteSpace(code)) throw new DomainException("The insurer's code is required.");
        return new Insurer { TenantId = tenantId, Name = name.Trim(), Code = code.Trim().ToUpperInvariant(), IsActive = true };
    }
}

#endregion

#region Plan and contract

/// <summary>INS-01 formulary and contract price of one item. ContractPrice is a box price, VAT included.</summary>
public sealed record PlanItem(int ItemId, PlanItemRule Rule, decimal? ContractPrice);

/// <summary>
/// AGGREGATE ROOT. A plan of an insurer's contract: coverage per category, co-pay, limits, the
/// formulary and contract prices, valid between two dates (INS-01).
/// </summary>
public sealed class InsurancePlan : TenantEntity<int>
{
    private readonly List<PlanItem> _items = [];

    public int InsurerId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public DateOnly ValidFrom { get; private set; }
    public DateOnly ValidTo { get; private set; }

    /// <summary>Share the insurer pays, in percent, per category.</summary>
    public decimal PrescriptionCoverage { get; private set; }
    public decimal OverTheCounterCoverage { get; private set; }
    public decimal ControlledCoverage { get; private set; }

    /// <summary>Fixed amount the patient pays per visit, on top of the percentage split. 0 for none.</summary>
    public decimal FixedCoPayPerVisit { get; private set; }

    /// <summary>Most the insurer pays for one receipt. Null: no limit.</summary>
    public decimal? PerVisitLimit { get; private set; }

    /// <summary>Most the insurer pays for one card in a calendar year. Null: no limit.</summary>
    public decimal? AnnualLimit { get; private set; }
    public FormularyMode FormularyMode { get; private set; }

    /// <summary>Discount on the retail price for items without a contract price (BR-INS-2).</summary>
    public decimal ContractDiscountPercent { get; private set; }
    public IReadOnlyList<PlanItem> Items => _items;

    private InsurancePlan() { }

    public static InsurancePlan Create(int tenantId, int insurerId, string name, DateOnly validFrom, DateOnly validTo,
        decimal prescriptionCoverage, decimal overTheCounterCoverage, decimal controlledCoverage, decimal fixedCoPayPerVisit,
        decimal? perVisitLimit, decimal? annualLimit, FormularyMode formularyMode, decimal contractDiscountPercent,
        IEnumerable<PlanItem> items)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("The plan's name is required.");
        if (validTo < validFrom) throw new DomainException("The plan ends before it starts.");
        foreach (var pct in new[] { prescriptionCoverage, overTheCounterCoverage, controlledCoverage, contractDiscountPercent })
            if (pct is < 0 or > 100) throw new DomainException("Percentages must be between 0 and 100.");
        if (fixedCoPayPerVisit < 0 || perVisitLimit <= 0 || annualLimit <= 0)
            throw new DomainException("Co-pay must not be negative and limits must be greater than zero.");
        if (!Enum.IsDefined(formularyMode)) throw new DomainException("The formulary mode is not valid.");

        var list = items.ToList();
        if (list.GroupBy(i => i.ItemId).Any(g => g.Count() > 1)) throw new DomainException("An item can appear only once in the formulary.");
        if (list.Any(i => i.ContractPrice <= 0)) throw new DomainException("Contract prices must be greater than zero.");

        var plan = new InsurancePlan
        {
            TenantId = tenantId, InsurerId = insurerId, Name = name.Trim(), ValidFrom = validFrom, ValidTo = validTo,
            PrescriptionCoverage = prescriptionCoverage, OverTheCounterCoverage = overTheCounterCoverage,
            ControlledCoverage = controlledCoverage, FixedCoPayPerVisit = fixedCoPayPerVisit, PerVisitLimit = perVisitLimit,
            AnnualLimit = annualLimit, FormularyMode = formularyMode, ContractDiscountPercent = contractDiscountPercent
        };
        plan._items.AddRange(list);
        return plan;
    }

    public void LoadItems(IEnumerable<PlanItem> items) => _items.AddRange(items);

    public bool IsValidOn(DateOnly day) => day >= ValidFrom && day <= ValidTo;

    public decimal CoverageFor(Item item) => CategoryOf(item) switch
    {
        CoverageCategory.Controlled => ControlledCoverage,
        CoverageCategory.Prescription => PrescriptionCoverage,
        _ => OverTheCounterCoverage
    };

    public static CoverageCategory CategoryOf(Item item) =>
        item.IsControlled ? CoverageCategory.Controlled : item.IsRxOnly ? CoverageCategory.Prescription : CoverageCategory.OverTheCounter;

    public PlanItem? ItemRule(int itemId) => _items.FirstOrDefault(i => i.ItemId == itemId);

    /// <summary>BR-INS-2: the contract price wins over the retail price; otherwise the contract discount applies.</summary>
    public decimal UnitPriceFor(Item item, UnitType unit, decimal roundingStep, decimal? branchBoxPrice)
    {
        if (ItemRule(item.Id)?.ContractPrice is { } contractBox) return item.PriceFor(unit, roundingStep, contractBox);

        var retail = item.PriceFor(unit, roundingStep, branchBoxPrice);
        return ContractDiscountPercent == 0 ? retail : Money.Round(retail * (1 - ContractDiscountPercent / 100m));
    }
}

#endregion

#region Insurance card

/// <summary>INS-02: a patient's membership of a plan. A dependant carries the principal member's ID.</summary>
public sealed class InsuranceCard : TenantEntity<int>
{
    public int PatientId { get; private set; }
    public int PlanId { get; private set; }
    public string MemberId { get; private set; } = string.Empty;
    public DateOnly ValidFrom { get; private set; }
    public DateOnly ValidTo { get; private set; }
    public string? PrincipalMemberId { get; private set; }
    public string? Relationship { get; private set; }

    /// <summary>Key of the encrypted card image in the document store.</summary>
    public string? ImageKey { get; private set; }
    public bool IsActive { get; private set; }

    private InsuranceCard() { }

    public static InsuranceCard Create(int tenantId, int patientId, int planId, string memberId, DateOnly validFrom,
        DateOnly validTo, string? principalMemberId, string? relationship)
    {
        if (string.IsNullOrWhiteSpace(memberId)) throw new DomainException("The member ID is required.");
        if (validTo < validFrom) throw new DomainException("The card expires before it starts.");
        if (principalMemberId is { Length: > 0 } && string.IsNullOrWhiteSpace(relationship))
            throw new DomainException("A dependant's card needs the relationship to the principal member.");

        return new InsuranceCard
        {
            TenantId = tenantId, PatientId = patientId, PlanId = planId, MemberId = memberId.Trim(), ValidFrom = validFrom,
            ValidTo = validTo, PrincipalMemberId = string.IsNullOrWhiteSpace(principalMemberId) ? null : principalMemberId.Trim(),
            Relationship = string.IsNullOrWhiteSpace(relationship) ? null : relationship.Trim(), IsActive = true
        };
    }

    public bool IsValidOn(DateOnly day) => IsActive && day >= ValidFrom && day <= ValidTo;

    public void AttachImage(string key) => ImageKey = key;
}

#endregion

#region Pre-approval (INS-04)

public sealed class PreApprovalLine
{
    public int ItemId { get; private set; }

    /// <summary>Smallest units asked for and granted.</summary>
    public int RequestedQuantity { get; private set; }
    public int? ApprovedQuantity { get; private set; }

    private PreApprovalLine() { }

    internal static PreApprovalLine Create(int itemId, int quantity) =>
        quantity <= 0 ? throw new DomainException("The requested quantity must be greater than zero.")
                      : new PreApprovalLine { ItemId = itemId, RequestedQuantity = quantity };

    internal void Decide(int approved) => ApprovedQuantity = approved < 0 || approved > RequestedQuantity
        ? throw new DomainException("The approved quantity must be between 0 and what was asked for.")
        : approved;
}

/// <summary>AGGREGATE ROOT. A request to the insurer to cover items that need approval first.</summary>
public sealed class PreApproval : TenantEntity<int>
{
    private readonly List<PreApprovalLine> _lines = [];

    public int CardId { get; private set; }
    public int? PrescriptionId { get; private set; }
    public PreApprovalStatus Status { get; private set; }
    public string? ApprovalNumber { get; private set; }
    public string? Note { get; private set; }

    /// <summary>INS-06: the insurer's approval letter, encrypted in the document store.</summary>
    public string? DocumentKey { get; private set; }
    public DateTime RequestedAtUtc { get; private set; }
    public DateTime? DecidedAtUtc { get; private set; }

    /// <summary>The approval is used by one insured sale only.</summary>
    public long? UsedBySaleId { get; private set; }
    public IReadOnlyList<PreApprovalLine> Lines => _lines;

    private PreApproval() { }

    public static PreApproval Create(int tenantId, int cardId, int? prescriptionId, IEnumerable<(int ItemId, int Quantity)> lines,
        DateTime nowUtc)
    {
        var approval = new PreApproval
        {
            TenantId = tenantId, CardId = cardId, PrescriptionId = prescriptionId, Status = PreApprovalStatus.Pending,
            RequestedAtUtc = nowUtc
        };
        approval._lines.AddRange(lines.Select(l => PreApprovalLine.Create(l.ItemId, l.Quantity)));
        if (approval._lines.Count == 0) throw new DomainException("A pre-approval needs at least one item.");
        if (approval._lines.GroupBy(l => l.ItemId).Any(g => g.Count() > 1)) throw new DomainException("Each item can appear only once.");
        return approval;
    }

    public void LoadLines(IEnumerable<PreApprovalLine> lines) => _lines.AddRange(lines);

    /// <summary>
    /// Records the insurer's answer. Every line gets a granted quantity; the status follows from them:
    /// all granted is Approved, some is Partial, none is Rejected.
    /// </summary>
    public void Decide(IReadOnlyDictionary<int, int> approvedByItem, string? approvalNumber, string? note, DateTime nowUtc)
    {
        if (Status != PreApprovalStatus.Pending) throw new DomainException($"This pre-approval was already decided ({Status}).");

        // Everything is checked before anything changes, so a refused answer leaves the request as it was.
        int GrantedFor(PreApprovalLine line) => approvedByItem.TryGetValue(line.ItemId, out var q) ? q : 0;
        if (_lines.FirstOrDefault(l => GrantedFor(l) < 0 || GrantedFor(l) > l.RequestedQuantity) is { } wrong)
            throw new DomainException($"Item {wrong.ItemId}: between 0 and {wrong.RequestedQuantity} can be approved.");

        var status = _lines.All(l => GrantedFor(l) == 0) ? PreApprovalStatus.Rejected
            : _lines.All(l => GrantedFor(l) == l.RequestedQuantity) ? PreApprovalStatus.Approved
            : PreApprovalStatus.Partial;
        if (status != PreApprovalStatus.Rejected && string.IsNullOrWhiteSpace(approvalNumber))
            throw new DomainException("The insurer's approval number is required.");

        foreach (var line in _lines) line.Decide(GrantedFor(line));
        Status = status;
        ApprovalNumber = string.IsNullOrWhiteSpace(approvalNumber) ? null : approvalNumber.Trim();
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        DecidedAtUtc = nowUtc;
    }

    public void AttachDocument(string key) => DocumentKey = key;

    public bool IsUsable => Status is PreApprovalStatus.Approved or PreApprovalStatus.Partial && UsedBySaleId is null;

    public int ApprovedUnitsFor(int itemId) =>
        IsUsable ? _lines.FirstOrDefault(l => l.ItemId == itemId)?.ApprovedQuantity ?? 0 : 0;

    public void MarkUsed(long saleId)
    {
        if (!IsUsable) throw new DomainException("This pre-approval cannot be used.");
        UsedBySaleId = saleId;
    }
}

#endregion

#region Split (INS-05, US-INS-1, AC-INS-1)

/// <summary>One receipt line as the split sees it: the item, how many smallest units, and what it costs.</summary>
public sealed record InsuredLine(int SaleLineNumber, Item Item, int BaseUnits, decimal LineTotal);

public sealed record InsuredLineShare(int SaleLineNumber, int ItemId, decimal LineTotal, decimal CoveragePercent,
    decimal InsurerShare, decimal PatientShare, string? Note);

public sealed record InsuranceSplit(IReadOnlyList<InsuredLineShare> Lines, decimal InsurerTotal, decimal PatientTotal,
    IReadOnlyList<string> Notes);

/// <summary>
/// DOMAIN SERVICE. Works out who pays what on an insured receipt, in this order:
/// 1. coverage per line from the formulary and the category (BR-INS-1, INS-04);
/// 2. the per-visit limit and what is left of the annual limit;
/// 3. the fixed co-pay moves from the insurer to the patient.
/// Every amount is rounded to the piastre, and insurer + patient always equals the receipt.
/// </summary>
public static class InsuranceSplitter
{
    public static InsuranceSplit Split(InsurancePlan plan, IReadOnlyList<InsuredLine> lines, PreApproval? preApproval,
        decimal insurerPaidThisYear)
    {
        var notes = new List<string>();
        var shares = new List<(InsuredLine Line, decimal Percent, decimal Insurer, string? Note)>();
        var approvalLeft = preApproval?.Lines.ToDictionary(l => l.ItemId, l => preApproval.ApprovedUnitsFor(l.ItemId))
            ?? new Dictionary<int, int>();

        #region 1. Coverage per line

        foreach (var line in lines)
        {
            var rule = plan.ItemRule(line.Item.Id);
            var percent = plan.CoverageFor(line.Item);
            string? note = null;
            decimal coveredFraction = 1;

            if (rule?.Rule == PlanItemRule.Excluded || (plan.FormularyMode == FormularyMode.Closed && rule is null))
            {
                coveredFraction = 0;
                note = "Not covered by the plan: paid by the patient (BR-INS-1).";
            }
            else if (rule?.Rule == PlanItemRule.RequiresApproval)
            {
                var left = approvalLeft.GetValueOrDefault(line.Item.Id);
                var used = Math.Min(left, line.BaseUnits);
                approvalLeft[line.Item.Id] = left - used;
                coveredFraction = (decimal)used / line.BaseUnits;
                if (used < line.BaseUnits)
                    note = used == 0 ? "Needs pre-approval: paid by the patient." : $"Pre-approved for {used} of {line.BaseUnits} unit(s).";
            }

            shares.Add((line, percent, Money.Round(line.LineTotal * percent / 100m * coveredFraction), note));
        }

        #endregion

        #region 2. Per-visit and annual limits

        var insurerTotal = shares.Sum(s => s.Insurer);
        var cap = insurerTotal;
        if (plan.PerVisitLimit is { } visit && cap > visit)
        {
            cap = visit;
            notes.Add($"Insurer share capped at the per-visit limit of {visit:0.00} EGP.");
        }
        if (plan.AnnualLimit is { } annual && cap > Math.Max(0, annual - insurerPaidThisYear))
        {
            cap = Math.Max(0, annual - insurerPaidThisYear);
            notes.Add($"Insurer share capped at what is left of the annual limit ({cap:0.00} EGP).");
        }

        #endregion

        #region 3. Fixed co-pay

        if (plan.FixedCoPayPerVisit > 0 && cap > 0)
        {
            var coPay = Math.Min(plan.FixedCoPayPerVisit, cap);
            cap -= coPay;
            notes.Add($"Fixed co-pay of {coPay:0.00} EGP paid by the patient.");
        }

        #endregion

        // Scale every line to the capped total; the last covered line absorbs the rounding.
        var scaled = Scale(shares.Select(s => s.Insurer).ToList(), insurerTotal, cap);
        var result = shares.Select((s, i) => new InsuredLineShare(s.Line.SaleLineNumber, s.Line.Item.Id, s.Line.LineTotal,
            s.Percent, scaled[i], s.Line.LineTotal - scaled[i], s.Note)).ToList();

        notes.InsertRange(0, result.Where(r => r.Note is not null).Select(r => $"Line {r.SaleLineNumber}: {r.Note}"));
        return new InsuranceSplit(result, result.Sum(r => r.InsurerShare), result.Sum(r => r.PatientShare), notes);
    }

    private static List<decimal> Scale(List<decimal> amounts, decimal total, decimal target)
    {
        if (total == 0 || target == total) return amounts;

        var scaled = amounts.Select(a => Money.Round(a * target / total)).ToList();
        var last = scaled.FindLastIndex(a => a > 0);
        if (last >= 0) scaled[last] += target - scaled.Sum();
        return scaled;
    }
}

#endregion
