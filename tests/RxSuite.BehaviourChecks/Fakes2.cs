using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Clinical;
using RxSuite.Application.Features.Controlled;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Controlled;

// In-memory stand-ins for the BRD 8.6 / 8.7 repositories. They behave like the stored procedures:
// prescriptions are reloaded from their last committed state, and the register works out balances.
partial class Db : IDrugRepository, IPatientRepository, IPrescriberRepository, IPrescriptionRepository, IDispenseRepository, IControlledRegisterRepository
{
    // ---- central drug database
    public Dictionary<int, DrugDto> Drugs = new(); public Dictionary<int, List<IngredientInfo>> DrugIngredients = new(); public List<DrugInteraction> Interactions = new();
    public void AddDrug(int id, string name, bool rx, ControlSchedule schedule, params IngredientInfo[] ingredients) { Drugs[id] = new DrugDto { Id = id, TradeName = name, IsRxOnly = rx, ControlSchedule = schedule }; DrugIngredients[id] = ingredients.ToList(); }
    public Task<DrugDto?> GetDrugAsync(int id, CancellationToken ct) => Task.FromResult(Drugs.GetValueOrDefault(id));
    public Task<IReadOnlyList<DrugDto>> SearchDrugsAsync(string t, CancellationToken ct) => Task.FromResult<IReadOnlyList<DrugDto>>(Drugs.Values.Where(d => d.TradeName.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList());
    public Task<IReadOnlyList<ItemClinicalProfile>> GetClinicalProfilesAsync(IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<ItemClinicalProfile>>(
        Items.Where(i => ids.Contains(i.Id) && i.TenantId == Me.TenantId && i.DrugId is not null).Select(i => new ItemClinicalProfile(i.Id, i.DisplayName, DrugIngredients[i.DrugId!.Value])).ToList());
    public Task<IReadOnlyList<DrugInteraction>> GetInteractionsAsync(IEnumerable<string> codes, CancellationToken ct) => Task.FromResult<IReadOnlyList<DrugInteraction>>(Interactions.Where(x => codes.Contains(x.IngredientA) && codes.Contains(x.IngredientB)).ToList());
    // ---- patients, prescribers
    public List<Patient> Patients = new(); public List<Prescriber> Prescribers = new();
    public Task<int> AddAsync(Patient p, CancellationToken ct) { p.AssignId(Patients.Count + 1); Patients.Add(p); return Task.FromResult(p.Id); }
    Task<Patient?> IPatientRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Patients.FirstOrDefault(p => p.Id == id && p.TenantId == Me.TenantId));
    public Task<bool> NationalIdExistsAsync(string n, CancellationToken ct) => Task.FromResult(Patients.Any(p => p.NationalId == n && p.TenantId == Me.TenantId));
    public Task AddAllergyAsync(int id, PatientAllergy a, CancellationToken ct) => Task.CompletedTask; // the in-memory patient already holds it
    Task<IReadOnlyList<PatientSummaryDto>> IPatientRepository.SearchAsync(string t, CancellationToken ct) => Task.FromResult<IReadOnlyList<PatientSummaryDto>>(Patients.Where(p => p.FullName.Contains(t)).Select(p => new PatientSummaryDto { Id = p.Id, FullName = p.FullName }).ToList());
    public Task<IReadOnlyList<int>> GetCurrentMedicationItemIdsAsync(int pid, DateTime since, int? except, CancellationToken ct) => Task.FromResult<IReadOnlyList<int>>(
        Dispenses.Where(d => d.PatientId == pid && d.DispensedAtUtc >= since && (except is null || d.PrescriptionId != except)).SelectMany(d => d.Lines.Select(l => l.ItemId)).Distinct().ToList());
    public Task<IReadOnlyList<MedicationHistoryLine>> GetMedicationHistoryAsync(int pid, CancellationToken ct) => Task.FromResult<IReadOnlyList<MedicationHistoryLine>>(
        Dispenses.Where(d => d.PatientId == pid).OrderByDescending(d => d.DispensedAtUtc).SelectMany(d => d.Lines.Select(l => new MedicationHistoryLine { DispensedAtUtc = d.DispensedAtUtc, ItemId = l.ItemId, ItemName = Items.First(i => i.Id == l.ItemId).DisplayName, BaseUnits = l.BaseUnits, PrescriptionId = d.PrescriptionId, CounsellingNote = d.CounsellingNote })).ToList());
    public Task<int> AddAsync(Prescriber p, CancellationToken ct) { p.AssignId(Prescribers.Count + 1); Prescribers.Add(p); return Task.FromResult(p.Id); }
    Task<Prescriber?> IPrescriberRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Prescribers.FirstOrDefault(p => p.Id == id && p.TenantId == Me.TenantId));
    Task<IReadOnlyList<PrescriberDto>> IPrescriberRepository.SearchAsync(string t, CancellationToken ct) => Task.FromResult<IReadOnlyList<PrescriberDto>>(Prescribers.Select(p => new PrescriberDto { Id = p.Id, FullName = p.FullName }).ToList());
    // ---- prescriptions: GetById returns the last saved state, so a rolled-back sale leaves no trace
    public List<Prescription> Prescriptions = new(); Dictionary<int, (PrescriptionStatus Status, int[] Dispensed)> saved = new(), pending = new();
    public List<(int Id, int Rx, string Key, string Type)> Images = new();
    public Task<int> AddAsync(Prescription p, CancellationToken ct) { p.AssignId(Prescriptions.Count + 1); Prescriptions.Add(p); pending[p.Id] = Snapshot(p); return Task.FromResult(p.Id); }
    static (PrescriptionStatus, int[]) Snapshot(Prescription p) => (p.Status, p.Lines.Select(l => l.DispensedBaseUnits).ToArray());
    Task<Prescription?> IPrescriptionRepository.GetByIdAsync(int id, CancellationToken ct) {
        var p = Prescriptions.FirstOrDefault(x => x.Id == id && x.TenantId == Me.TenantId);
        if (p is not null && (pending.TryGetValue(id, out var s) || saved.TryGetValue(id, out s))) { R.Set(p, "Status", s.Status); for (var i = 0; i < p.Lines.Count; i++) R.Set(p.Lines[i], "DispensedBaseUnits", s.Dispensed[i]); }
        if (p is not null) { var imgs = Images.Where(x => x.Rx == id).Select(x => new PrescriptionImageInfo(x.Id, x.Type, 1, DateTime.UtcNow)).ToList(); var f = typeof(Prescription).GetField("_images", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!; ((List<PrescriptionImageInfo>)f.GetValue(p)!).Clear(); ((List<PrescriptionImageInfo>)f.GetValue(p)!).AddRange(imgs); }
        return Task.FromResult(p); }
    public Task UpdateAsync(Prescription p, CancellationToken ct) { pending[p.Id] = Snapshot(p); return Task.CompletedTask; }
    void CommitClinical() { foreach (var kv in pending) saved[kv.Key] = kv.Value; pending.Clear(); registerCommitted = Register.Count; }
    void RollbackClinical() { foreach (var id in pending.Keys.Where(k => !saved.ContainsKey(k)).ToList()) Prescriptions.RemoveAll(p => p.Id == id); pending.Clear(); RegisterRollback(); }
    public Task<int> AddImageAsync(int rx, string key, string type, int size, int by, DateTime at, CancellationToken ct) { Images.Add((Images.Count + 1, rx, key, type)); return Task.FromResult(Images.Count); }
    public Task<StoredPrescriptionImage?> GetImageAsync(int rx, int id, CancellationToken ct) => Task.FromResult(Images.Where(x => x.Id == id && x.Rx == rx).Select(x => new StoredPrescriptionImage { Id = x.Id, PrescriptionId = rx, StorageKey = x.Key, ContentType = x.Type }).FirstOrDefault());
    public Task<IReadOnlyList<OpenPrescriptionDto>> GetOpenAsync(int? pid, CancellationToken ct) => Task.FromResult<IReadOnlyList<OpenPrescriptionDto>>(Prescriptions.Where(p => pid is null || p.PatientId == pid).Select(p => new OpenPrescriptionDto { Id = p.Id, PatientId = p.PatientId }).ToList());
    // ---- dispenses
    public List<Dispense> Dispenses = new();
    public Task<long> AddAsync(Dispense d, CancellationToken ct) { d.AssignId(Dispenses.Count + 1); Dispenses.Add(d); return Task.FromResult(d.Id); }
    public Task<IReadOnlyList<DispenseLabelRow>> GetLabelRowsAsync(long saleId, CancellationToken ct) => Task.FromResult<IReadOnlyList<DispenseLabelRow>>(
        Dispenses.Where(d => d.SaleId == saleId).SelectMany(d => d.Lines.Select(l => {
            var item = Items.First(i => i.Id == l.ItemId); var line = Prescriptions.FirstOrDefault(p => p.Id == d.PrescriptionId)?.Lines.FirstOrDefault(x => x.LineNumber == l.PrescriptionLineNumber);
            return new DispenseLabelRow { PatientName = Patients.FirstOrDefault(p => p.Id == d.PatientId)?.FullName ?? "", ItemNameEn = item.NameEn, ItemNameAr = item.NameAr, DosageForm = item.DosageForm, BaseUnits = l.BaseUnits, DoseUnits = line?.DoseUnits, FrequencyPerDay = line?.FrequencyPerDay, DurationDays = line?.DurationDays, Instructions = line?.Instructions, PharmacyName = "Ph", BranchName = "Main", DispensedAtUtc = d.DispensedAtUtc }; })).ToList());
    // ---- controlled register: balance per branch and item, refuses to go below zero
    public List<ControlledRegisterEntry> Register = new(); public List<ControlledBalanceCheck> Checks = new(); int registerCommitted;
    public Task<bool> AddEntriesAsync(IReadOnlyList<ControlledRegisterEntry> entries, CancellationToken ct) {
        var balances = new Dictionary<(int, int), int>();
        foreach (var e in entries) { var k = (e.BranchId, e.ItemId); var b = balances.TryGetValue(k, out var v) ? v : Balance(e.BranchId, e.ItemId); balances[k] = b + e.Quantity; if (b + e.Quantity < 0) return Task.FromResult(false); }
        balances.Clear();
        foreach (var e in entries) { var k = (e.BranchId, e.ItemId); var b = (balances.TryGetValue(k, out var v) ? v : Balance(e.BranchId, e.ItemId)) + e.Quantity; balances[k] = b; R.Set(e, "Balance", b); e.AssignId(Register.Count + 1); Register.Add(e); }
        return Task.FromResult(true); }
    void RegisterRollback() { if (Register.Count > registerCommitted) Register.RemoveRange(registerCommitted, Register.Count - registerCommitted); }
    public void MarkRegisterCommitted() => registerCommitted = Register.Count;
    int Balance(int branch, int item) => Register.LastOrDefault(r => r.BranchId == branch && r.ItemId == item)?.Balance ?? 0;
    public Task<ControlledRegisterEntry?> GetEntryAsync(long id, CancellationToken ct) => Task.FromResult(Register.FirstOrDefault(r => r.Id == id && r.TenantId == Me.TenantId));
    public Task<int> GetBalanceAsync(int b, int i, CancellationToken ct) => Task.FromResult(Balance(b, i));
    public Task<int> GetStockQuantityAsync(int b, int i, CancellationToken ct) => Task.FromResult(Batches.Where(x => x.BranchId == b && x.ItemId == i).Sum(x => x.Quantity));
    public Task<int> GetDispensedToPatientAsync(int pid, int item, DateTime since, CancellationToken ct) {
        var mine = Register.Where(r => r.PatientId == pid && r.ItemId == item && r.Type == RegisterEntryType.Dispense && r.OccurredAtUtc >= since).ToList();
        return Task.FromResult(-(mine.Sum(r => r.Quantity) + Register.Where(r => r.CorrectsEntryId is { } c && mine.Any(m => m.Id == c)).Sum(r => r.Quantity))); }
    public Task<IReadOnlyList<RegisterLineDto>> GetEntriesAsync(int b, int i, DateOnly f, DateOnly t, CancellationToken ct) => Task.FromResult<IReadOnlyList<RegisterLineDto>>(
        Register.Where(r => r.BranchId == b && r.ItemId == i).Select(r => new RegisterLineDto { Id = r.Id, OccurredAtUtc = r.OccurredAtUtc, Type = r.Type, QuantityIn = Math.Max(r.Quantity, 0), QuantityOut = Math.Max(-r.Quantity, 0), Balance = r.Balance, PatientName = r.PatientName, PatientNationalId = r.PatientNationalId, PharmacistName = "Pharm", Note = r.Note }).ToList());
    public Task<IReadOnlyList<RegisterMonthLineDto>> GetMonthlySummaryAsync(int b, int y, int m, CancellationToken ct) => Task.FromResult<IReadOnlyList<RegisterMonthLineDto>>(new List<RegisterMonthLineDto>());
    public Task<int> AddBalanceCheckAsync(ControlledBalanceCheck c, CancellationToken ct) { c.AssignId(Checks.Count + 1); Checks.Add(c); return Task.FromResult(c.Id); }
    public Task<IReadOnlyList<ControlledItemStatusDto>> GetStatusAsync(int b, CancellationToken ct) => Task.FromResult<IReadOnlyList<ControlledItemStatusDto>>(
        Items.Where(i => i.IsControlled && i.TenantId == Me.TenantId).Select(i => { var last = Checks.LastOrDefault(c => c.ItemId == i.Id && c.BranchId == b);
            return new ControlledItemStatusDto { ItemId = i.Id, ItemName = i.DisplayName, RegisterBalance = Balance(b, i.Id), StockQuantity = Batches.Where(x => x.BranchId == b && x.ItemId == i.Id).Sum(x => x.Quantity), LastCheckAtUtc = last?.CheckedAtUtc, LastCheckCounted = last?.CountedQuantity, LastCheckMismatch = last?.IsMismatch ?? false }; }).ToList());
}

class ImageStore : IPrescriptionImageStore
{
    public Dictionary<string, byte[]> Files = new();
    public Task<string> SaveAsync(int t, byte[] c, CancellationToken ct) { var k = $"{t}/{Guid.NewGuid():N}.bin"; Files[k] = c.ToArray(); return Task.FromResult(k); }
    public Task<byte[]> ReadAsync(int t, string k, CancellationToken ct) => Task.FromResult(Files[k]);
    public Task DeleteAsync(int t, string k, CancellationToken ct) { Files.Remove(k); return Task.CompletedTask; }
}
