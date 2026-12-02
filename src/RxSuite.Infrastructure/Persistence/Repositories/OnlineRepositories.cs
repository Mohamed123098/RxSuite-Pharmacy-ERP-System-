using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Online;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Online;
using RxSuite.Infrastructure.Persistence.Connection;

namespace RxSuite.Infrastructure.Persistence.Repositories;

// REPOSITORIES for BRD 8.12. Calls marked "explicit tenant" serve requests without a logged-in user
// (the shop, WhatsApp, the payment provider): the application passes the tenant it trusts, taken
// from the request route or from the order itself.

#region Delivery zones (ONL-06)

internal sealed class DeliveryZoneRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IDeliveryZoneRepository
{
    public async Task<int> AddAsync(DeliveryZone z, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_DeliveryZone_Insert", Scoped(new
        {
            z.BranchId, z.Name, z.Fee, z.MinOrder, z.EtaMinutes, z.IsActive, AreasJson = AreasJson(z)
        }), ct);
        z.AssignId(id);
        return id;
    }

    public async Task<DeliveryZone?> GetByIdAsync(int zoneId, CancellationToken ct) =>
        (await ReadZonesAsync(Scoped(new { BranchId = (int?)null, ZoneId = zoneId }), ct)).SingleOrDefault();

    public Task UpdateAsync(DeliveryZone z, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_DeliveryZone_Update", Scoped(new
        {
            ZoneId = z.Id, z.Name, z.Fee, z.MinOrder, z.EtaMinutes, z.IsActive, AreasJson = AreasJson(z)
        }), ct);

    public Task<IReadOnlyList<DeliveryZone>> GetAllAsync(int? branchId, CancellationToken ct) =>
        ReadZonesAsync(Scoped(new { BranchId = branchId, ZoneId = (int?)null }), ct);

    /// <summary>Result sets: 1 the zones, 2 their areas.</summary>
    private Task<IReadOnlyList<DeliveryZone>> ReadZonesAsync(object parameters, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_DeliveryZone_GetAll", parameters, async grid =>
        {
            var zones = (await grid.ReadAsync<DeliveryZone>()).ToList();
            var areas = (await grid.ReadAsync<ZoneAreaRow>()).ToLookup(a => a.ZoneId);
            foreach (var zone in zones) zone.LoadAreas(areas[zone.Id].Select(a => a.Area));
            return (IReadOnlyList<DeliveryZone>)zones;
        }, ct);

    private static string AreasJson(DeliveryZone z) =>
        Json(z.Areas.Select(a => new { Area = a, AreaKey = DeliveryZone.Normalise(a) }));
}

internal sealed class ZoneAreaRow
{
    public int ZoneId { get; set; }
    public string Area { get; set; } = string.Empty;
}

#endregion

#region Online orders

internal sealed class OnlineOrderRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IOnlineOrderRepository
{
    #region With a logged-in user

    public Task<OnlineOrder?> GetByIdAsync(long orderId, CancellationToken ct) => ReadOrderAsync(Scoped(new { OrderId = orderId }), ct);

    public Task<IReadOnlyList<OrderInboxRow>> GetInboxAsync(int? branchId, OrderStatus? status, bool unassignedToo, CancellationToken ct) =>
        QueryAsync<OrderInboxRow>("dbo.usp_OnlineOrder_GetInbox",
            Scoped(new { BranchId = branchId, Status = (byte?)status, UnassignedToo = unassignedToo }), ct);

    public Task<IReadOnlyList<DriverOrderRow>> GetDriverOrdersAsync(int driverId, CancellationToken ct) =>
        QueryAsync<DriverOrderRow>("dbo.usp_OnlineOrder_GetDriverOrders", Scoped(new { DriverId = driverId }), ct);

    public Task<IReadOnlyList<DeliveredOrderRow>> GetRunDeliveriesAsync(int shiftId, CancellationToken ct) =>
        QueryAsync<DeliveredOrderRow>("dbo.usp_OnlineOrder_GetRunDeliveries", Scoped(new { ShiftId = shiftId }), ct);

