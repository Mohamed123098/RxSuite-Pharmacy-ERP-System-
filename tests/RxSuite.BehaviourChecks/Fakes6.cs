using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Online;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Online;

// In-memory stand-ins for the BRD 8.12 repositories and the online payment gateway.
partial class Db : IDeliveryZoneRepository, IOnlineOrderRepository, IOnlinePaymentGateway
{
    public List<DeliveryZone> Zones = new(); public List<OnlineOrder> OnlineOrders = new(); public List<(int Patient, string Area, string Address)> Addresses = new();
    public bool PaymentConfigured; public RefundOutcome RefundOutcome = RefundOutcome.NotConfigured; public List<string> Refunds = new();

    Task<PaymentLinkResult> IOnlinePaymentGateway.CreateLinkAsync(int t, long id, decimal amount, string? m, CancellationToken ct) =>
        Task.FromResult(PaymentConfigured ? new PaymentLinkResult(true, $"https://pay.test/{id}", $"pl-{id}") : new PaymentLinkResult(false));
    Task<RefundResult> IOnlinePaymentGateway.RefundAsync(int t, string r, decimal a, CancellationToken ct) { Refunds.Add(r); return Task.FromResult(new RefundResult(RefundOutcome, "rf-1")); }

    Task<int> IDeliveryZoneRepository.AddAsync(DeliveryZone z, CancellationToken ct) { z.AssignId(Zones.Count + 1); Zones.Add(z); return Task.FromResult(z.Id); }
    Task<DeliveryZone?> IDeliveryZoneRepository.GetByIdAsync(int id, CancellationToken ct) => Task.FromResult(Zones.FirstOrDefault(z => z.Id == id && z.TenantId == Me.TenantId));
    Task IDeliveryZoneRepository.UpdateAsync(DeliveryZone z, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<DeliveryZone>> IDeliveryZoneRepository.GetAllAsync(int? b, CancellationToken ct) => Task.FromResult<IReadOnlyList<DeliveryZone>>(Zones.Where(z => z.TenantId == Me.TenantId && (b == null || z.BranchId == b)).ToList());

    Task<OnlineOrder?> IOnlineOrderRepository.GetByIdAsync(long id, CancellationToken ct) => Task.FromResult(OnlineOrders.FirstOrDefault(o => o.Id == id && o.TenantId == Me.TenantId));
    Task<IReadOnlyList<OrderInboxRow>> IOnlineOrderRepository.GetInboxAsync(int? b, OrderStatus? st, bool un, CancellationToken ct) => Task.FromResult<IReadOnlyList<OrderInboxRow>>(OnlineOrders
        .Where(o => o.TenantId == Me.TenantId && (b == null || o.BranchId == b || (un && o.BranchId == null)) && (st == null || o.Status == st))
        .Select(o => new OrderInboxRow { Id = o.Id, BranchId = o.BranchId, Status = o.Status, Fulfilment = o.Fulfilment, EtaMinutes = o.EtaMinutes, ItemsTotal = o.ItemsTotal, ImageCount = o.RxImageKeys.Count, HasRxItems = o.HasRxItems, StatusChangedAtUtc = o.StatusChangedAtUtc, CustomerName = Patients.First(p => p.Id == o.PatientId).FullName }).ToList());
    Task<IReadOnlyList<DriverOrderRow>> IOnlineOrderRepository.GetDriverOrdersAsync(int d, CancellationToken ct) => Task.FromResult<IReadOnlyList<DriverOrderRow>>(OnlineOrders
        .Where(o => o.DriverId == d && o.Status == OrderStatus.OutForDelivery)
        .Select(o => new DriverOrderRow { Id = o.Id, Area = o.Area, Address = o.Address, Mobile = Patients.First(p => p.Id == o.PatientId).Mobile, PaymentMethod = o.PaymentMethod, ItemsTotal = o.ItemsTotal, DeliveryFee = o.DeliveryFee, ItemCount = o.Lines.Count }).ToList());
    Task<IReadOnlyList<DeliveredOrderRow>> IOnlineOrderRepository.GetRunDeliveriesAsync(int shift, CancellationToken ct) => Task.FromResult<IReadOnlyList<DeliveredOrderRow>>(OnlineOrders
        .Where(o => o.SaleId != null && Sales.First(s => s.Id == o.SaleId).ShiftId == shift)
        .Select(o => new DeliveredOrderRow { OrderId = o.Id, SaleId = o.SaleId!.Value, PaymentMethod = o.PaymentMethod, ItemsTotal = o.ItemsTotal, DeliveryFee = o.DeliveryFee, CashCollected = o.CashCollected ?? 0 }).ToList());
    Task<int> IOnlineOrderRepository.CountOutWithDriverAsync(int d, CancellationToken ct) => Task.FromResult(OnlineOrders.Count(o => o.DriverId == d && o.Status == OrderStatus.OutForDelivery));

    Task<long> IOnlineOrderRepository.AddAsync(OnlineOrder o, CancellationToken ct) { o.AssignId(OnlineOrders.Count + 1); OnlineOrders.Add(o); return Task.FromResult(o.Id); }
    Task IOnlineOrderRepository.UpdateAsync(OnlineOrder o, int loaded, CancellationToken ct) => Task.CompletedTask;
    Task<OnlineOrder?> IOnlineOrderRepository.GetForTenantAsync(int t, long id, CancellationToken ct) => Task.FromResult(OnlineOrders.FirstOrDefault(o => o.Id == id && o.TenantId == t));
    Task<OnlineOrder?> IOnlineOrderRepository.GetByTrackingTokenAsync(string token, CancellationToken ct) => Task.FromResult(OnlineOrders.FirstOrDefault(o => o.TrackingToken == token));
    Task<OnlineOrder?> IOnlineOrderRepository.GetOpenWhatsAppOrderAsync(int t, int p, CancellationToken ct) => Task.FromResult(OnlineOrders.LastOrDefault(o => o.TenantId == t && o.PatientId == p && o.Channel == OrderChannel.WhatsApp && o.Status is OrderStatus.New or OrderStatus.Quoted));
    Task<int> IOnlineOrderRepository.GetOrCreateCustomerAsync(int t, string m, string? n, CancellationToken ct)
    {
        var found = Patients.FirstOrDefault(p => p.TenantId == t && p.Mobile == m);
        if (found is not null) return Task.FromResult(found.Id);
        var p = Patient.Create(t, string.IsNullOrWhiteSpace(n) ? m : n, null, m, null, [], DateOnly.FromDateTime(DateTime.UtcNow));
        p.AssignId(Patients.Count + 1); Patients.Add(p); return Task.FromResult(p.Id);
    }
    Task<CustomerContact?> IOnlineOrderRepository.GetCustomerContactAsync(int t, int id, CancellationToken ct) => Task.FromResult(Patients.Where(p => p.Id == id && p.TenantId == t).Select(p => new CustomerContact(p.FullName, p.Mobile, p.IsAnonymised)).FirstOrDefault());
    Task<int> IOnlineOrderRepository.AddCustomerAddressAsync(int t, int p, string a, string ad, CancellationToken ct) { if (!Addresses.Contains((p, a, ad))) Addresses.Add((p, a, ad)); return Task.FromResult(Addresses.IndexOf((p, a, ad)) + 1); }
    Task<IReadOnlyList<CatalogueItem>> IOnlineOrderRepository.GetCatalogueAsync(int t, string? term, int? b, CancellationToken ct) => Task.FromResult<IReadOnlyList<CatalogueItem>>(Items
        .Where(i => i.TenantId == t && i.IsActive && !i.RequiresPharmacist && (term == null || i.NameEn.Contains(term)))
        .Select(i => new CatalogueItem { ItemId = i.Id, NameEn = i.NameEn, BoxPrice = BranchSettings.FirstOrDefault(s => s.BranchId == b && s.ItemId == i.Id)?.SellingPrice ?? i.SellingPrice, InStock = Batches.Any(x => x.ItemId == i.Id && x.Quantity > 0 && (b == null || x.BranchId == b)) }).ToList());
    Task<IReadOnlyList<DeliveryZone>> IOnlineOrderRepository.GetActiveZonesAsync(int t, CancellationToken ct) => Task.FromResult<IReadOnlyList<DeliveryZone>>(Zones.Where(z => z.TenantId == t && z.IsActive).ToList());
    Task<IReadOnlyList<Item>> IOnlineOrderRepository.GetItemsAsync(int t, IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<Item>>(Items.Where(i => i.TenantId == t && ids.Contains(i.Id)).ToList());
    Task<IReadOnlyList<BranchItemSetting>> IOnlineOrderRepository.GetBranchSettingsAsync(int t, int b, IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<BranchItemSetting>>(BranchSettings.Where(s => s.BranchId == b && ids.Contains(s.ItemId)).ToList());
    Task<IReadOnlyList<Batch>> IOnlineOrderRepository.GetBatchesAsync(int t, int b, IEnumerable<int> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<Batch>>(Batches.Where(x => x.TenantId == t && x.BranchId == b && ids.Contains(x.ItemId)).Select(x => Copy(x)).ToList());
    Task<bool> IOnlineOrderRepository.ApplyStockMovementsAsync(int t, int u, int b, IEnumerable<StockMovement> ms, CancellationToken ct) => ApplyMovementsAsync(b, ms, ct);
    public int StockOf(int item, int branch) => Batches.Where(x => x.ItemId == item && x.BranchId == branch).Sum(x => x.Quantity);
}
