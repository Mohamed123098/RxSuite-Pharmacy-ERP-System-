using RxSuite.Domain.Clinical;
using RxSuite.Domain.Hospital;

namespace RxSuite.Application.Features.Hospital;

// Read models of BRD 8.13, as the stored procedures and the use cases return them.

#region Wards and admissions (HSP-01)

public sealed record BedRequest(string Room, string Code);

public sealed record WardDto(int Id, int BranchId, string Code, string Name, bool IsActive, IReadOnlyList<BedDto> Beds);

public sealed record BedDto(int Id, string Room, string Code);

/// <summary>One bed of the ward/bed board, empty or with its patient.</summary>
public sealed class BedBoardRow
{
    public int BedId { get; set; }
    public string Room { get; set; } = string.Empty;
    public string BedCode { get; set; } = string.Empty;
    public int? AdmissionId { get; set; }
    public int? PatientId { get; set; }
    public string? PatientName { get; set; }
    public string? Mrn { get; set; }
    public DateTime? AdmittedAtUtc { get; set; }
    public int PendingOrders { get; set; }
    public int ActiveOrders { get; set; }
}

/// <summary>A new patient registered at admission.</summary>
public sealed record NewPatientRequest(string FullName, string? NationalId, string? Mobile, DateOnly? BirthDate);

public sealed record AdmissionDto(int Id, int PatientId, string PatientName, string Mrn, int BranchId, int WardId, int BedId,
    AdmissionStatus Status, DateTime AdmittedAtUtc, DateTime? DischargedAtUtc, PayerType Payer, int? InsuranceCardId, string? PayerReference,
    string? ExternalId, IReadOnlyList<PatientAllergy> Allergies, IReadOnlyList<MedicationOrderDto> Orders);

#endregion

#region Orders (HSP-02, HSP-03)

public sealed record MedicationOrderDto(int Id, int AdmissionId, int ItemId, string ItemName, decimal DoseUnits, MedicationRoute Route,
    int? FrequencyHours, bool IsStat, bool IsPrn, bool IsDischargeMedication, DateTime StartAtUtc, DateTime? StopAtUtc, string PrescriberName,
    string? Instructions, MedicationOrderStatus Status, DateTime EnteredAtUtc, DateTime? VerifiedAtUtc, string? RejectionReason,
    IReadOnlyList<AlertOverride> Overrides);

/// <summary>The verification queue: STAT first, overdue STAT orders flagged (BR-HSP-1).</summary>
public sealed record VerificationItemDto(MedicationOrderDto Order, string PatientName, string Mrn, string WardName, string BedCode,
    IReadOnlyList<ClinicalAlert> Alerts, bool IsOverdue, int DosesAlreadyIssued);

#endregion

#region Carts, MAR, bill (HSP-04, HSP-06, HSP-08)

/// <summary>AC-HSP-1: one dose in the cart, with what its label prints.</summary>
public sealed record CartLabelDto(int OrderId, int AdmissionId, string PatientName, string Mrn, string Room, string BedCode, string ItemName,
    decimal DoseUnits, MedicationRoute Route, DateTime ScheduledAtUtc, string? Instructions);

public sealed record CartPatientDto(int AdmissionId, string PatientName, string Mrn, string BedCode, IReadOnlyList<CartLabelDto> Doses);

public sealed record CartDto(int WardId, DateTime FromUtc, DateTime ToUtc, int DoseCount, IReadOnlyList<CartPatientDto> Patients,
    IReadOnlyList<CartItemTotal> Items);

/// <summary>What to pick from the shelves for the cart.</summary>
public sealed record CartItemTotal(int ItemId, string ItemName, int Units);

public sealed record CartIssuedDto(int DosesIssued, decimal ChargedTotal, IReadOnlyList<long> DoseIds);

/// <summary>HSP-06: one dose on the nurse's chart.</summary>
public sealed class MarRow
{
    public long DoseId { get; set; }
    public int OrderId { get; set; }
    public int AdmissionId { get; set; }
    public string PatientName { get; set; } = string.Empty;
    public string BedCode { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public decimal DoseUnits { get; set; }
    public MedicationRoute Route { get; set; }
    public DateTime ScheduledAtUtc { get; set; }
    public DoseStatus Status { get; set; }
    public DateTime? AdministeredAtUtc { get; set; }
    public string? NurseName { get; set; }
    public string? Reason { get; set; }
}

/// <summary>BR-HSP-2: one medicine on the patient's bill.</summary>
public sealed class BillLine
{
    public int ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public int DosesIssued { get; set; }
    public int DosesReturned { get; set; }

    /// <summary>Issued but not given or returned yet (still on the ward: issued, held or refused).</summary>
    public int DosesOnWard { get; set; }
    public int UnitsCharged { get; set; }
    public decimal Amount { get; set; }
}

public sealed record AdmissionBillDto(int AdmissionId, string PatientName, string Mrn, PayerType Payer, int? InsuranceCardId,
    string? PayerReference, AdmissionStatus Status, IReadOnlyList<BillLine> Lines, decimal Total, int DosesStillOnWard);

/// <summary>HSP-09: what the patient takes home, ready to print with the counselling.</summary>
public sealed record DischargeMedicationDto(string ItemName, string DoseEn, string DoseAr, string? Instructions);

public sealed record DischargeSummaryDto(int AdmissionId, string PatientName, string Mrn, DateTime AdmittedAtUtc, DateTime? DischargedAtUtc,
    IReadOnlyList<string> Allergies, IReadOnlyList<DischargeMedicationDto> Medications);

#endregion
