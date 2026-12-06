using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;

namespace RxSuite.Domain.Hospital;

// BRD 8.13 "Hospital inpatient pharmacy":
//   HSP-01  wards, rooms and beds; admissions (manual, or from the HIS through its integration engine)
//   HSP-02  medication orders with dose, route, frequency, start/stop, prescriber, STAT/PRN
//   HSP-03  pharmacist verification (BR-HSP-1), STAT verified afterwards within a set time
//   HSP-04  unit-dose 24-hour carts per ward (AC-HSP-1)
//   HSP-06  the medication administration record (MAR): given / held / refused
//   HSP-07  returns of unused doses; BR-HSP-2 the bill is doses issued minus doses returned

#region Enums

public enum MedicationRoute : byte
{
    Oral = 1, Intravenous = 2, Intramuscular = 3, Subcutaneous = 4, Topical = 5, Inhaled = 6, Rectal = 7, Other = 8
}

public enum AdmissionStatus : byte { Admitted = 1, Discharged = 2 }
public enum PayerType : byte { SelfPay = 1, Insurance = 2, HisAccount = 3 }
public enum MedicationOrderStatus : byte { PendingVerification = 1, Verified = 2, Rejected = 3, Stopped = 4 }

/// <summary>HSP-06: what happened to an issued dose on the ward.</summary>
public enum DoseStatus : byte { Issued = 1, Given = 2, Held = 3, Refused = 4, Returned = 5 }

#endregion

#region Ward and beds (HSP-01)

public sealed class Bed
{
    public int Id { get; private set; }
    public string Room { get; private set; } = string.Empty;
    public string Code { get; private set; } = string.Empty;

    private Bed() { }

    internal static Bed Create(string room, string code) => new() { Room = room.Trim(), Code = code.Trim() };

    /// <summary>Called by the repository once the new bed has its Id.</summary>
    public void AssignId(int id) => Id = id;

    /// <summary>Rebuilds a saved bed (used by the repository).</summary>
    public static Bed Load(int id, string room, string code) => new() { Id = id, Room = room, Code = code };
}

/// <summary>AGGREGATE ROOT. A ward of a hospital branch, with its rooms and beds.</summary>
public sealed class Ward : TenantEntity<int>
{
    private readonly List<Bed> _beds = [];

    public int BranchId { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public bool IsActive { get; private set; }
    public IReadOnlyList<Bed> Beds => _beds;

    private Ward() { }

    public static Ward Create(int tenantId, int branchId, string code, string name)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name)) throw new DomainException("A ward needs a code and a name.");
        return new Ward { TenantId = tenantId, BranchId = branchId, Code = code.Trim().ToUpperInvariant(), Name = name.Trim(), IsActive = true };
    }

    /// <summary>Adds beds; a bed code is unique in its ward. Returns the new beds.</summary>
    public IReadOnlyList<Bed> AddBeds(IEnumerable<(string Room, string Code)> beds)
    {
        var added = new List<Bed>();
        foreach (var (room, code) in beds)
        {
            if (string.IsNullOrWhiteSpace(room) || string.IsNullOrWhiteSpace(code)) throw new DomainException("A bed needs a room and a code.");
            if (_beds.Concat(added).Any(b => string.Equals(b.Code, code.Trim(), StringComparison.OrdinalIgnoreCase)))
                throw new DomainException($"Bed {code.Trim()} already exists in ward {Code}.");
            added.Add(Bed.Create(room, code));
        }
        _beds.AddRange(added);
        return added;
    }

    public void LoadBeds(IEnumerable<Bed> beds) => _beds.AddRange(beds);
}

#endregion

#region Admission (HSP-01)

/// <summary>AGGREGATE ROOT. Key data "Admission": patient, MRN, ward, bed, dates, payer.</summary>
public sealed class Admission : TenantEntity<int>
{
    public int PatientId { get; private set; }
    public int BranchId { get; private set; }

