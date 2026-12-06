using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Controlled;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Online;
using RxSuite.Domain.Rules;
using RxSuite.Domain.Sales;

namespace RxSuite.Application.Features.Online;

// USE CASES (BRD 8.12) for the branch: the order inbox with SLA timers (ONL-04, US-ONL-3), routing
// and reassignment (ONL-05), quote and review (ONL-03, BR-ONL-1), confirmation with reservation
// (BR-ONL-3), preparation, dispatch, pickup, cancellation with refund (BR-ONL-2), and zones (ONL-06).

#region Inbox and details (ONL-04)

[RequiresPermission(Permissions.OnlineOrders)]
public sealed record GetOrderInboxQuery(int? BranchId = null, OrderStatus? Status = null) : IQuery<IReadOnlyList<InboxItemDto>>;

internal sealed class GetOrderInboxHandler(IOnlineOrderRepository orders, ICurrentUser currentUser, IClock clock, BusinessRules rules)
    : IRequestHandler<GetOrderInboxQuery, IReadOnlyList<InboxItemDto>>
{
    public async Task<Result<IReadOnlyList<InboxItemDto>>> HandleAsync(GetOrderInboxQuery q, CancellationToken ct)
    {
        if (q.BranchId is { } branch && !currentUser.CanAccessBranch(branch)) return Errors.BranchNotAllowed;

        // Orders not routed yet (a WhatsApp message without an area) are everyone's until someone routes them.
        var rows = await orders.GetInboxAsync(q.BranchId, q.Status, unassignedToo: true, ct);
        return rows.Where(r => r.BranchId is null || currentUser.CanAccessBranch(r.BranchId.Value))
            .Select(r =>
            {
                var minutes = (int)(clock.UtcNow - r.StatusChangedAtUtc).TotalMinutes;
                var sla = SlaFor(r, rules.Online);
                return new InboxItemDto(r, minutes, sla, sla is not null && minutes > sla);
            })
            .OrderByDescending(i => i.IsLate).ThenBy(i => i.Order.StatusChangedAtUtc)
            .ToList();
    }

    /// <summary>ONL-04 SLA timers. A quote waiting for the customer has none: the clock is theirs.</summary>
    private static int? SlaFor(OrderInboxRow r, OnlineRules rules) => r.Status switch
    {
        OrderStatus.New => rules.QuoteSlaMinutes,
        OrderStatus.Confirmed => rules.StartSlaMinutes,
        OrderStatus.Preparing => rules.PrepareSlaMinutes,
        OrderStatus.Ready when r.Fulfilment == Fulfilment.Delivery => rules.DispatchSlaMinutes,
        OrderStatus.OutForDelivery => r.EtaMinutes,
        _ => null
    };
}

[RequiresPermission(Permissions.OnlineOrders)]
public sealed record GetOnlineOrderQuery(long OrderId) : IQuery<OnlineOrderDto>;

internal sealed class GetOnlineOrderHandler(IOnlineOrderRepository orders, ICurrentUser currentUser) : IRequestHandler<GetOnlineOrderQuery, OnlineOrderDto>
{
    public async Task<Result<OnlineOrderDto>> HandleAsync(GetOnlineOrderQuery q, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, q.OrderId, ct);
        if (o.IsFailure) return o.Error;
        var order = o.Value;
        var contact = await orders.GetCustomerContactAsync(order.TenantId, order.PatientId, ct);

        return new OnlineOrderDto(order.Id, order.Channel, order.Status, order.PatientId, contact?.FullName ?? string.Empty, contact?.Mobile,
            order.BranchId, order.Fulfilment, order.Area, order.Address, order.DeliveryFee, order.MinOrder, order.EtaMinutes, order.PaymentMethod,
            order.PaymentStatus, order.PaymentReference, order.PaymentLink, order.CustomerNote,
            order.Lines.Select(l => new OrderLineDto(l.LineNumber, l.ItemId, l.ItemName, l.Unit, l.Quantity, l.UnitPrice, l.LineTotal, l.IsRxOnly)).ToList(),
            order.ItemsTotal, order.Total, order.RxImageKeys.Count, order.PharmacistReviewed, order.DriverId, order.SaleId, order.Rating,
            order.Feedback, order.CancelReason, order.History);
    }
}

