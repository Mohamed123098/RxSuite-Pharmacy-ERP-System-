using System.Globalization;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Hospital;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Hospital;
using RxSuite.Infrastructure.Persistence.Connection;

namespace RxSuite.Infrastructure.Persistence.Repositories;

// REPOSITORY for BRD 8.13 (13_Hospital.sql). Times inside JSON go as 'yyyy-MM-ddTHH:mm:ss' text so the
// procedures convert them with one fixed style, whatever the server's language settings.

internal sealed class HospitalRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IHospitalRepository
{
    #region Wards and beds

    public async Task<int> AddWardAsync(Ward ward, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_Ward_Insert", Scoped(new { ward.BranchId, ward.Code, ward.Name, ward.IsActive }), ct);
        ward.AssignId(id);
        return id;
    }

    public async Task<Ward?> GetWardAsync(int wardId, CancellationToken ct) =>
        (await ReadWardsAsync(null, wardId, ct)).SingleOrDefault();

    public async Task AddBedsAsync(Ward ward, IReadOnlyList<Bed> beds, CancellationToken ct)
    {
        if (beds.Count == 0) return;
        var ids = (await QueryAsync<BedIdRow>("dbo.usp_WardBed_InsertMany",
            Scoped(new { WardId = ward.Id, BedsJson = Json(beds.Select(b => new { b.Room, b.Code })) }), ct)).ToDictionary(r => r.Code, r => r.Id);
        foreach (var bed in beds) bed.AssignId(ids[bed.Code]);
    }

    public Task<IReadOnlyList<Ward>> GetWardsAsync(int branchId, CancellationToken ct) => ReadWardsAsync(branchId, null, ct);

    public Task<IReadOnlyList<BedBoardRow>> GetWardBoardAsync(int wardId, CancellationToken ct) =>
        QueryAsync<BedBoardRow>("dbo.usp_Ward_GetBoard", Scoped(new { WardId = wardId }), ct);

    /// <summary>Result sets: 1 wards, 2 beds.</summary>
    private Task<IReadOnlyList<Ward>> ReadWardsAsync(int? branchId, int? wardId, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_Ward_GetAll", Scoped(new { BranchId = branchId, WardId = wardId }), async grid =>
        {
            var wards = (await grid.ReadAsync<Ward>()).ToList();
            var beds = (await grid.ReadAsync<BedRow>()).ToLookup(b => b.WardId);
            foreach (var w in wards) w.LoadBeds(beds[w.Id].Select(b => b.ToBed()));
            return (IReadOnlyList<Ward>)wards;
        }, ct);

    #endregion

    #region Admissions