    /// <summary>The hospital's medical record number.</summary>
    public string Mrn { get; private set; } = string.Empty;
    public int WardId { get; private set; }
    public int BedId { get; private set; }
    public DateTime AdmittedAtUtc { get; private set; }
    public DateTime? DischargedAtUtc { get; private set; }
    public AdmissionStatus Status { get; private set; }
    public PayerType Payer { get; private set; }
    public int? InsuranceCardId { get; private set; }
    public string? PayerReference { get; private set; }

    /// <summary>The HIS's visit number, so its integration engine can find the admission again (HL7 ADT).</summary>
    public string? ExternalId { get; private set; }

    private Admission() { }

    public static Admission Admit(int tenantId, int branchId, int patientId, string mrn, Ward ward, int bedId, PayerType payer,
        int? insuranceCardId, string? payerReference, string? externalId, DateTime admittedAtUtc, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(mrn)) throw new DomainException("The medical record number (MRN) is required.");
        if (!Enum.IsDefined(payer)) throw new DomainException("The payer is not valid.");
        if (payer == PayerType.Insurance && insuranceCardId is null) throw new DomainException("An insured admission needs the insurance card.");
        if (admittedAtUtc > nowUtc.AddMinutes(5)) throw new DomainException("The admission time cannot be in the future.");
        EnsureBed(ward, branchId, bedId);

        return new Admission
        {
            TenantId = tenantId, BranchId = branchId, PatientId = patientId, Mrn = mrn.Trim(), WardId = ward.Id, BedId = bedId,
            AdmittedAtUtc = admittedAtUtc, Status = AdmissionStatus.Admitted, Payer = payer,
            InsuranceCardId = payer == PayerType.Insurance ? insuranceCardId : null,
            PayerReference = string.IsNullOrWhiteSpace(payerReference) ? null : payerReference.Trim(),
            ExternalId = string.IsNullOrWhiteSpace(externalId) ? null : externalId.Trim()
        };
    }

    /// <summary>HL7 A02: another ward or bed of the same hospital.</summary>
    public void Transfer(Ward ward, int bedId)
    {
        EnsureAdmitted();
        EnsureBed(ward, BranchId, bedId);
        WardId = ward.Id;
        BedId = bedId;
    }

    /// <summary>HL7 A03.</summary>
    public void Discharge(DateTime nowUtc)
    {
        EnsureAdmitted();
        Status = AdmissionStatus.Discharged;
        DischargedAtUtc = nowUtc;
    }

    public void EnsureAdmitted()
    {
        if (Status != AdmissionStatus.Admitted) throw new DomainException("The patient has been discharged.");
    }

    private static void EnsureBed(Ward ward, int branchId, int bedId)
    {
        if (ward.BranchId != branchId || !ward.IsActive) throw new DomainException("The ward is not an active ward of this hospital.");
        if (ward.Beds.All(b => b.Id != bedId)) throw new DomainException($"The bed is not in ward {ward.Code}.");
    }
}

#endregion

#region Medication order (HSP-02, HSP-03, BR-HSP-1)

/// <summary>AGGREGATE ROOT. Key data "Medication order": what the doctor ordered and whether the pharmacist verified it.</summary>
public sealed class MedicationOrder : TenantEntity<int>
{
    private readonly List<AlertOverride> _overrides = [];

    public int AdmissionId { get; private set; }
    public int BranchId { get; private set; }
    public int PatientId { get; private set; }
    public int ItemId { get; private set; }
    public string ItemName { get; private set; } = string.Empty;

    /// <summary>Smallest units per dose (1 tablet, 5 ml...).</summary>
    public decimal DoseUnits { get; private set; }
    public MedicationRoute Route { get; private set; }

    /// <summary>Hours between doses (8 = every 8 hours). For PRN, the shortest allowed interval; null for STAT.</summary>
    public int? FrequencyHours { get; private set; }
    public bool IsStat { get; private set; }
    public bool IsPrn { get; private set; }

