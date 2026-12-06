using System.Reflection;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Catalog;
using RxSuite.Application.Features.Identity;
using RxSuite.Application.Features.Inventory;
using RxSuite.Application.Features.Platform;
using RxSuite.Application.Features.Purchasing;
using RxSuite.Application.Features.Tax;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Platform;
using RxSuite.Domain.Purchasing;
using RxSuite.Domain.Sales;
using RxSuite.Domain.Tax;

static class R { public static void Set(object o, string p, object? v) => o.GetType().GetProperty(p, BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)!.SetValue(o, v); }

class Clock : IClock { public DateTime UtcNow { get; set; } = new(2026, 11, 12, 10, 0, 0, DateTimeKind.Utc); public DateOnly Today => DateOnly.FromDateTime(UtcNow); }
class Hasher : ISecretHasher { public string Hash(string s) => "H:" + s; public bool Verify(string h, string s) => h == "H:" + s; }
class Me : ICurrentUser {
    public bool IsAuthenticated { get; set; } public int TenantId { get; set; } public int UserId { get; set; } public string UserName { get; set; } = "";
    public decimal MaxDiscountPercent { get; set; } public HashSet<string> Perms = new(); public bool AllBranches = true; public HashSet<int> Branches = new();
    public bool Has(string p) => Perms.Contains(p); public bool CanAccessBranch(int b) => AllBranches || Branches.Contains(b);
    public void Become(AuthenticatedUser u) { IsAuthenticated = true; TenantId = u.TenantId; UserId = u.UserId; UserName = u.FullName; MaxDiscountPercent = u.MaxDiscountPercent; Perms = u.Permissions.ToHashSet(); AllBranches = u.HasAllBranches; Branches = u.BranchIds.ToHashSet(); }
}
class Gateway : IEtaGateway { public EtaOutcome Next = EtaOutcome.Unavailable; public Task<EtaSubmissionResult> SubmitAsync(EtaDocument d, CancellationToken ct) => Task.FromResult(new EtaSubmissionResult(Next, Next == EtaOutcome.Accepted ? "UUID-" + d.Id : null, "L", "QR", Next == EtaOutcome.Rejected ? "no tax code" : null)); }

