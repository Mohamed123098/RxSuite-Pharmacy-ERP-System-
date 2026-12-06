using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Customers;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Hospital;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Platform;

namespace RxSuite.Application.Features.Hospital;

// USE CASES (BRD 8.13 HSP-01): wards and beds of a hospital branch, the ward/bed board, and
// admissions. The HIS's integration engine (an HL7 ADT or FHIR interface such as Mirth) turns
// A01 admit / A02 transfer / A03 discharge into these same calls with a service account.

#region Helpers

internal static class HospitalAccess
{
    /// <summary>Wards exist only in branches of type Hospital the user may work in.</summary>
    public static async Task<Error?> EnsureHospitalBranchAsync(IPlatformRepository platform, ICurrentUser user, int branchId, CancellationToken ct)
    {
        if (!user.CanAccessBranch(branchId)) return Errors.BranchNotAllowed;
        var branch = (await platform.GetBranchesAsync(user.TenantId, ct)).FirstOrDefault(b => b.Id == branchId);
        if (branch is null) return Errors.NotFound("Branch", branchId);
        return branch.Type == BranchType.Hospital
            ? null
            : Error.Conflict("Hospital.NotHospital", $"{branch.NameEn} is not a hospital pharmacy branch.");
    }

    public static async Task<Result<Admission>> LoadAdmissionAsync(IHospitalRepository hospital, ICurrentUser user, int admissionId, CancellationToken ct)
    {
        var admission = await hospital.GetAdmissionAsync(admissionId, ct);
        if (admission is null) return Errors.NotFound("Admission", admissionId);
        if (!user.CanAccessBranch(admission.BranchId)) return Errors.BranchNotAllowed;
        return admission;
    }

    public static async Task<Result<Ward>> LoadWardAsync(IHospitalRepository hospital, ICurrentUser user, int wardId, CancellationToken ct)
    {
        var ward = await hospital.GetWardAsync(wardId, ct);
        if (ward is null) return Errors.NotFound("Ward", wardId);
        if (!user.CanAccessBranch(ward.BranchId)) return Errors.BranchNotAllowed;
        return ward;
    }

    public static MedicationOrderDto ToDto(this MedicationOrder o) => new(o.Id, o.AdmissionId, o.ItemId, o.ItemName, o.DoseUnits, o.Route,
        o.FrequencyHours, o.IsStat, o.IsPrn, o.IsDischargeMedication, o.StartAtUtc, o.StopAtUtc, o.PrescriberName, o.Instructions, o.Status,
        o.EnteredAtUtc, o.VerifiedAtUtc, o.RejectionReason, o.Overrides);
}

#endregion

#region Wards and beds

[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record CreateWardCommand(int BranchId, string Code, string Name, IReadOnlyList<BedRequest>? Beds) : ICommand<int>;

internal sealed class CreateWardHandler(IHospitalRepository hospital, IPlatformRepository platform, ICurrentUser currentUser, IAuditTrail audit)
    : IRequestHandler<CreateWardCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreateWardCommand c, CancellationToken ct)
    {
        if (await HospitalAccess.EnsureHospitalBranchAsync(platform, currentUser, c.BranchId, ct) is { } error) return error;
        if ((await hospital.GetWardsAsync(c.BranchId, ct)).Any(w => w.Code == c.Code?.Trim().ToUpperInvariant()))
            return Error.Conflict("Ward.Exists", $"Ward {c.Code} already exists in this hospital.");

        var ward = Ward.Create(currentUser.TenantId, c.BranchId, c.Code, c.Name);
        var beds = ward.AddBeds((c.Beds ?? []).Select(b => (b.Room, b.Code)));
        await hospital.AddWardAsync(ward, ct);
        if (beds.Count > 0) await hospital.AddBedsAsync(ward, beds, ct);
        await audit.RecordAsync("Hospital", "WardCreated", ward.Id, newValue: $"{ward.Code}, {beds.Count} bed(s)", branchId: c.BranchId, ct: ct);
        return ward.Id;
    }
}