/// <summary>A prescription photo of the order. Every view is logged, as for prescriptions (BR-RX-3).</summary>
[RequiresPermission(Permissions.OnlineOrders)]
public sealed record GetOrderImageQuery(long OrderId, int Index) : IQuery<ExportedFile>;

internal sealed class GetOrderImageHandler(IOnlineOrderRepository orders, IPrescriptionImageStore store, ICurrentUser currentUser, IAuditTrail audit)
    : IRequestHandler<GetOrderImageQuery, ExportedFile>
{
    public async Task<Result<ExportedFile>> HandleAsync(GetOrderImageQuery q, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, q.OrderId, ct);
        if (o.IsFailure) return o.Error;
        if (q.Index < 0 || q.Index >= o.Value.RxImageKeys.Count) return Errors.NotFound("Image", q.Index);

        var content = await store.ReadAsync(o.Value.TenantId, o.Value.RxImageKeys[q.Index], ct);
        await audit.RecordAsync("Online", "OrderImageViewed", o.Value.Id, newValue: q.Index.ToString(), ct: ct);
        var type = Clinical.ImageSignature.Detect(content) ?? "application/octet-stream";
        return new ExportedFile($"order-{o.Value.Id}-{q.Index + 1}{(type == "application/pdf" ? ".pdf" : type == "image/png" ? ".png" : ".jpg")}",
            type, content);
    }
}

internal static class OrderAccess
{
    public static async Task<Result<OnlineOrder>> LoadAsync(IOnlineOrderRepository orders, ICurrentUser user, long orderId, CancellationToken ct)
    {
        var order = await orders.GetByIdAsync(orderId, ct);
        if (order is null) return Errors.NotFound("Order", orderId);
        if (order.BranchId is { } branch && !user.CanAccessBranch(branch)) return Errors.BranchNotAllowed;
        return order;
    }
}

#endregion

#region Commands: route, quote, confirm (ONL-05, ONL-03, BR-ONL-1, BR-ONL-3)

/// <summary>ONL-05 manual reassignment, or routing a WhatsApp order once the area is known.</summary>
[RequiresPermission(Permissions.OnlineOrders)]
public sealed record AssignOnlineOrderCommand(long OrderId, int BranchId, Fulfilment Fulfilment, string? Area, string? Address) : ICommand<Unit>;

internal sealed class AssignOnlineOrderHandler(IOnlineOrderRepository orders, IDeliveryZoneRepository zones, ICurrentUser currentUser,
    IAuditTrail audit) : IRequestHandler<AssignOnlineOrderCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(AssignOnlineOrderCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;
        if (!currentUser.CanAccessBranch(c.BranchId)) return Errors.BranchNotAllowed;

        var zone = c.Fulfilment == Fulfilment.Delivery
            ? (await zones.GetAllAsync(c.BranchId, ct)).FirstOrDefault(z => z.Covers(c.Area))
            : null;
        if (c.Fulfilment == Fulfilment.Delivery && zone is null)
            return Error.Conflict("Order.NoDelivery", $"This branch has no delivery zone for {c.Area}.");

        var before = o.Value.BranchId;
        var loaded = o.Value.History.Count;
        o.Value.AssignTo(c.BranchId, zone, c.Fulfilment, c.Area, c.Address);
        await orders.UpdateAsync(o.Value, loaded, ct);
        await audit.RecordAsync("Online", "OrderAssigned", o.Value.Id, before?.ToString(), c.BranchId.ToString(), branchId: c.BranchId, ct: ct);
        return Unit.Value;
    }
}

/// <summary>
/// ONL-03: the pharmacy prices the order (the prescription photo read into lines) and the patient gets
/// the quote, with a payment link when they pay online. Prescription items need a pharmacist (BR-ONL-1).
/// </summary>
/// <param name="Payment">Changes how the customer pays (for example a WhatsApp order paying by link).</param>
[RequiresPermission(Permissions.OnlineOrders)]
public sealed record QuoteOnlineOrderCommand(long OrderId, IReadOnlyList<OrderLineRequest> Lines, OrderPaymentMethod? Payment = null)
    : ICommand<decimal>;

