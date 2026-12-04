using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Online;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Online;

// USE CASES (BRD 8.12) on the patient's side: the app or web shop (ONL-01, ONL-11), WhatsApp
// (ONL-03, US-ONL-1), tracking (US-ONL-2), ratings (ONL-10) and the online payment (AC-ONL-1).
// None of them has a logged-in user: the tenant comes with the request (the shop's or WhatsApp
// number's pharmacy) or from the order's tracking token.

#region Catalogue and delivery options (ONL-01, ONL-06, ONL-11)

/// <summary>ONL-11: the public catalogue lists active over-the-counter items only.</summary>
[NoUserRequired]
public sealed record GetCatalogueQuery(int TenantId, string? Term, int? BranchId) : IQuery<IReadOnlyList<CatalogueItem>>;

internal sealed class GetCatalogueHandler(IOnlineOrderRepository orders) : IRequestHandler<GetCatalogueQuery, IReadOnlyList<CatalogueItem>>
{
    public async Task<Result<IReadOnlyList<CatalogueItem>>> HandleAsync(GetCatalogueQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<CatalogueItem>>.Success(await orders.GetCatalogueAsync(q.TenantId, q.Term?.Trim(), q.BranchId, ct));
}

/// <summary>ONL-06: before checkout, what delivery to an area costs and how long it takes.</summary>
[NoUserRequired]
public sealed record GetDeliveryOptionsQuery(int TenantId, string Area) : IQuery<IReadOnlyList<DeliveryOptionDto>>;

internal sealed class GetDeliveryOptionsHandler(IOnlineOrderRepository orders) : IRequestHandler<GetDeliveryOptionsQuery, IReadOnlyList<DeliveryOptionDto>>
{
    public async Task<Result<IReadOnlyList<DeliveryOptionDto>>> HandleAsync(GetDeliveryOptionsQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<DeliveryOptionDto>>.Success((await orders.GetActiveZonesAsync(q.TenantId, ct))
            .Where(z => z.Covers(q.Area))
            .OrderBy(z => z.EtaMinutes)
            .Select(z => new DeliveryOptionDto(z.BranchId, z.Id, z.Name, z.Fee, z.MinOrder, z.EtaMinutes))
            .ToList());
}

#endregion

#region Command: place an order from the app or web shop (ONL-01, ONL-05)

/// <param name="BranchId">The branch for a pickup; a delivery is routed by its area (ONL-05).</param>
/// <param name="RxImages">Prescription photos: prescription medicines are ordered this way only (ONL-11).</param>
[NoUserRequired]
public sealed record PlaceOnlineOrderCommand(int TenantId, OrderChannel Channel, string Mobile, string? Name, Fulfilment Fulfilment,
    int? BranchId, string? Area, string? Address, OrderPaymentMethod Payment, IReadOnlyList<OrderLineRequest>? Lines,
    IReadOnlyList<UploadedImage>? RxImages, string? Note) : ICommand<OrderPlacedDto>;

internal sealed class PlaceOnlineOrderHandler(IOnlineOrderRepository orders, IMessagingRepository messaging, IPrescriptionImageStore store,
    IAuditTrail audit, IClock clock, BusinessRules rules, Integrations.INotifier notifier, Integrations.IWebhookPublisher webhooks)
    : IRequestHandler<PlaceOnlineOrderCommand, OrderPlacedDto>
{
    public async Task<Result<OrderPlacedDto>> HandleAsync(PlaceOnlineOrderCommand c, CancellationToken ct)
    {
        if (c.Channel is not (OrderChannel.App or OrderChannel.Web or OrderChannel.Phone))
            return Error.Validation("Order.Channel", "WhatsApp orders arrive through the WhatsApp webhook.");
        var mobile = Patient.NormaliseMobile(c.Mobile) ?? throw new DomainException("The mobile number is required.");

        // ONL-11: the catalogue cannot add prescription or controlled medicines.
        var items = await orders.GetItemsAsync(c.TenantId, (c.Lines ?? []).Select(l => l.ItemId).Distinct(), ct);
        if (items.Any(i => i.RequiresPharmacist))
            return Error.Validation("Order.RxItem", "Prescription medicines are ordered by sending the prescription photo.");

        // ONL-05: the branch is the one that covers the area and has the items; then its own prices.
        var draft = OrderPricing.Price(c.Lines, items, [], rules);
        if (draft.IsFailure) return draft.Error;

        int branchId;
        DeliveryZone? zone = null;
        if (c.Fulfilment == Fulfilment.Delivery)
        {
            zone = await OrderRouting.ChooseAsync(orders, c.TenantId, c.Area, draft.Value, clock, ct);
            if (zone is null) return Error.Conflict("Order.NoDelivery", $"The pharmacy does not deliver to {c.Area} yet.");
            branchId = zone.BranchId;
        }
        else if (c.BranchId is { } pickupBranch) branchId = pickupBranch;
        else return Error.Validation("Order.Branch", "Choose the branch to collect the order from.");

        var lines = OrderPricing.Price(c.Lines, items, await orders.GetBranchSettingsAsync(c.TenantId, branchId, items.Select(i => i.Id), ct), rules);
        if (lines.IsFailure) return lines.Error;

        var images = await OrderFiles.SaveImagesAsync(store, c.TenantId, c.RxImages, rules, ct);
        if (images.IsFailure) return images.Error;

        var patientId = await orders.GetOrCreateCustomerAsync(c.TenantId, mobile, c.Name?.Trim(), ct);
        var order = OnlineOrder.Place(c.TenantId, c.Channel, patientId, c.Fulfilment, c.Area, c.Address, c.Payment, lines.Value, images.Value,
            c.Note, OrderFiles.NewTrackingToken(), clock.UtcNow);
        order.AssignTo(branchId, zone, c.Fulfilment, c.Area, c.Address);
        if (zone is not null && order.ItemsTotal > 0 && order.ItemsTotal < zone.MinOrder)
            return Error.Validation("Order.Minimum", $"The minimum order for delivery to {c.Area} is {zone.MinOrder:0.00} EGP.");

        await orders.AddAsync(order, ct);
        if (c.Fulfilment == Fulfilment.Delivery) await orders.AddCustomerAddressAsync(c.TenantId, patientId, order.Area!, order.Address!, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, order, rules, clock, ct);
        await audit.RecordForAsync(c.TenantId, null, "Online", "OrderPlaced", order.Id, $"{c.Channel}, {order.ItemsTotal:0.00} EGP", ct);
        await NewOrderEvents.RaiseAsync(order, notifier, webhooks, ct);

        return new OrderPlacedDto(order.Id, order.TrackingToken, OrderNotifier.TrackingLink(order, rules), order.Status, order.BranchId,
            order.ItemsTotal, order.DeliveryFee);
    }
}

#endregion

#region Command: a WhatsApp message arrives (ONL-03, US-ONL-1)

/// <summary>
/// Called by the WhatsApp Business webhook. A message or photo joins the customer's order that is
/// still being priced, or opens a new one in the inbox (unassigned until staff route it).
/// </summary>
[NoUserRequired]
public sealed record ReceiveWhatsAppMessageCommand(int TenantId, string From, string? Name, string? Text, UploadedImage? Image) : ICommand<long>;

internal sealed class ReceiveWhatsAppMessageHandler(IOnlineOrderRepository orders, IMessagingRepository messaging, IPrescriptionImageStore store,
    IClock clock, BusinessRules rules, Integrations.INotifier notifier, Integrations.IWebhookPublisher webhooks)
    : IRequestHandler<ReceiveWhatsAppMessageCommand, long>
{
    public async Task<Result<long>> HandleAsync(ReceiveWhatsAppMessageCommand c, CancellationToken ct)
    {
        var mobile = Patient.NormaliseMobile(c.From) ?? throw new DomainException("The sender's number is missing.");
        if (string.IsNullOrWhiteSpace(c.Text) && c.Image is null) return Error.Validation("WhatsApp.Empty", "The message is empty.");

        var images = await OrderFiles.SaveImagesAsync(store, c.TenantId, c.Image is null ? [] : [c.Image], rules, ct);
        if (images.IsFailure) return images.Error;

        var patientId = await orders.GetOrCreateCustomerAsync(c.TenantId, mobile, c.Name?.Trim(), ct);
        var open = await orders.GetOpenWhatsAppOrderAsync(c.TenantId, patientId, ct);
        if (open is not null)
        {
            var loaded = open.History.Count;
            open.AddCustomerMessage(c.Text, images.Value.FirstOrDefault());
            await orders.UpdateAsync(open, loaded, ct);
            return open.Id;
        }

        var order = OnlineOrder.Place(c.TenantId, OrderChannel.WhatsApp, patientId, Fulfilment.Delivery, null, null, OrderPaymentMethod.CashOnDelivery,
            [], images.Value, c.Text, OrderFiles.NewTrackingToken(), clock.UtcNow);
        await orders.AddAsync(order, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, order, rules, clock, ct);
        await NewOrderEvents.RaiseAsync(order, notifier, webhooks, ct);
        return order.Id;
    }
}

#endregion

#region Tracking and rating (US-ONL-2, ONL-10)

[NoUserRequired]
public sealed record TrackOrderQuery(string Token) : IQuery<OrderTrackingDto>;

internal sealed class TrackOrderHandler(IOnlineOrderRepository orders) : IRequestHandler<TrackOrderQuery, OrderTrackingDto>
{
    public async Task<Result<OrderTrackingDto>> HandleAsync(TrackOrderQuery q, CancellationToken ct)
    {
        var o = string.IsNullOrWhiteSpace(q.Token) ? null : await orders.GetByTrackingTokenAsync(q.Token.Trim(), ct);
        if (o is null) return Errors.NotFound("Order", q.Token ?? string.Empty);

        return new OrderTrackingDto(o.Id, o.Status, o.Fulfilment, o.Lines.Count, o.ItemsTotal, o.DeliveryFee, o.Total, o.PaymentMethod,
            o.PaymentStatus, o.Status == OrderStatus.Quoted ? o.PaymentLink : null, o.EtaMinutes,
            o.History.GroupBy(h => h.Status).Select(g => new TrackingStepDto(g.Key, g.Last().AtUtc)).ToList(),
            o.Status == OrderStatus.Delivered && o.Rating is null);
    }
}

[NoUserRequired]
public sealed record RateOrderCommand(string Token, int Stars, string? Feedback) : ICommand<Unit>;

internal sealed class RateOrderHandler(IOnlineOrderRepository orders) : IRequestHandler<RateOrderCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RateOrderCommand c, CancellationToken ct)
    {
        var order = string.IsNullOrWhiteSpace(c.Token) ? null : await orders.GetByTrackingTokenAsync(c.Token.Trim(), ct);
        if (order is null) return Errors.NotFound("Order", c.Token ?? string.Empty);