    /// <summary>HSP-09: to take at home after discharge; not prepared in the ward carts.</summary>
    public bool IsDischargeMedication { get; private set; }
    public DateTime StartAtUtc { get; private set; }
    public DateTime? StopAtUtc { get; private set; }
    public int? PrescriberId { get; private set; }
    public string PrescriberName { get; private set; } = string.Empty;
    public string? Instructions { get; private set; }
    public MedicationOrderStatus Status { get; private set; }
    public int EnteredBy { get; private set; }
    public DateTime EnteredAtUtc { get; private set; }
    public int? VerifiedBy { get; private set; }
    public DateTime? VerifiedAtUtc { get; private set; }
    public string? RejectionReason { get; private set; }
    public IReadOnlyList<AlertOverride> Overrides => _overrides;

    /// <summary>A regular dose schedule (not STAT, not PRN, not for discharge): what the carts prepare.</summary>
    public bool IsScheduled => !IsStat && !IsPrn && !IsDischargeMedication;

    /// <summary>Doses are whole units: half a tablet still takes one tablet from stock.</summary>
    public int BaseUnitsPerDose => (int)Math.Ceiling(DoseUnits);

    public int? DosesPerDay => FrequencyHours is { } hours && !IsStat ? Math.Max(1, 24 / hours) : null;

    private MedicationOrder() { }

    public static MedicationOrder Create(int tenantId, Admission admission, int itemId, string itemName, decimal doseUnits, MedicationRoute route,
        int? frequencyHours, bool isStat, bool isPrn, bool isDischarge, DateTime startAtUtc, DateTime? stopAtUtc, int? prescriberId,
        string prescriberName, string? instructions, int enteredBy, DateTime nowUtc)
    {
        admission.EnsureAdmitted();
        if (doseUnits <= 0 || doseUnits > 1000) throw new DomainException("The dose must be above zero.");
        if (!Enum.IsDefined(route)) throw new DomainException("The route is not valid.");
        if (string.IsNullOrWhiteSpace(prescriberName)) throw new DomainException("The prescriber is required.");
        if (isStat && (isPrn || isDischarge)) throw new DomainException("A STAT order is a single dose now; it cannot also be PRN or a discharge medicine.");
        if (isStat && frequencyHours is not null) throw new DomainException("A STAT order has no frequency.");
        if (!isStat && frequencyHours is null or < 1 or > 72) throw new DomainException("The frequency is every 1 to 72 hours.");
        if (stopAtUtc <= startAtUtc) throw new DomainException("The stop time must be after the start.");

        return new MedicationOrder
        {
            TenantId = tenantId, AdmissionId = admission.Id, BranchId = admission.BranchId, PatientId = admission.PatientId, ItemId = itemId,
            ItemName = itemName, DoseUnits = doseUnits, Route = route, FrequencyHours = frequencyHours, IsStat = isStat, IsPrn = isPrn,
            IsDischargeMedication = isDischarge, StartAtUtc = isStat ? nowUtc : startAtUtc, StopAtUtc = stopAtUtc, PrescriberId = prescriberId,
            PrescriberName = prescriberName.Trim(), Instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim(),
            Status = MedicationOrderStatus.PendingVerification, EnteredBy = enteredBy, EnteredAtUtc = nowUtc
        };
    }

    /// <summary>
    /// HSP-03: the pharmacist verifies after the clinical checks. Major and contraindicated alerts
    /// (including a duplicate order) need an override with a reason, as at the counter (BR-RX-2).
    /// </summary>
    public void Verify(int pharmacistId, IReadOnlyList<ClinicalAlert> alerts, IReadOnlyList<AlertOverride> overrides, DateTime nowUtc)
    {
        if (Status != MedicationOrderStatus.PendingVerification) throw new DomainException($"An order that is {Status} cannot be verified.");
        var missing = ClinicalChecker.MissingOverrides(alerts, overrides);
        if (missing.Count > 0) throw new DomainException($"Give a reason to override: {string.Join(", ", missing)}.");

        _overrides.Clear();
        _overrides.AddRange(overrides.Where(o => alerts.Any(a => a.Code == o.AlertCode)));
        Status = MedicationOrderStatus.Verified;
        VerifiedBy = pharmacistId;
        VerifiedAtUtc = nowUtc;
    }