internal sealed class QuoteOnlineOrderHandler(IOnlineOrderRepository orders, IItemRepository items, IBranchItemSettingRepository branchSettings,
    IUserRepository users, IMessagingRepository messaging, IOnlinePaymentGateway payments, ICurrentUser currentUser, IAuditTrail audit,
    IClock clock, BusinessRules rules) : IRequestHandler<QuoteOnlineOrderCommand, decimal>
{
    public async Task<Result<decimal>> HandleAsync(QuoteOnlineOrderCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;
        var order = o.Value;
        if (order.BranchId is not { } branchId) return Error.Validation("Order.Unassigned", "Assign the order to a branch first.");

        var itemList = await items.GetByIdsAsync((c.Lines ?? []).Select(l => l.ItemId).Distinct(), ct);
        var lines = OrderPricing.Price(c.Lines, itemList, await branchSettings.GetAsync(branchId, itemList.Select(i => i.Id), ct), rules);
        if (lines.IsFailure) return lines.Error;

        if (c.Payment is { } payment) order.ChoosePayment(payment);

        // BR-ONL-1: a licensed pharmacist reviews prescription items.
        var me = await users.GetByIdAsync(currentUser.UserId, ct);
        var isPharmacist = me is not null && me.CanActAsPharmacist(clock.Today) && currentUser.Has(Permissions.RxDispense);

        string? link = null;
        if (order.PaymentMethod == OrderPaymentMethod.Online)
        {
            var total = lines.Value.Sum(l => l.LineTotal) + order.DeliveryFee;
            var contact = await orders.GetCustomerContactAsync(order.TenantId, order.PatientId, ct);
            link = (await payments.CreateLinkAsync(order.TenantId, order.Id, total, contact?.Mobile, ct)).Url;
        }

        var loaded = order.History.Count;
        order.Quote(lines.Value, itemList.ToArray(), currentUser.UserId, isPharmacist, link, clock.UtcNow);
        await orders.UpdateAsync(order, loaded, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, order, rules, clock, ct);

        if (order.HasRxItems)
            await audit.RecordAsync("Online", "PrescriptionReviewed", order.Id, newValue: $"{order.Total:0.00} EGP", branchId: branchId, ct: ct);
        return order.Total;
    }
}

/// <summary>The customer accepted (on the phone or WhatsApp, or paid): stock is reserved (BR-ONL-3).</summary>
[RequiresPermission(Permissions.OnlineOrders)]
public sealed record ConfirmOnlineOrderCommand(long OrderId) : ICommand<Unit>;

internal sealed class ConfirmOnlineOrderHandler(IOnlineOrderRepository orders, IMessagingRepository messaging, ICurrentUser currentUser,
    IClock clock, BusinessRules rules) : IRequestHandler<ConfirmOnlineOrderCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(ConfirmOnlineOrderCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;

        var loaded = o.Value.History.Count;
        var confirmed = await OrderStock.ConfirmAsync(orders, o.Value, currentUser.UserId, clock, ct);
        if (confirmed.IsFailure) return confirmed.Error;

        await orders.UpdateAsync(o.Value, loaded, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, o.Value, rules, clock, ct);
        return Unit.Value;
    }
}

#endregion

#region Commands: prepare, ready, dispatch, pick up (ONL-04, ONL-07)

public enum OrderStep : byte { StartPreparing = 1, MarkReady = 2 }

[RequiresPermission(Permissions.OnlineOrders)]
public sealed record AdvanceOnlineOrderCommand(long OrderId, OrderStep Step) : ICommand<OrderStatus>;

internal sealed class AdvanceOnlineOrderHandler(IOnlineOrderRepository orders, IMessagingRepository messaging, ICurrentUser currentUser,
    IClock clock, BusinessRules rules) : IRequestHandler<AdvanceOnlineOrderCommand, OrderStatus>
{
    public async Task<Result<OrderStatus>> HandleAsync(AdvanceOnlineOrderCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;

        var loaded = o.Value.History.Count;
        if (c.Step == OrderStep.StartPreparing) o.Value.StartPreparing(currentUser.UserId, clock.UtcNow);
        else if (c.Step == OrderStep.MarkReady) o.Value.MarkReady(currentUser.UserId, clock.UtcNow);
        else return Error.Validation("Order.Step", "The step is not valid.");

        await orders.UpdateAsync(o.Value, loaded, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, o.Value, rules, clock, ct);
        return o.Value.Status;
    }
}

/// <summary>The packed order leaves with a driver who has started a delivery run at the branch.</summary>
[RequiresPermission(Permissions.OnlineOrders)]
public sealed record DispatchOnlineOrderCommand(long OrderId, int DriverId) : ICommand<Unit>;