        order.Rate(c.Stars, c.Feedback);
        await orders.UpdateAsync(order, order.History.Count, ct);
        return Unit.Value;
    }
}

#endregion

#region Command: the online payment arrives (AC-ONL-1)

/// <summary>
/// Called by the payment provider's webhook. AC-ONL-1: a quoted order that is paid is confirmed,
/// its stock is reserved, it moves to "preparing" and the patient gets a confirmation. When the stock
/// is gone meanwhile, the order stays paid and quoted for the pharmacy to decide.
/// </summary>
[NoUserRequired]
public sealed record RecordOnlinePaymentCommand(int TenantId, long OrderId, string Reference, decimal Amount) : ICommand<OrderStatus>;

internal sealed class RecordOnlinePaymentHandler(IOnlineOrderRepository orders, IMessagingRepository messaging, IAuditTrail audit, IClock clock,
    BusinessRules rules) : IRequestHandler<RecordOnlinePaymentCommand, OrderStatus>
{
    public async Task<Result<OrderStatus>> HandleAsync(RecordOnlinePaymentCommand c, CancellationToken ct)
    {
        var order = await orders.GetForTenantAsync(c.TenantId, c.OrderId, ct);
        if (order is null) return Errors.NotFound("Order", c.OrderId);
        if (order.PaymentStatus != OrderPaymentStatus.Unpaid) return order.Status;   // the provider may call twice
        if (c.Amount != order.Total) return Error.Validation("Payment.Amount", $"The order total is {order.Total:0.00} EGP, not {c.Amount:0.00}.");

        var loaded = order.History.Count;
        order.MarkPaid(c.Reference, clock.UtcNow);

        // The confirmation is sent once, at "confirmed"; preparation starts right after, without a second message.
        if (order.Status == OrderStatus.Quoted && order.QuotedBy is { } pharmacy)
        {
            var confirmed = await OrderStock.ConfirmAsync(orders, order, pharmacy, clock, ct);
            if (confirmed.IsSuccess)
            {
                await OrderNotifier.NotifyAsync(orders, messaging, order, rules, clock, ct);
                order.StartPreparing(pharmacy, clock.UtcNow);
            }
            else await audit.RecordForAsync(c.TenantId, null, "Online", "PaidButNotReserved", order.Id, confirmed.Error.Message, ct);
        }

        await orders.UpdateAsync(order, loaded, ct);
        await audit.RecordForAsync(c.TenantId, null, "Online", "OrderPaid", order.Id, $"{c.Amount:0.00} EGP, {c.Reference}", ct);
        return order.Status;
    }
}

#endregion

#region New order: alert the branch and the customer's own systems (BRD 8.16)

internal static class NewOrderEvents
{
    /// <summary>INT-01: the pharmacists of the branch (or everyone with the inbox, while unassigned) are alerted; INT-09: webhook.</summary>
    public static async Task RaiseAsync(OnlineOrder order, Integrations.INotifier notifier, Integrations.IWebhookPublisher webhooks, CancellationToken ct)
    {
        await notifier.NotifyAsync(order.TenantId, Domain.Integrations.NotificationType.OnlineOrder, order.BranchId, $"New {order.Channel} order #{order.Id}",
            order.ItemsTotal > 0 ? $"{order.Lines.Count} item(s), {order.ItemsTotal:0.00} EGP, {order.Fulfilment}." : "A prescription or message to quote.",
            order.Id, ct: ct);
        await webhooks.PublishAsync(order.TenantId, Domain.Integrations.WebhookEvents.OnlineOrderCreated, new
        {
            orderId = order.Id, order.BranchId, channel = order.Channel.ToString(), fulfilment = order.Fulfilment.ToString(), order.ItemsTotal,
            order.DeliveryFee, placedAtUtc = order.CreatedAtUtc
        }, ct);
    }
}

#endregion
