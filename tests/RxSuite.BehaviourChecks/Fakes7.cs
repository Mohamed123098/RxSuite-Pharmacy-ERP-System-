using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Hospital;
using RxSuite.Domain.Hospital;

// In-memory stand-in for the BRD 8.13 hospital repository (13_Hospital.sql).
partial class Db : IHospitalRepository
{
    public List<Ward> Wards = new(); public List<Admission> Admissions = new(); public List<MedicationOrder> MedOrders = new(); public List<Dose> Doses = new();
    int bedSeq;

    Task<int> IHospitalRepository.AddWardAsync(Ward w, CancellationToken ct) { w.AssignId(Wards.Count + 1); Wards.Add(w); return Task.FromResult(w.Id); }
    Task<Ward?> IHospitalRepository.GetWardAsync(int id, CancellationToken ct) => Task.FromResult(Wards.FirstOrDefault(w => w.Id == id && w.TenantId == Me.TenantId));
    Task IHospitalRepository.AddBedsAsync(Ward w, IReadOnlyList<Bed> beds, CancellationToken ct) { foreach (var b in beds) b.AssignId(++bedSeq); return Task.CompletedTask; }
    Task<IReadOnlyList<Ward>> IHospitalRepository.GetWardsAsync(int b, CancellationToken ct) => Task.FromResult<IReadOnlyList<Ward>>(Wards.Where(w => w.TenantId == Me.TenantId && w.BranchId == b).ToList());
    Task<IReadOnlyList<BedBoardRow>> IHospitalRepository.GetWardBoardAsync(int wardId, CancellationToken ct) => Task.FromResult<IReadOnlyList<BedBoardRow>>(Wards.Single(w => w.Id == wardId).Beds.Select(b =>
    {
        var a = Admissions.FirstOrDefault(x => x.BedId == b.Id && x.Status == AdmissionStatus.Admitted);
        return new BedBoardRow { BedId = b.Id, Room = b.Room, BedCode = b.Code, AdmissionId = a?.Id, PatientId = a?.PatientId, PatientName = a is null ? null : Patients.First(p => p.Id == a.PatientId).FullName, Mrn = a?.Mrn, AdmittedAtUtc = a?.AdmittedAtUtc,
            PendingOrders = a is null ? 0 : MedOrders.Count(o => o.AdmissionId == a.Id && o.Status == MedicationOrderStatus.PendingVerification), ActiveOrders = a is null ? 0 : MedOrders.Count(o => o.AdmissionId == a.Id && o.Status == MedicationOrderStatus.Verified) };
    }).ToList());

    Task<int> IHospitalRepository.AddAdmissionAsync(Admission a, CancellationToken ct) { a.AssignId(Admissions.Count + 1); Admissions.Add(a); return Task.FromResult(a.Id); }
    Task<Admission?> IHospitalRepository.GetAdmissionAsync(int id, CancellationToken ct) => Task.FromResult(Admissions.FirstOrDefault(a => a.Id == id && a.TenantId == Me.TenantId));
    Task IHospitalRepository.UpdateAdmissionAsync(Admission a, CancellationToken ct) => Task.CompletedTask;
    Task<int?> IHospitalRepository.GetAdmissionIdByExternalIdAsync(int b, string ext, CancellationToken ct) => Task.FromResult(Admissions.FirstOrDefault(a => a.BranchId == b && a.ExternalId == ext)?.Id);
    Task<int?> IHospitalRepository.GetOpenAdmissionIdAsync(int p, CancellationToken ct) => Task.FromResult(Admissions.FirstOrDefault(a => a.PatientId == p && a.TenantId == Me.TenantId && a.Status == AdmissionStatus.Admitted)?.Id);
    Task<bool> IHospitalRepository.IsBedTakenAsync(int bed, int? except, CancellationToken ct) => Task.FromResult(Admissions.Any(a => a.BedId == bed && a.Status == AdmissionStatus.Admitted && a.Id != except));