    public void Reject(int pharmacistId, string reason, DateTime nowUtc)
    {
        if (Status != MedicationOrderStatus.PendingVerification) throw new DomainException($"An order that is {Status} cannot be rejected.");
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Say why the order is rejected.");
        Status = MedicationOrderStatus.Rejected;
        RejectionReason = reason.Trim();
        VerifiedBy = pharmacistId;
        VerifiedAtUtc = nowUtc;
    }

    public void Stop(DateTime nowUtc)
    {
        if (Status is MedicationOrderStatus.Rejected or MedicationOrderStatus.Stopped) return;
        Status = MedicationOrderStatus.Stopped;
        if (StopAtUtc is null || StopAtUtc > nowUtc) StopAtUtc = nowUtc;
    }

    /// <summary>BR-HSP-1: nothing goes to the ward before verification, except a STAT dose.</summary>
    public void EnsureCanIssue(DateTime nowUtc)
    {
        if (IsStat && Status is MedicationOrderStatus.PendingVerification or MedicationOrderStatus.Verified) return;
        if (Status != MedicationOrderStatus.Verified) throw new DomainException("The pharmacist has not verified this order (BR-HSP-1).");
        if (StopAtUtc is { } stop && nowUtc >= stop) throw new DomainException("This order has stopped.");
    }

    /// <summary>BR-HSP-1: a STAT order still waiting for verification after the allowed time.</summary>
    public bool IsVerificationOverdue(DateTime nowUtc, int minutes) =>
        IsStat && Status == MedicationOrderStatus.PendingVerification && nowUtc - EnteredAtUtc > TimeSpan.FromMinutes(minutes);

    /// <summary>The scheduled dose times in [from, to): start, start + every, ... until the stop.</summary>
    public IEnumerable<DateTime> DoseTimes(DateTime fromUtc, DateTime toUtc)
    {
        if (!IsScheduled || Status != MedicationOrderStatus.Verified || FrequencyHours is not { } hours) yield break;

        var step = TimeSpan.FromHours(hours);
        var first = StartAtUtc >= fromUtc ? StartAtUtc : StartAtUtc + step * Math.Ceiling((fromUtc - StartAtUtc) / step);
        for (var t = first; t < toUtc && (StopAtUtc is null || t < StopAtUtc); t += step) yield return t;
    }

    public void LoadOverrides(IEnumerable<AlertOverride> overrides) => _overrides.AddRange(overrides);
}

#endregion

#region Dose (HSP-04, HSP-06, HSP-07, BR-HSP-2)

/// <summary>Stock behind one issued dose.</summary>
public sealed record DoseAllocation(int BatchId, int Quantity, decimal UnitCost);

/// <summary>
/// AGGREGATE ROOT. One unit dose sent to the ward: prepared in a cart (or as a STAT/PRN dose), then
/// given, held or refused on the MAR, or returned. It is charged unless it was returned (BR-HSP-2).
/// </summary>
public sealed class Dose : TenantEntity<long>
{
    private readonly List<DoseAllocation> _allocations = [];

    public int OrderId { get; private set; }
    public int AdmissionId { get; private set; }
    public int BranchId { get; private set; }
    public int ItemId { get; private set; }
    public DateTime ScheduledAtUtc { get; private set; }
    public int Quantity { get; private set; }