internal sealed class DispatchOnlineOrderHandler(IOnlineOrderRepository orders, IShiftRepository shifts, IMessagingRepository messaging,
    ICurrentUser currentUser, IClock clock, BusinessRules rules) : IRequestHandler<DispatchOnlineOrderCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(DispatchOnlineOrderCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;
        if (await shifts.GetOpenAsync(o.Value.BranchId!.Value, c.DriverId, ct) is null)
            return Error.Conflict("Driver.NotOnRun", "This driver has not started a delivery run at the branch.");

        var loaded = o.Value.History.Count;
        o.Value.Dispatch(c.DriverId, currentUser.UserId, clock.UtcNow);
        await orders.UpdateAsync(o.Value, loaded, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, o.Value, rules, clock, ct);
        return Unit.Value;
    }
}

/// <summary>
/// The patient collects a pickup order at the counter: the receipt is made on the cashier's shift. What
/// was paid online is already settled; otherwise the cashier takes the payment as for any sale.
/// </summary>
[RequiresPermission(Permissions.PosSell)]
public sealed record CompletePickupCommand(long OrderId, IReadOnlyList<Sales.PaymentRequest>? Payments) : ICommand<long>;

internal sealed class CompletePickupHandler(IOnlineOrderRepository orders, IShiftRepository shifts, IItemRepository items, ISaleRepository sales,
    IEtaDocumentRepository etaDocuments, IMessagingRepository messaging, ICurrentUser currentUser, IClock clock, BusinessRules rules)
    : IRequestHandler<CompletePickupCommand, long>
{
    public async Task<Result<long>> HandleAsync(CompletePickupCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;
        var order = o.Value;
        if (order.Fulfilment != Fulfilment.Pickup) return Error.Conflict("Order.NotPickup", "This order is delivered by a driver.");

        var shift = await shifts.GetOpenAsync(order.BranchId!.Value, currentUser.UserId, ct);
        if (shift is null) return Errors.ShiftNotOpen;

        var tendered = order.PaymentStatus == OrderPaymentStatus.Paid
            ? [new TenderedPayment(PaymentMethod.OnlinePayment, order.ItemsTotal, order.PaymentReference)]
            : (c.Payments ?? []).Select(p => new TenderedPayment(p.Method, p.Amount, p.Reference)).ToList();
        if (tendered.Any(p => p.Method is PaymentMethod.InsuranceCredit or PaymentMethod.LoyaltyPoints or PaymentMethod.OnlinePayment)
            && order.PaymentStatus != OrderPaymentStatus.Paid)
            return Error.Validation("Order.Payment", "Take cash, card or a wallet payment for this order.");

        var sale = await OrderSales.CreateAsync(order, shift, currentUser.UserId, tendered, items, sales, etaDocuments, clock, rules, ct);
        if (sale.IsFailure) return sale.Error;

        var loaded = order.History.Count;
        order.Deliver(sale.Value.Id, order.AmountToCollect, null, currentUser.UserId, clock.UtcNow);
        await orders.UpdateAsync(order, loaded, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, order, rules, clock, ct);
        return sale.Value.Id;
    }
}

#endregion

#region Commands: cancel and refund (BR-ONL-2, BR-ONL-3)

[RequiresPermission(Permissions.OnlineOrders)]
public sealed record CancelOnlineOrderCommand(long OrderId, string Reason) : ICommand<OrderPaymentStatus>;

internal sealed class CancelOnlineOrderHandler(IOnlineOrderRepository orders, IOnlinePaymentGateway payments, IMessagingRepository messaging,
    ICurrentUser currentUser, IAuditTrail audit, IClock clock, BusinessRules rules) : IRequestHandler<CancelOnlineOrderCommand, OrderPaymentStatus>
{
    public async Task<Result<OrderPaymentStatus>> HandleAsync(CancelOnlineOrderCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;
        var order = o.Value;

        var loaded = order.History.Count;
        var released = order.Cancel(c.Reason, currentUser.UserId, clock.UtcNow);
        if (!await OrderStock.ReleaseAsync(orders, order, released, currentUser.UserId, ct)) return Errors.StockChanged;

        // BR-ONL-2: back to the card or wallet that paid. Without a provider the refund waits for the accountant.
        if (order.PaymentStatus == OrderPaymentStatus.RefundPending)
        {
            var refund = await payments.RefundAsync(order.TenantId, order.PaymentReference!, order.Total, ct);
            if (refund.Outcome == RefundOutcome.Refunded) order.MarkRefunded(refund.Reference ?? order.PaymentReference!, clock.UtcNow);
        }

        await orders.UpdateAsync(order, loaded, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, order, rules, clock, ct);
        await audit.RecordAsync("Online", "OrderCancelled", order.Id, newValue: order.PaymentStatus.ToString(), reason: order.CancelReason,
            branchId: order.BranchId, ct: ct);
        return order.PaymentStatus;
    }
}