    Task<int> IHospitalRepository.AddOrderAsync(MedicationOrder o, CancellationToken ct) { o.AssignId(MedOrders.Count + 1); MedOrders.Add(o); return Task.FromResult(o.Id); }
    Task<MedicationOrder?> IHospitalRepository.GetOrderAsync(int id, CancellationToken ct) => Task.FromResult(MedOrders.FirstOrDefault(o => o.Id == id && o.TenantId == Me.TenantId));
    Task IHospitalRepository.UpdateOrderAsync(MedicationOrder o, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<MedicationOrder>> IHospitalRepository.GetOrdersAsync(int a, CancellationToken ct) => Task.FromResult<IReadOnlyList<MedicationOrder>>(MedOrders.Where(o => o.AdmissionId == a).ToList());
    Task<IReadOnlyList<MedicationOrder>> IHospitalRepository.GetPendingOrdersAsync(int b, CancellationToken ct) => Task.FromResult<IReadOnlyList<MedicationOrder>>(MedOrders.Where(o => o.BranchId == b && o.Status == MedicationOrderStatus.PendingVerification).OrderBy(o => o.EnteredAtUtc).ToList());
    Task<IReadOnlyList<MedicationOrder>> IHospitalRepository.GetWardOrdersAsync(int wardId, CancellationToken ct) => Task.FromResult<IReadOnlyList<MedicationOrder>>(MedOrders
        .Where(o => o.Status == MedicationOrderStatus.Verified && o.IsScheduled && !o.IsDischargeMedication && Admissions.Any(a => a.Id == o.AdmissionId && a.WardId == wardId && a.Status == AdmissionStatus.Admitted)).ToList());

    Task IHospitalRepository.AddDosesAsync(IReadOnlyList<Dose> doses, CancellationToken ct)
    {
        if (doses.Any(d => Doses.Any(x => x.OrderId == d.OrderId && x.ScheduledAtUtc == d.ScheduledAtUtc))) throw new InvalidOperationException("UQ_Doses_Time");
        foreach (var d in doses) { d.AssignId(Doses.Count + 1); Doses.Add(d); }
        return Task.CompletedTask;
    }
    Task<IReadOnlyList<Dose>> IHospitalRepository.GetDosesAsync(IEnumerable<long> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<Dose>>(Doses.Where(d => ids.Contains(d.Id) && d.TenantId == Me.TenantId).ToList());
    Task IHospitalRepository.UpdateDosesAsync(IEnumerable<Dose> doses, CancellationToken ct) => Task.CompletedTask;
    Task<int> IHospitalRepository.CountDosesAsync(int orderId, CancellationToken ct) => Task.FromResult(Doses.Count(d => d.OrderId == orderId));
    Task<IReadOnlyList<(int OrderId, DateTime ScheduledAtUtc)>> IHospitalRepository.GetIssuedTimesAsync(IEnumerable<int> ids, DateTime f, DateTime t, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(int, DateTime)>>(Doses.Where(d => ids.Contains(d.OrderId) && d.ScheduledAtUtc >= f && d.ScheduledAtUtc < t).Select(d => (d.OrderId, d.ScheduledAtUtc)).ToList());
    Task<IReadOnlyList<MarRow>> IHospitalRepository.GetMarAsync(int wardId, DateTime f, DateTime t, CancellationToken ct) => Task.FromResult<IReadOnlyList<MarRow>>(Doses
        .Where(d => d.ScheduledAtUtc >= f && d.ScheduledAtUtc < t && Admissions.Any(a => a.Id == d.AdmissionId && a.WardId == wardId))
        .Select(d => { var o = MedOrders.Single(x => x.Id == d.OrderId); var a = Admissions.Single(x => x.Id == d.AdmissionId);
            return new MarRow { DoseId = d.Id, OrderId = d.OrderId, AdmissionId = d.AdmissionId, PatientName = Patients.First(p => p.Id == a.PatientId).FullName, BedCode = Wards.SelectMany(w => w.Beds).First(b => b.Id == a.BedId).Code,
                ItemName = o.ItemName, DoseUnits = o.DoseUnits, Route = o.Route, ScheduledAtUtc = d.ScheduledAtUtc, Status = d.Status, AdministeredAtUtc = d.AdministeredAtUtc, NurseName = Users.FirstOrDefault(u => u.Id == d.RecordedBy)?.FullName, Reason = d.Reason }; })
        .OrderBy(m => m.BedCode).ThenBy(m => m.ScheduledAtUtc).ToList());
    Task<IReadOnlyList<BillLine>> IHospitalRepository.GetBillAsync(int a, CancellationToken ct) => Task.FromResult<IReadOnlyList<BillLine>>(Doses.Where(d => d.AdmissionId == a).GroupBy(d => d.ItemId)
        .Select(g => new BillLine { ItemId = g.Key, ItemName = MedOrders.First(o => o.Id == g.First().OrderId).ItemName, DosesIssued = g.Count(), DosesReturned = g.Count(d => d.Status == DoseStatus.Returned),
            DosesOnWard = g.Count(d => d.Status is DoseStatus.Issued or DoseStatus.Held or DoseStatus.Refused), UnitsCharged = g.Where(d => d.Status != DoseStatus.Returned).Sum(d => d.Quantity), Amount = g.Sum(d => d.Charge) }).ToList());
}