    public async Task<int> AddAdmissionAsync(Admission a, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_Admission_Insert", Scoped(new
        {
            a.PatientId, a.BranchId, a.Mrn, a.WardId, a.BedId, a.AdmittedAtUtc, Status = (byte)a.Status, Payer = (byte)a.Payer, a.InsuranceCardId,
            a.PayerReference, a.ExternalId
        }), ct);
        a.AssignId(id);
        return id;
    }

    public Task<Admission?> GetAdmissionAsync(int admissionId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<Admission>("dbo.usp_Admission_GetById", Scoped(new { AdmissionId = admissionId }), ct);

    public Task UpdateAdmissionAsync(Admission a, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Admission_Update", Scoped(new
        {
            AdmissionId = a.Id, a.WardId, a.BedId, Status = (byte)a.Status, a.DischargedAtUtc
        }), ct);

    public Task<int?> GetAdmissionIdByExternalIdAsync(int branchId, string externalId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<int?>("dbo.usp_Admission_GetIdByExternal", Scoped(new { BranchId = branchId, ExternalId = externalId }), ct);

    public Task<int?> GetOpenAdmissionIdAsync(int patientId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<int?>("dbo.usp_Admission_GetOpenByPatient", Scoped(new { PatientId = patientId }), ct);

    public Task<bool> IsBedTakenAsync(int bedId, int? exceptAdmissionId, CancellationToken ct) =>
        ExecuteScalarAsync<bool>("dbo.usp_Admission_IsBedTaken", Scoped(new { BedId = bedId, ExceptAdmissionId = exceptAdmissionId }), ct);

    #endregion

    #region Medication orders

    public async Task<int> AddOrderAsync(MedicationOrder o, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_MedicationOrder_Insert", Scoped(new
        {
            o.AdmissionId, o.BranchId, o.PatientId, o.ItemId, o.ItemName, o.DoseUnits, Route = (byte)o.Route, o.FrequencyHours, o.IsStat, o.IsPrn,
            o.IsDischargeMedication, o.StartAtUtc, o.StopAtUtc, o.PrescriberId, o.PrescriberName, o.Instructions, Status = (byte)o.Status,
            o.EnteredBy, o.EnteredAtUtc
        }), ct);
        o.AssignId(id);
        return id;
    }

    public async Task<MedicationOrder?> GetOrderAsync(int orderId, CancellationToken ct) =>
        (await ReadOrdersAsync(orderId, null, null, null, ct)).SingleOrDefault();

    public Task UpdateOrderAsync(MedicationOrder o, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_MedicationOrder_Update", Scoped(new
        {
            OrderId = o.Id, Status = (byte)o.Status, o.StopAtUtc, o.VerifiedBy, o.VerifiedAtUtc, o.RejectionReason,
            OverridesJson = Json(o.Overrides.Select(x => new { x.AlertCode, x.Reason }))
        }), ct);

    public Task<IReadOnlyList<MedicationOrder>> GetOrdersAsync(int admissionId, CancellationToken ct) =>
        ReadOrdersAsync(null, admissionId, null, null, ct);

    public Task<IReadOnlyList<MedicationOrder>> GetPendingOrdersAsync(int branchId, CancellationToken ct) =>
        ReadOrdersAsync(null, null, branchId, null, ct);

    public Task<IReadOnlyList<MedicationOrder>> GetWardOrdersAsync(int wardId, CancellationToken ct) =>
        ReadOrdersAsync(null, null, null, wardId, ct);

    /// <summary>Result sets: 1 orders, 2 overrides.</summary>
    private Task<IReadOnlyList<MedicationOrder>> ReadOrdersAsync(int? orderId, int? admissionId, int? pendingBranchId, int? wardId,
        CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_MedicationOrder_GetMany",
            Scoped(new { OrderId = orderId, AdmissionId = admissionId, PendingBranchId = pendingBranchId, WardId = wardId }), async grid =>
            {
                var orders = (await grid.ReadAsync<MedicationOrder>()).ToList();
                var overrides = (await grid.ReadAsync<OverrideRow>()).ToLookup(o => o.OrderId);
                foreach (var o in orders) o.LoadOverrides(overrides[o.Id].Select(x => new AlertOverride(x.AlertCode, x.Reason)));
                return (IReadOnlyList<MedicationOrder>)orders;
            }, ct);

    #endregion

    #region Doses, MAR and bill

    public async Task AddDosesAsync(IReadOnlyList<Dose> doses, CancellationToken ct)
    {
        if (doses.Count == 0) return;
        var ids = await QueryAsync<DoseIdRow>("dbo.usp_Dose_InsertMany", Scoped(new
        {
            IssuedBy = doses[0].IssuedBy,
            IssuedAtUtc = doses[0].IssuedAtUtc,
            DosesJson = Json(doses.Select((d, i) => new
            {
                Ordinal = i, d.OrderId, d.AdmissionId, d.BranchId, d.ItemId, ScheduledAt = Text(d.ScheduledAtUtc), d.Quantity, d.UnitPrice,
                Status = (byte)d.Status
            })),
            AllocationsJson = Json(doses.SelectMany((d, i) => d.Allocations.Select(a => new { Ordinal = i, a.BatchId, a.Quantity, a.UnitCost })))
        }), ct);
        foreach (var row in ids) doses[row.Ordinal].AssignId(row.Id);
    }

    /// <summary>Result sets: 1 doses, 2 batches.</summary>
    public Task<IReadOnlyList<Dose>> GetDosesAsync(IEnumerable<long> doseIds, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_Dose_GetByIds", Scoped(new { DoseIdsJson = Json(doseIds.Distinct()) }), async grid =>
        {
            var doses = (await grid.ReadAsync<Dose>()).ToList();
            var allocations = (await grid.ReadAsync<AllocationRow>()).ToLookup(a => a.DoseId);
            foreach (var d in doses) d.LoadAllocations(allocations[d.Id].Select(a => new DoseAllocation(a.BatchId, a.Quantity, a.UnitCost)));
            return (IReadOnlyList<Dose>)doses;
        }, ct);

    public Task UpdateDosesAsync(IEnumerable<Dose> doses, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Dose_UpdateMany", Scoped(new
        {
            DosesJson = Json(doses.Select(d => new
            {
                d.Id, Status = (byte)d.Status, d.RecordedBy, d.Reason, AdministeredAt = Text(d.AdministeredAtUtc), ReturnedAt = Text(d.ReturnedAtUtc)
            }))
        }), ct);

    public Task<int> CountDosesAsync(int orderId, CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_Dose_CountByOrder", Scoped(new { OrderId = orderId }), ct);

    public async Task<IReadOnlyList<(int OrderId, DateTime ScheduledAtUtc)>> GetIssuedTimesAsync(IEnumerable<int> orderIds, DateTime fromUtc,
        DateTime toUtc, CancellationToken ct)
    {
        var ids = orderIds.Distinct().ToList();
        if (ids.Count == 0) return [];
        var rows = await QueryAsync<IssuedRow>("dbo.usp_Dose_GetIssuedTimes",
            Scoped(new { OrderIdsJson = Json(ids), FromUtc = fromUtc, ToUtc = toUtc }), ct);
        return rows.Select(r => (r.OrderId, DateTime.SpecifyKind(r.ScheduledAtUtc, DateTimeKind.Utc))).ToList();
    }

    public Task<IReadOnlyList<MarRow>> GetMarAsync(int wardId, DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
        QueryAsync<MarRow>("dbo.usp_Hospital_GetMar", Scoped(new { WardId = wardId, FromUtc = fromUtc, ToUtc = toUtc }), ct);

    public Task<IReadOnlyList<BillLine>> GetBillAsync(int admissionId, CancellationToken ct) =>
        QueryAsync<BillLine>("dbo.usp_Hospital_GetBill", Scoped(new { AdmissionId = admissionId }), ct);

    private static string? Text(DateTime? utc) => utc?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    #endregion

    #region Rows

    private sealed class BedIdRow
    {
        public string Code { get; set; } = string.Empty;
        public int Id { get; set; }
    }

    private sealed class BedRow
    {
        public int WardId { get; set; }
        public int Id { get; set; }
        public string Room { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;

        public Bed ToBed() => Bed.Load(Id, Room, Code);
    }

    private sealed class OverrideRow
    {
        public int OrderId { get; set; }
        public string AlertCode { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    private sealed class DoseIdRow
    {
        public int Ordinal { get; set; }
        public long Id { get; set; }
    }

    private sealed class AllocationRow
    {
        public long DoseId { get; set; }
        public int BatchId { get; set; }
        public int Quantity { get; set; }
        public decimal UnitCost { get; set; }
    }

    private sealed class IssuedRow
    {
        public int OrderId { get; set; }
        public DateTime ScheduledAtUtc { get; set; }
    }

    #endregion
}