partial class Db : IUnitOfWork, IPlatformRepository, IUserRepository, IAuditRepository, IItemRepository, IStockRepository, ISupplierRepository, IPurchaseOrderRepository, IGoodsReceiptRepository, IShiftRepository, ISaleRepository, IEtaDocumentRepository
{
    public Me Me; public Db(Me me) { Me = me; }
    public List<string> Tx = new();
    public Task BeginAsync(CancellationToken c) { Tx.Add("begin"); return Task.CompletedTask; } public Task CommitAsync(CancellationToken c) { Tx.Add("commit"); CommitClinical(); return Task.CompletedTask; } public Task RollbackAsync(CancellationToken c) { Tx.Add("rollback"); RollbackClinical(); return Task.CompletedTask; }
    // platform
    public List<Plan> Plans = new() { Plan.Create(1, "BASIC", "Basic", "أساسي", 500, 1, 3), Plan.Create(2, "PRO", "Pro", "برو", 900, null, 10), Plan.Create(3, "ENT", "Enterprise", "", 0, null, null) };
    public List<Tenant> Tenants = new(); public List<Subscription> Subs = new(); public List<Branch> Branches = new(); public int Payments;
    public Task<IReadOnlyList<Plan>> GetPlansAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Plan>>(Plans);
    public Task<int> AddTenantAsync(Tenant t, CancellationToken ct) { t.AssignId(Tenants.Count + 1); Tenants.Add(t); return Task.FromResult(t.Id); }
    public Task<TenantStatus?> GetTenantStatusAsync(int id, CancellationToken ct) => Task.FromResult(Tenants.FirstOrDefault(t => t.Id == id)?.Status);
    public Task SetTenantStatusAsync(int id, TenantStatus s, CancellationToken ct) { Tenants.First(t => t.Id == id).SetStatus(s); return Task.CompletedTask; }
    public Task<int> AddSubscriptionAsync(Subscription s, CancellationToken ct) { s.AssignId(Subs.Count + 1); Subs.Add(s); return Task.FromResult(s.Id); }
    public Task<Subscription?> GetSubscriptionAsync(int tid, CancellationToken ct) => Task.FromResult(Subs.FirstOrDefault(s => s.TenantId == tid));
    public Task UpdateSubscriptionAsync(Subscription s, CancellationToken ct) => Task.CompletedTask;
    public Task AddSubscriptionPaymentAsync(int t, decimal a, string m, string g, CancellationToken ct) { Payments++; return Task.CompletedTask; }
    public Task<IReadOnlyList<SubscriptionState>> GetSubscriptionStatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SubscriptionState>>(Subs.Select(s => new SubscriptionState { TenantId = s.TenantId, IsTrial = s.IsTrial, RenewalDate = s.RenewalDate, Status = Tenants.First(t => t.Id == s.TenantId).Status }).ToList());
    public Task<int> AddBranchAsync(Branch b, CancellationToken ct) { b.AssignId(Branches.Count + 1); Branches.Add(b); return Task.FromResult(b.Id); }
    public Task<IReadOnlyList<Branch>> GetBranchesAsync(int tid, CancellationToken ct) => Task.FromResult<IReadOnlyList<Branch>>(Branches.Where(b => b.TenantId == tid).ToList());
    // identity
    public List<User> Users = new(); public Dictionary<int, List<int>> UserBranches = new(); public List<AuditEntry> Audit = new();
    public List<Role> Roles = new() {
        Role.Create(1, "OWNER", "Owner", 100, true, typeof(Permissions).GetFields().Select(f => (string)f.GetValue(null)!)),
        Role.Create(2, "CASHIER", "Cashier", 5, false, new[] { Permissions.PosSell, Permissions.PosReturn, Permissions.InventoryView, Permissions.CustomersView, Permissions.CustomersManage, Permissions.CreditCollect, Permissions.OnlineOrders }),
        Role.Create(3, "PHARMACIST", "Pharmacist", 10, false, new[] { Permissions.PosSell, Permissions.PosReturn, Permissions.RxDispense, Permissions.InventoryView, Permissions.PosOverride, Permissions.PurchasingReceive, Permissions.StockAdjust, Permissions.ControlledView, Permissions.TransfersRequest, Permissions.TransfersShip, Permissions.TransfersReceive, Permissions.InsuranceCards, Permissions.CustomersView, Permissions.CustomersManage, Permissions.CustomersHealth, Permissions.CreditCollect, Permissions.OnlineOrders, Permissions.HospitalOrders, Permissions.HospitalVerify, Permissions.HospitalDispense, Permissions.HospitalMar }),
        Role.Create(5, "DRIVER", "Driver", 0, false, new[] { Permissions.OnlineDeliver }),
        Role.Create(4, "INVENTORY", "Inventory clerk", 0, false, new[] { Permissions.InventoryView, Permissions.PurchasingCreate, Permissions.PurchasingReceive, Permissions.StockAdjust }) };
    public Task<int> AddAsync(User u, IEnumerable<int> b, CancellationToken ct) { u.AssignId(Users.Count + 1); Users.Add(u); UserBranches[u.Id] = b.ToList(); return Task.FromResult(u.Id); }
    public Task<User?> GetByLoginAsync(string l, CancellationToken ct) => Task.FromResult(Users.FirstOrDefault(u => u.Email == l || u.Mobile == l));
    public Task<bool> LoginExistsAsync(string m, string e, CancellationToken ct) => Task.FromResult(Users.Any(u => u.Email == e || u.Mobile == m));
    public Task<User?> GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Users.FirstOrDefault(u => u.Id == id && u.TenantId == Me.TenantId));
    public Task SaveLoginStateAsync(User u, CancellationToken ct) => Task.CompletedTask;
    public Task DisableAsync(int id, CancellationToken ct) { Users.First(u => u.Id == id).Disable(); return Task.CompletedTask; }
    public Task<int> CountActiveAsync(CancellationToken ct) => Task.FromResult(Users.Count(u => u.TenantId == Me.TenantId && u.IsActive));
    public Task<IReadOnlyList<int>> GetBranchIdsAsync(int t, int u, CancellationToken ct) => Task.FromResult<IReadOnlyList<int>>(UserBranches[u]);
    public Task<Role?> GetRoleAsync(int id, CancellationToken ct) => Task.FromResult(Roles.FirstOrDefault(r => r.Id == id));
    public Task<Role?> GetRoleByCodeAsync(string c, CancellationToken ct) => Task.FromResult(Roles.FirstOrDefault(r => r.Code == c));
    public Task<IReadOnlyList<UserDto>> GetAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<UserDto>>(new List<UserDto>());
    public Task AddAsync(AuditEntry e, CancellationToken ct) { Audit.Add(e); return Task.CompletedTask; }
    public Task<PagedResult<AuditEntryDto>> GetPagedAsync(GetAuditLogQuery f, CancellationToken ct) => Task.FromResult(new PagedResult<AuditEntryDto>(new List<AuditEntryDto>(), Audit.Count, 1, 50));
    // catalog + stock
    public List<Item> Items = new(); public List<Batch> Batches = new(); public List<StockMovement> Moves = new();
    public Dictionary<int, List<string>> ItemBarcodes = new();
    public Task<int> AddAsync(Item i, IEnumerable<string> b, CancellationToken ct) { i.AssignId(Items.Count + 1); Items.Add(i); ItemBarcodes[i.Id] = b.ToList(); return Task.FromResult(i.Id); }
    public Task<bool> CodeExistsAsync(string c, CancellationToken ct) => Task.FromResult(Items.Any(i => i.Code == c && i.TenantId == Me.TenantId));
    Task<Item?> IItemRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Items.FirstOrDefault(i => i.Id == id && i.TenantId == Me.TenantId));
    public Task<IReadOnlyList<Item>> GetByIdsAsync(IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<Item>>(Items.Where(i => ids.Contains(i.Id) && i.TenantId == Me.TenantId).ToList());
    public Task UpdatePriceAsync(Item i, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<ItemSearchResult>> SearchAsync(int b, string t, DateOnly d, CancellationToken ct) => Task.FromResult<IReadOnlyList<ItemSearchResult>>(new List<ItemSearchResult>());
    Batch Copy(Batch b, int? qty = null, BatchStatus? st = null, decimal? cost = null) => Batch.Create(b.Id, b.TenantId, b.BranchId, b.ItemId, b.BatchNumber, b.ExpiryDate, qty ?? b.Quantity, cost ?? b.UnitCost, st ?? b.Status);
    public Task<IReadOnlyList<Batch>> GetBatchesAsync(int br, IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<Batch>>(Batches.Where(b => b.BranchId == br && ids.Contains(b.ItemId) && b.TenantId == Me.TenantId).Select(b => Copy(b)).ToList());
    public Task<Batch?> GetBatchAsync(int id, CancellationToken ct) => Task.FromResult(Batches.Where(b => b.Id == id && b.TenantId == Me.TenantId).Select(b => Copy(b)).FirstOrDefault());
    public Task<bool> ApplyMovementsAsync(int br, IEnumerable<StockMovement> ms, CancellationToken ct) {
        var list = ms.ToList(); if (list.Any(m => Batches.First(b => b.Id == m.BatchId).Quantity + m.Quantity < 0)) return Task.FromResult(false);
        foreach (var m in list) { var i = Batches.FindIndex(b => b.Id == m.BatchId); Batches[i] = Copy(Batches[i], Batches[i].Quantity + m.Quantity); Moves.Add(m); } return Task.FromResult(true); }
    public Task<int> ReceiveBatchAsync(int br, int item, string no, DateOnly exp, int qty, decimal cost, int grn, CancellationToken ct) {
        var i = Batches.FindIndex(b => b.BranchId == br && b.ItemId == item && b.BatchNumber == no && b.ExpiryDate == exp && b.Status == BatchStatus.Available);
        if (i < 0) { Batches.Add(Batch.Create(Batches.Count + 1, Me.TenantId, br, item, no, exp, qty, cost)); return Task.FromResult(Batches.Count); }
        var b0 = Batches[i]; Batches[i] = Copy(b0, b0.Quantity + qty, cost: (b0.Quantity * b0.UnitCost + qty * cost) / (b0.Quantity + qty)); return Task.FromResult(b0.Id); }
    public Task<int> RecallBatchAsync(int item, string no, CancellationToken ct) { var n = 0; for (var i = 0; i < Batches.Count; i++) if (Batches[i].ItemId == item && Batches[i].BatchNumber == no) { Batches[i] = Copy(Batches[i], st: BatchStatus.Recalled); n++; } return Task.FromResult(n); }
    public Task<int> QuarantineExpiredAsync(DateOnly today, CancellationToken ct) { var n = 0; for (var i = 0; i < Batches.Count; i++) if (Batches[i].ExpiryDate < today && Batches[i].Status == BatchStatus.Available) { Batches[i] = Copy(Batches[i], st: BatchStatus.Quarantine); n++; } return Task.FromResult(n); }
    public Task<IReadOnlyList<StockCardLine>> GetStockCardAsync(int b, int i, CancellationToken ct) => Task.FromResult<IReadOnlyList<StockCardLine>>(new List<StockCardLine>());
    public Task<IReadOnlyList<ExpiryAlert>> GetNearExpiryAsync(int b, DateOnly u, CancellationToken ct) => Task.FromResult<IReadOnlyList<ExpiryAlert>>(new List<ExpiryAlert>());
    public Task<IReadOnlyList<LowStockAlert>> GetLowStockAsync(int b, DateOnly t, CancellationToken ct) => Task.FromResult<IReadOnlyList<LowStockAlert>>(new List<LowStockAlert>());
    // purchasing
    public List<Supplier> Suppliers = new(); public List<PurchaseOrder> Orders = new(); public List<GoodsReceipt> Receipts = new(); public decimal SupplierBalance;
    public Task<int> AddAsync(Supplier s, CancellationToken ct) { s.AssignId(Suppliers.Count + 1); Suppliers.Add(s); return Task.FromResult(s.Id); }
    Task<Supplier?> ISupplierRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Suppliers.FirstOrDefault(s => s.Id == id));
    Task<IReadOnlyList<SupplierDto>> ISupplierRepository.GetAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SupplierDto>>(new List<SupplierDto>());
    public Task IncreaseBalanceAsync(int id, decimal a, CancellationToken ct) { SupplierBalance += a; return Task.CompletedTask; }
    public Task<int> AddAsync(PurchaseOrder o, CancellationToken ct) { o.AssignId(Orders.Count + 1); Orders.Add(o); return Task.FromResult(o.Id); }
    Task<PurchaseOrder?> IPurchaseOrderRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Orders.FirstOrDefault(o => o.Id == id));
    public Task UpdateAsync(PurchaseOrder o, CancellationToken ct) => Task.CompletedTask;
    public Task<int> AddAsync(GoodsReceipt r, CancellationToken ct) { r.AssignId(Receipts.Count + 1); Receipts.Add(r); return Task.FromResult(r.Id); }
    // sales
    public List<Shift> Shifts = new(); public List<Sale> Sales = new(); public List<SaleReturn> Returns = new(); public List<(int shift, CashMovementType t, decimal a)> Cash = new();
    public Task<int> AddAsync(Shift s, CancellationToken ct) { s.AssignId(Shifts.Count + 1); Shifts.Add(s); return Task.FromResult(s.Id); }
    public Task<Shift?> GetOpenAsync(int br, int cashier, CancellationToken ct) => Task.FromResult(Shifts.FirstOrDefault(s => s.BranchId == br && s.CashierId == cashier && s.IsOpen));
    Task<Shift?> IShiftRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Shifts.FirstOrDefault(s => s.Id == id));
    public Task<ShiftCashTotals> GetCashTotalsAsync(int id, CancellationToken ct) => Task.FromResult(new ShiftCashTotals(
        Sales.Where(s => s.ShiftId == id).SelectMany(s => s.Payments).Where(p => p.Method == PaymentMethod.Cash).Sum(p => p.Amount),
        Returns.Where(r => r.ShiftId == id && r.RefundMethod == RefundMethod.Cash).Sum(r => r.RefundTotal),
        Cash.Where(c => c.shift == id && c.t == CashMovementType.PayIn).Sum(c => c.a), Cash.Where(c => c.shift == id && c.t == CashMovementType.PayOut).Sum(c => c.a)));
    public Task AddCashMovementAsync(int id, CashMovementType t, decimal a, string r, CancellationToken ct) { Cash.Add((id, t, a)); return Task.CompletedTask; }
    public Task CloseAsync(Shift s, CancellationToken ct) => Task.CompletedTask;
    public Task<long?> GetIdByOfflineIdAsync(Guid g, CancellationToken ct) => Task.FromResult(Sales.Where(s => s.OfflineId == g).Select(s => (long?)s.Id).FirstOrDefault());
    public Task<long> AddAsync(Sale s, CancellationToken ct) { s.AssignId(Sales.Count + 1); Sales.Add(s); return Task.FromResult(s.Id); }
    Task<Sale?> ISaleRepository.GetByIdAsync(long id, CancellationToken ct) => Task.FromResult(Sales.FirstOrDefault(s => s.Id == id));
    public Task<long> AddReturnAsync(SaleReturn r, CancellationToken ct) { r.AssignId(Returns.Count + 1); Returns.Add(r); var sale = Sales.First(s => s.Id == r.SaleId);
        foreach (var l in r.Lines) { var sl = sale.Lines.First(x => x.LineNumber == l.LineNumber); R.Set(sl, "ReturnedQuantity", sl.ReturnedQuantity + l.Quantity); }
        foreach (var x in r.Restorations) { var a = sale.Lines.First(l => l.LineNumber == x.LineNumber).Allocations.First(a => a.BatchId == x.BatchId); R.Set(a, "ReturnedQuantity", a.ReturnedQuantity + x.Quantity); }
        return Task.FromResult(r.Id); }
    // eta
    public List<EtaDocument> Docs = new();
    public Task<long> AddAsync(EtaDocument d, CancellationToken ct) { d.AssignId(Docs.Count + 1); Docs.Add(d); return Task.FromResult(d.Id); }
    public Task<EtaDocument?> GetBySaleIdAsync(long id, CancellationToken ct) => Task.FromResult(Docs.FirstOrDefault(d => d.SaleId == id));
    Task<EtaDocument?> IEtaDocumentRepository.GetByIdAsync(long id, CancellationToken ct) => Task.FromResult(Docs.FirstOrDefault(d => d.Id == id));
    public Task UpdateAsync(EtaDocument d, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<EtaDocument>> GetQueuedAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<EtaDocument>>(Docs.Where(d => d.Status == EtaDocumentStatus.Queued).Take(max).ToList());
    public Task<PagedResult<EtaDocumentDto>> GetPagedAsync(EtaDocumentStatus? s, int p, int z, CancellationToken ct) => Task.FromResult(new PagedResult<EtaDocumentDto>(new List<EtaDocumentDto>(), 0, p, z));
}