    public Task<int> CountOutWithDriverAsync(int driverId, CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_OnlineOrder_CountOutWithDriver", Scoped(new { DriverId = driverId }), ct);

    #endregion

    #region Explicit tenant: orders

    public async Task<long> AddAsync(OnlineOrder o, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<long>("dbo.usp_OnlineOrder_Insert", new
        {
            o.TenantId, Channel = (byte)o.Channel, o.PatientId, o.BranchId, Fulfilment = (byte)o.Fulfilment, o.Area, o.Address, o.ZoneId,
            o.DeliveryFee, o.MinOrder, o.EtaMinutes, PaymentMethod = (byte)o.PaymentMethod, PaymentStatus = (byte)o.PaymentStatus,
            Status = (byte)o.Status, o.CreatedAtUtc, o.StatusChangedAtUtc, o.CustomerNote, o.TrackingToken,
            LinesJson = LinesJson(o), ImagesJson = Json(o.RxImageKeys), HistoryJson = HistoryJson(o.History)
        }, ct);
        o.AssignId(id);
        return id;
    }

    public Task UpdateAsync(OnlineOrder o, int historyCountWhenLoaded, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_OnlineOrder_Update", new
        {
            o.TenantId, OrderId = o.Id, o.BranchId, Fulfilment = (byte)o.Fulfilment, o.Area, o.Address, o.ZoneId, o.DeliveryFee, o.MinOrder,
            o.EtaMinutes, PaymentStatus = (byte)o.PaymentStatus, o.PaymentReference, o.PaymentLink, Status = (byte)o.Status,
            o.StatusChangedAtUtc, o.CustomerNote, o.CancelReason, o.QuotedBy, o.PharmacistReviewed, o.DriverId, o.SaleId, o.CashCollected,
            o.ProofImageKey, o.DeliveredAtUtc, Rating = (byte?)o.Rating, o.Feedback,
            NowUtc = o.History.Count > historyCountWhenLoaded ? o.History[^1].AtUtc : o.StatusChangedAtUtc,
            LinesJson = LinesJson(o), ImagesJson = Json(o.RxImageKeys),
            ReservationsJson = Json(o.Reservations.Select(r => new { r.LineNumber, r.BatchId, r.Quantity, r.UnitCost })),
            HistoryJson = HistoryJson(o.HistorySince(historyCountWhenLoaded))
        }, ct);

    public Task<OnlineOrder?> GetForTenantAsync(int tenantId, long orderId, CancellationToken ct) =>
        ReadOrderAsync(new { TenantId = tenantId, OrderId = orderId }, ct);

    public async Task<OnlineOrder?> GetByTrackingTokenAsync(string token, CancellationToken ct)
    {
        if (token.Length != 32) return null;
        var found = await QuerySingleOrDefaultAsync<TokenRow>("dbo.usp_OnlineOrder_GetIdByToken", new { TrackingToken = token }, ct);
        return found is null ? null : await GetForTenantAsync(found.TenantId, found.OrderId, ct);
    }

    public async Task<OnlineOrder?> GetOpenWhatsAppOrderAsync(int tenantId, int patientId, CancellationToken ct)
    {
        var id = await QuerySingleOrDefaultAsync<long?>("dbo.usp_OnlineOrder_GetOpenWhatsApp", new { TenantId = tenantId, PatientId = patientId }, ct);
        return id is null ? null : await GetForTenantAsync(tenantId, id.Value, ct);
    }

    /// <summary>Result sets: 1 the order, 2 lines, 3 images, 4 reservations, 5 history.</summary>
    private Task<OnlineOrder?> ReadOrderAsync(object parameters, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_OnlineOrder_GetById", parameters, async grid =>
        {
            var order = await grid.ReadSingleOrDefaultAsync<OnlineOrder>();
            var lines = await grid.ReadAsync<LineRow>();
            var images = await grid.ReadAsync<string>();
            var reservations = await grid.ReadAsync<ReservationRow>();
            var history = await grid.ReadAsync<HistoryRow>();
            order?.Load(
                lines.Select(l => new OrderLine(l.LineNumber, l.ItemId, l.ItemName, (UnitType)l.Unit, l.Quantity, l.BaseUnits, l.UnitPrice,
                    l.LineTotal, l.IsRxOnly)),
                images,
                reservations.Select(r => new OrderReservation(r.LineNumber, r.BatchId, r.Quantity, r.UnitCost)),
                history.Select(h => new OrderStatusChange((OrderStatus)h.Status, h.AtUtc, h.ByUserId, h.Note)));
            return order;
        }, ct);

    #endregion

    #region Explicit tenant: customers, catalogue, zones, items, stock

    public Task<int> GetOrCreateCustomerAsync(int tenantId, string mobile, string? name, CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_Customer_GetOrCreateByMobile", new { TenantId = tenantId, Mobile = mobile, Name = name }, ct);

    public async Task<CustomerContact?> GetCustomerContactAsync(int tenantId, int patientId, CancellationToken ct)
    {
        var row = await QuerySingleOrDefaultAsync<ContactRow>("dbo.usp_Customer_GetContact", new { TenantId = tenantId, PatientId = patientId }, ct);
        return row is null ? null : new CustomerContact(row.FullName, row.Mobile, row.IsAnonymised);
    }

    public Task<int> AddCustomerAddressAsync(int tenantId, int patientId, string area, string address, CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_CustomerAddress_Add", new { TenantId = tenantId, PatientId = patientId, Area = area, Address = address }, ct);

    public Task<IReadOnlyList<CatalogueItem>> GetCatalogueAsync(int tenantId, string? term, int? branchId, CancellationToken ct) =>
        QueryAsync<CatalogueItem>("dbo.usp_Online_GetCatalogue",
            new { TenantId = tenantId, Term = string.IsNullOrWhiteSpace(term) ? null : term, BranchId = branchId }, ct);

    public async Task<IReadOnlyList<DeliveryZone>> GetActiveZonesAsync(int tenantId, CancellationToken ct) =>
        (await QueryMultipleAsync("dbo.usp_DeliveryZone_GetAll", new { TenantId = tenantId, BranchId = (int?)null, ZoneId = (int?)null },
            async grid =>
            {
                var zones = (await grid.ReadAsync<DeliveryZone>()).ToList();
                var areas = (await grid.ReadAsync<ZoneAreaRow>()).ToLookup(a => a.ZoneId);
                foreach (var zone in zones) zone.LoadAreas(areas[zone.Id].Select(a => a.Area));
                return zones;
            }, ct)).Where(z => z.IsActive).ToList();

    public Task<IReadOnlyList<Item>> GetItemsAsync(int tenantId, IEnumerable<int> itemIds, CancellationToken ct) =>
        QueryAsync<Item>("dbo.usp_Item_GetByIds", new { TenantId = tenantId, ItemIdsJson = Json(itemIds) }, ct);

    public Task<IReadOnlyList<BranchItemSetting>> GetBranchSettingsAsync(int tenantId, int branchId, IEnumerable<int> itemIds, CancellationToken ct) =>
        QueryAsync<BranchItemSetting>("dbo.usp_BranchItemSetting_GetByItems",
            new { TenantId = tenantId, BranchId = branchId, ItemIdsJson = Json(itemIds) }, ct);

    public Task<IReadOnlyList<Batch>> GetBatchesAsync(int tenantId, int branchId, IEnumerable<int> itemIds, CancellationToken ct) =>
        QueryAsync<Batch>("dbo.usp_Batch_GetByItems", new { TenantId = tenantId, BranchId = branchId, ItemIdsJson = Json(itemIds) }, ct);

    public Task<bool> ApplyStockMovementsAsync(int tenantId, int userId, int branchId, IEnumerable<StockMovement> movements, CancellationToken ct)
    {
        var rows = movements.Select(m => new { m.BatchId, m.Quantity, Type = (byte)m.Type, m.DocumentType, m.DocumentId, m.Reason }).ToList();
        return rows.Count == 0
            ? Task.FromResult(true)
            : ExecuteScalarAsync<bool>("dbo.usp_Stock_ApplyMovements",
                new { TenantId = tenantId, UserId = userId, BranchId = branchId, MovementsJson = Json(rows) }, ct);
    }

    #endregion

    #region Rows and JSON

    private static string LinesJson(OnlineOrder o) => Json(o.Lines.Select(l => new
    {
        l.LineNumber, l.ItemId, l.ItemName, Unit = (byte)l.Unit, l.Quantity, l.BaseUnits, l.UnitPrice, l.LineTotal, l.IsRxOnly
    }));

    private static string HistoryJson(IEnumerable<OrderStatusChange> history) =>
        Json(history.Select(h => new { Status = (byte)h.Status, h.ByUserId, h.Note }));

    private sealed class LineRow
    {
        public int LineNumber { get; set; }
        public int ItemId { get; set; }
        public string ItemName { get; set; } = string.Empty;
        public byte Unit { get; set; }
        public int Quantity { get; set; }
        public int BaseUnits { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal LineTotal { get; set; }
        public bool IsRxOnly { get; set; }
    }

    private sealed class ReservationRow
    {
        public int LineNumber { get; set; }
        public int BatchId { get; set; }
        public int Quantity { get; set; }
        public decimal UnitCost { get; set; }
    }

    private sealed class HistoryRow
    {
        public byte Status { get; set; }
        public DateTime AtUtc { get; set; }
        public int? ByUserId { get; set; }
        public string? Note { get; set; }
    }

    private sealed class TokenRow
    {
        public int TenantId { get; set; }
        public long OrderId { get; set; }
    }

    private sealed class ContactRow
    {
        public string FullName { get; set; } = string.Empty;
        public string? Mobile { get; set; }
        public bool IsAnonymised { get; set; }
    }

    #endregion
}

#endregion