/// <summary>BR-ONL-2: a refund made by hand (no provider connected, or the provider failed).</summary>
[RequiresPermission(Permissions.OnlineRefunds)]
public sealed record RecordOrderRefundCommand(long OrderId, string Reference) : ICommand<Unit>;

internal sealed class RecordOrderRefundHandler(IOnlineOrderRepository orders, ICurrentUser currentUser, IAuditTrail audit, IClock clock)
    : IRequestHandler<RecordOrderRefundCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RecordOrderRefundCommand c, CancellationToken ct)
    {
        var o = await OrderAccess.LoadAsync(orders, currentUser, c.OrderId, ct);
        if (o.IsFailure) return o.Error;

        var loaded = o.Value.History.Count;
        o.Value.MarkRefunded(c.Reference, clock.UtcNow);
        await orders.UpdateAsync(o.Value, loaded, ct);
        await audit.RecordAsync("Online", "OrderRefunded", o.Value.Id, newValue: $"{o.Value.Total:0.00} EGP, {c.Reference}", ct: ct);
        return Unit.Value;
    }
}

#endregion

#region Delivery zones (ONL-06)

[RequiresPermission(Permissions.DeliveryZones)]
public sealed record SaveDeliveryZoneCommand(int? ZoneId, int BranchId, string Name, IReadOnlyList<string> Areas, decimal Fee, decimal MinOrder,
    int EtaMinutes, bool IsActive = true) : ICommand<int>;

internal sealed class SaveDeliveryZoneHandler(IDeliveryZoneRepository zones, ICurrentUser currentUser, IAuditTrail audit)
    : IRequestHandler<SaveDeliveryZoneCommand, int>
{
    public async Task<Result<int>> HandleAsync(SaveDeliveryZoneCommand c, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(c.BranchId)) return Errors.BranchNotAllowed;

        if (c.ZoneId is { } id)
        {
            var zone = await zones.GetByIdAsync(id, ct);
            if (zone is null || zone.BranchId != c.BranchId) return Errors.NotFound("DeliveryZone", id);
            zone.Update(c.Name, c.Areas ?? [], c.Fee, c.MinOrder, c.EtaMinutes, c.IsActive);
            await zones.UpdateAsync(zone, ct);
            await audit.RecordAsync("Online", "ZoneChanged", zone.Id, newValue: $"{zone.Fee:0.00} EGP, min {zone.MinOrder:0.00}, {zone.EtaMinutes} min",
                branchId: zone.BranchId, ct: ct);
            return zone.Id;
        }

        var created = DeliveryZone.Create(currentUser.TenantId, c.BranchId, c.Name, c.Areas ?? [], c.Fee, c.MinOrder, c.EtaMinutes);
        return await zones.AddAsync(created, ct);
    }
}

[RequiresPermission(Permissions.OnlineOrders)]
public sealed record GetDeliveryZonesQuery(int? BranchId = null) : IQuery<IReadOnlyList<DeliveryZoneDto>>;

internal sealed class GetDeliveryZonesHandler(IDeliveryZoneRepository zones, ICurrentUser currentUser)
    : IRequestHandler<GetDeliveryZonesQuery, IReadOnlyList<DeliveryZoneDto>>
{
    public async Task<Result<IReadOnlyList<DeliveryZoneDto>>> HandleAsync(GetDeliveryZonesQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<DeliveryZoneDto>>.Success((await zones.GetAllAsync(q.BranchId, ct))
            .Where(z => currentUser.CanAccessBranch(z.BranchId))
            .Select(z => new DeliveryZoneDto
            {
                Id = z.Id, BranchId = z.BranchId, Name = z.Name, Areas = z.Areas, Fee = z.Fee, MinOrder = z.MinOrder, EtaMinutes = z.EtaMinutes,
                IsActive = z.IsActive
            })
            .ToList());
}

#endregion