[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record AddBedsCommand(int WardId, IReadOnlyList<BedRequest> Beds) : ICommand<int>;

internal sealed class AddBedsHandler(IHospitalRepository hospital, ICurrentUser currentUser) : IRequestHandler<AddBedsCommand, int>
{
    public async Task<Result<int>> HandleAsync(AddBedsCommand c, CancellationToken ct)
    {
        var ward = await HospitalAccess.LoadWardAsync(hospital, currentUser, c.WardId, ct);
        if (ward.IsFailure) return ward.Error;

        var beds = ward.Value.AddBeds((c.Beds ?? []).Select(b => (b.Room, b.Code)));
        await hospital.AddBedsAsync(ward.Value, beds, ct);
        return ward.Value.Beds.Count;
    }
}

[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record GetWardsQuery(int BranchId) : IQuery<IReadOnlyList<WardDto>>;

internal sealed class GetWardsHandler(IHospitalRepository hospital, ICurrentUser currentUser) : IRequestHandler<GetWardsQuery, IReadOnlyList<WardDto>>
{
    public async Task<Result<IReadOnlyList<WardDto>>> HandleAsync(GetWardsQuery q, CancellationToken ct) =>
        !currentUser.CanAccessBranch(q.BranchId)
            ? Errors.BranchNotAllowed
            : Result<IReadOnlyList<WardDto>>.Success((await hospital.GetWardsAsync(q.BranchId, ct))
                .Select(w => new WardDto(w.Id, w.BranchId, w.Code, w.Name, w.IsActive, w.Beds.Select(b => new BedDto(b.Id, b.Room, b.Code)).ToList()))
                .ToList());
}

/// <summary>HSP-01 ward/bed board: who is in each bed, and how many orders wait for the pharmacist.</summary>
[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record GetWardBoardQuery(int WardId) : IQuery<IReadOnlyList<BedBoardRow>>;

internal sealed class GetWardBoardHandler(IHospitalRepository hospital, ICurrentUser currentUser) : IRequestHandler<GetWardBoardQuery, IReadOnlyList<BedBoardRow>>
{
    public async Task<Result<IReadOnlyList<BedBoardRow>>> HandleAsync(GetWardBoardQuery q, CancellationToken ct)
    {
        var ward = await HospitalAccess.LoadWardAsync(hospital, currentUser, q.WardId, ct);
        return ward.IsFailure ? ward.Error : Result<IReadOnlyList<BedBoardRow>>.Success(await hospital.GetWardBoardAsync(q.WardId, ct));
    }
}

#endregion

#region Admissions: admit, transfer, discharge

/// <summary>HSP-01 (HL7 A01): admits a known patient, or registers a new one, into a free bed.</summary>
[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record AdmitPatientCommand(int BranchId, int? PatientId, NewPatientRequest? NewPatient, string Mrn, int WardId, int BedId,
    PayerType Payer, int? InsuranceCardId = null, string? PayerReference = null, string? ExternalId = null, DateTime? AdmittedAtUtc = null)
    : ICommand<int>;

internal sealed class AdmitPatientHandler(IHospitalRepository hospital, IPatientRepository patients, ICustomerRepository customers,
    IInsuranceRepository insurance, IPlatformRepository platform, ICurrentUser currentUser, IClock clock, IAuditTrail audit)
    : IRequestHandler<AdmitPatientCommand, int>
{
    public async Task<Result<int>> HandleAsync(AdmitPatientCommand c, CancellationToken ct)
    {
        if (await HospitalAccess.EnsureHospitalBranchAsync(platform, currentUser, c.BranchId, ct) is { } error) return error;
        var ward = await HospitalAccess.LoadWardAsync(hospital, currentUser, c.WardId, ct);
        if (ward.IsFailure) return ward.Error;
        if (await hospital.IsBedTakenAsync(c.BedId, null, ct)) return Error.Conflict("Bed.Taken", "Another patient is in this bed.");
        if (c.ExternalId is { Length: > 0 } ext && await hospital.GetAdmissionIdByExternalIdAsync(c.BranchId, ext.Trim(), ct) is not null)
            return Error.Conflict("Admission.Exists", "This HIS visit is already admitted.");

        var patientId = c.PatientId;
        if (patientId is null)
        {
            if (c.NewPatient is null) return Error.Validation("Admission.Patient", "Choose the patient or register a new one.");
            var p = Patient.Create(currentUser.TenantId, c.NewPatient.FullName, c.NewPatient.NationalId, c.NewPatient.Mobile, c.NewPatient.BirthDate,
                [], clock.Today);
            if (await CustomerChecks.DuplicateAsync(p, null, patients, customers, ct) is { } duplicate) return duplicate;
            patientId = await patients.AddAsync(p, ct);
        }
        else if (await patients.GetByIdAsync(patientId.Value, ct) is null) return Errors.NotFound("Patient", patientId.Value);
        else if (await hospital.GetOpenAdmissionIdAsync(patientId.Value, ct) is { } open)
            return Error.Conflict("Admission.PatientAdmitted", $"The patient is already admitted (admission {open}).");

        if (c.InsuranceCardId is { } cardId && (await insurance.GetCardAsync(cardId, ct))?.PatientId != patientId)
            return Error.Validation("Admission.Card", "The insurance card is not the patient's.");

        var admission = Admission.Admit(currentUser.TenantId, c.BranchId, patientId.Value, c.Mrn, ward.Value, c.BedId, c.Payer, c.InsuranceCardId,
            c.PayerReference, c.ExternalId, c.AdmittedAtUtc ?? clock.UtcNow, clock.UtcNow);
        var id = await hospital.AddAdmissionAsync(admission, ct);
        await audit.RecordAsync("Hospital", "PatientAdmitted", id, newValue: $"MRN {admission.Mrn}, ward {ward.Value.Code}", branchId: c.BranchId, ct: ct);
        return id;
    }
}

/// <summary>HL7 A02: another ward or bed.</summary>
[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record TransferPatientCommand(int AdmissionId, int WardId, int BedId) : ICommand<Unit>;

internal sealed class TransferPatientHandler(IHospitalRepository hospital, ICurrentUser currentUser, IAuditTrail audit)
    : IRequestHandler<TransferPatientCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(TransferPatientCommand c, CancellationToken ct)
    {
        var admission = await HospitalAccess.LoadAdmissionAsync(hospital, currentUser, c.AdmissionId, ct);
        if (admission.IsFailure) return admission.Error;
        var ward = await HospitalAccess.LoadWardAsync(hospital, currentUser, c.WardId, ct);
        if (ward.IsFailure) return ward.Error;
        if (await hospital.IsBedTakenAsync(c.BedId, admission.Value.Id, ct)) return Error.Conflict("Bed.Taken", "Another patient is in this bed.");

        admission.Value.Transfer(ward.Value, c.BedId);
        await hospital.UpdateAdmissionAsync(admission.Value, ct);
        await audit.RecordAsync("Hospital", "PatientTransferred", admission.Value.Id, newValue: ward.Value.Code, branchId: admission.Value.BranchId, ct: ct);
        return Unit.Value;
    }
}

/// <summary>HL7 A03: the stay ends; ward orders stop, discharge medicines stay for the print (HSP-09).</summary>
[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record DischargePatientCommand(int AdmissionId) : ICommand<Unit>;

internal sealed class DischargePatientHandler(IHospitalRepository hospital, ICurrentUser currentUser, IClock clock, IAuditTrail audit)
    : IRequestHandler<DischargePatientCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(DischargePatientCommand c, CancellationToken ct)
    {
        var admission = await HospitalAccess.LoadAdmissionAsync(hospital, currentUser, c.AdmissionId, ct);
        if (admission.IsFailure) return admission.Error;

        admission.Value.Discharge(clock.UtcNow);
        await hospital.UpdateAdmissionAsync(admission.Value, ct);
        foreach (var order in (await hospital.GetOrdersAsync(admission.Value.Id, ct)).Where(o => !o.IsDischargeMedication))
        {
            var before = order.Status;
            order.Stop(clock.UtcNow);
            if (order.Status != before) await hospital.UpdateOrderAsync(order, ct);
        }
        await audit.RecordAsync("Hospital", "PatientDischarged", admission.Value.Id, branchId: admission.Value.BranchId, ct: ct);
        return Unit.Value;
    }
}

[RequiresPermission(Permissions.HospitalOrders)]
public sealed record GetAdmissionQuery(int AdmissionId) : IQuery<AdmissionDto>;

internal sealed class GetAdmissionHandler(IHospitalRepository hospital, IPatientRepository patients, ICurrentUser currentUser)
    : IRequestHandler<GetAdmissionQuery, AdmissionDto>
{
    public async Task<Result<AdmissionDto>> HandleAsync(GetAdmissionQuery q, CancellationToken ct)
    {
        var a = await HospitalAccess.LoadAdmissionAsync(hospital, currentUser, q.AdmissionId, ct);
        if (a.IsFailure) return a.Error;
        var patient = await patients.GetByIdAsync(a.Value.PatientId, ct);
        var orders = await hospital.GetOrdersAsync(a.Value.Id, ct);

        return new AdmissionDto(a.Value.Id, a.Value.PatientId, patient?.FullName ?? string.Empty, a.Value.Mrn, a.Value.BranchId, a.Value.WardId,
            a.Value.BedId, a.Value.Status, a.Value.AdmittedAtUtc, a.Value.DischargedAtUtc, a.Value.Payer, a.Value.InsuranceCardId,
            a.Value.PayerReference, a.Value.ExternalId, patient?.Allergies ?? [], orders.Select(o => o.ToDto()).ToList());
    }
}

/// <summary>For the HIS interface: the admission of a visit number.</summary>
[RequiresPermission(Permissions.HospitalAdmissions)]
public sealed record FindAdmissionQuery(int BranchId, string ExternalId) : IQuery<int>;

internal sealed class FindAdmissionHandler(IHospitalRepository hospital, ICurrentUser currentUser) : IRequestHandler<FindAdmissionQuery, int>
{
    public async Task<Result<int>> HandleAsync(FindAdmissionQuery q, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(q.BranchId)) return Errors.BranchNotAllowed;
        return await hospital.GetAdmissionIdByExternalIdAsync(q.BranchId, q.ExternalId?.Trim() ?? string.Empty, ct) is { } id
            ? id
            : Errors.NotFound("Admission", q.ExternalId ?? string.Empty);
    }
}

#endregion