    /// <summary>The price of one smallest unit when issued.</summary>
    public decimal UnitPrice { get; private set; }
    public DoseStatus Status { get; private set; }
    public int IssuedBy { get; private set; }
    public DateTime IssuedAtUtc { get; private set; }
    public int? RecordedBy { get; private set; }
    public DateTime? AdministeredAtUtc { get; private set; }
    public string? Reason { get; private set; }
    public DateTime? ReturnedAtUtc { get; private set; }
    public IReadOnlyList<DoseAllocation> Allocations => _allocations;

    public decimal Charge => Status == DoseStatus.Returned ? 0 : Money.Round(Quantity * UnitPrice);

    private Dose() { }

    public static Dose Issue(MedicationOrder order, DateTime scheduledAtUtc, IReadOnlyList<DoseAllocation> allocations, decimal unitPrice,
        int issuedBy, DateTime nowUtc)
    {
        order.EnsureCanIssue(nowUtc);
        if (allocations.Sum(a => a.Quantity) != order.BaseUnitsPerDose) throw new DomainException("The stock taken does not match the dose.");

        var dose = new Dose
        {
            TenantId = order.TenantId, OrderId = order.Id, AdmissionId = order.AdmissionId, BranchId = order.BranchId, ItemId = order.ItemId,
            ScheduledAtUtc = scheduledAtUtc, Quantity = order.BaseUnitsPerDose, UnitPrice = unitPrice, Status = DoseStatus.Issued,
            IssuedBy = issuedBy, IssuedAtUtc = nowUtc
        };
        dose._allocations.AddRange(allocations);
        return dose;
    }

    /// <summary>HSP-06: the nurse records the dose. Held and refused need a reason.</summary>
    public void Record(DoseStatus status, string? reason, int nurseId, DateTime atUtc, DateTime nowUtc)
    {
        if (status is not (DoseStatus.Given or DoseStatus.Held or DoseStatus.Refused)) throw new DomainException("A dose is given, held or refused.");
        if (Status != DoseStatus.Issued) throw new DomainException($"This dose is already {Status}.");
        if (status != DoseStatus.Given && string.IsNullOrWhiteSpace(reason)) throw new DomainException("Say why the dose was held or refused.");
        if (atUtc > nowUtc.AddMinutes(5) || atUtc < IssuedAtUtc) throw new DomainException("The time must be between the issue and now.");

        Status = status;
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        RecordedBy = nurseId;
        AdministeredAtUtc = atUtc;
    }

    /// <summary>HSP-07: an unused dose comes back to the pharmacy and is no longer charged.</summary>
    public void Return(DateTime nowUtc)
    {
        if (Status is DoseStatus.Given) throw new DomainException("A dose that was given cannot be returned.");
        if (Status is DoseStatus.Returned) throw new DomainException("This dose was already returned.");
        Status = DoseStatus.Returned;
        ReturnedAtUtc = nowUtc;
    }

    public void LoadAllocations(IEnumerable<DoseAllocation> allocations) => _allocations.AddRange(allocations);
}

/// <summary>One dose a cart must hold (HSP-04, AC-HSP-1).</summary>
public sealed record CartDose(MedicationOrder Order, DateTime ScheduledAtUtc);

/// <summary>DOMAIN SERVICE. The ward's 24-hour cart: every scheduled dose in the window not issued yet.</summary>
public static class CartPlanner
{
    public static IReadOnlyList<CartDose> Plan(IEnumerable<MedicationOrder> orders, IReadOnlySet<(int OrderId, DateTime At)> alreadyIssued,
        DateTime fromUtc, int hours) =>
        orders.SelectMany(o => o.DoseTimes(fromUtc, fromUtc.AddHours(hours)).Select(t => new CartDose(o, t)))
            .Where(d => !alreadyIssued.Contains((d.Order.Id, d.ScheduledAtUtc)))
            .OrderBy(d => d.ScheduledAtUtc).ThenBy(d => d.Order.AdmissionId)
            .ToList();
}

#endregion
