using System.Globalization;
using System.Security.Cryptography;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Online;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Online;

// Pieces shared by the patient-side and staff-side use cases of BRD 8.12. They work with an explicit
// tenant (from the request or the order), because the patient, WhatsApp and Paymob have no login.

#region Pricing

internal static class OrderPricing
{
    /// <summary>Prices lines at the branch's price (MBR-02), like the counter would.</summary>
    public static Result<IReadOnlyList<OrderLine>> Price(IReadOnlyList<OrderLineRequest>? requests, IReadOnlyList<Item> items,
        IReadOnlyList<BranchItemSetting> settings, BusinessRules rules)
    {
        if (requests is null || requests.Count == 0) return Result<IReadOnlyList<OrderLine>>.Success([]);
        if (requests.Any(r => r.Quantity <= 0 || !Enum.IsDefined(r.Unit)))
            return Error.Validation("Order.Lines", "Every line needs a unit and a quantity above zero.");

        var byId = items.Where(i => i.IsActive).ToDictionary(i => i.Id);
        var bySetting = settings.ToDictionary(s => s.ItemId);
        var lines = new List<OrderLine>();
        foreach (var (r, index) in requests.Select((r, i) => (r, i)))
        {
            if (!byId.TryGetValue(r.ItemId, out var item)) return Errors.NotFound("Item", r.ItemId);
            if (bySetting.GetValueOrDefault(item.Id)?.IsHidden == true)
                return Error.Conflict("Item.NotSoldHere", $"{item.DisplayName} is not sold in this branch.");

            var unitPrice = item.PriceFor(r.Unit, rules.Pos.UnitPriceRounding, bySetting.GetValueOrDefault(item.Id)?.SellingPrice);
            lines.Add(new OrderLine(index + 1, item.Id, item.DisplayName, r.Unit, r.Quantity, item.ToBaseUnits(r.Quantity, r.Unit), unitPrice,
                Money.Round(unitPrice * r.Quantity), item.IsRxOnly));
        }
        return lines;
    }
}

#endregion

#region Stock reservation (BR-ONL-3)

internal static class OrderStock
{
    /// <summary>
    /// Reserves the lines' stock First-Expiry-First-Out and confirms the order. The stock leaves the
    /// batches now; the delivery turns the reservation into the sale.
    /// </summary>
    public static async Task<Result<Unit>> ConfirmAsync(IOnlineOrderRepository orders, OnlineOrder order, int userId, IClock clock,
        CancellationToken ct)
    {
        // Everything is checked before any stock moves; the order changes only once the stock is set aside.
        if (order.WhyNotConfirmable() is { } reason) return Error.Conflict("Order.NotConfirmable", reason);
        var branchId = order.BranchId!.Value;
        var batches = await orders.GetBatchesAsync(order.TenantId, branchId, order.Lines.Select(l => l.ItemId).Distinct(), ct);

        var reservations = new List<OrderReservation>();
        foreach (var line in order.Lines)
        {
            var allocation = FefoAllocator.Allocate(batches.Where(b => b.ItemId == line.ItemId), line.BaseUnits, clock.Today);
            if (allocation.IsFailure)
                return Error.Conflict("Order.NoStock", $"Not enough sellable stock of {line.ItemName} in this branch.");
            foreach (var part in allocation.Value)
            {
                batches.First(b => b.Id == part.BatchId).Take(part.Quantity);
                reservations.Add(new OrderReservation(line.LineNumber, part.BatchId, part.Quantity, part.UnitCost));
            }
        }

        var moved = await orders.ApplyStockMovementsAsync(order.TenantId, userId, branchId,
            reservations.Select(r => new StockMovement(r.BatchId, -r.Quantity, MovementType.OrderReservation, "OnlineOrder", order.Id)), ct);
        if (!moved) return Errors.StockChanged;

        order.Confirm(reservations, userId, clock.UtcNow);
        return Unit.Value;
    }

    /// <summary>Puts a cancelled order's reservation back into its batches.</summary>
    public static Task<bool> ReleaseAsync(IOnlineOrderRepository orders, OnlineOrder order, IReadOnlyList<OrderReservation> released, int userId,
        CancellationToken ct) =>
        released.Count == 0 || order.BranchId is null
            ? Task.FromResult(true)
            : orders.ApplyStockMovementsAsync(order.TenantId, userId, order.BranchId.Value,
                released.Select(r => new StockMovement(r.BatchId, r.Quantity, MovementType.OrderRelease, "OnlineOrder", order.Id)), ct);
}

#endregion

#region Routing (ONL-05)

internal static class OrderRouting
{
    /// <summary>The zone that covers the area, preferring branches that have every line in stock.</summary>
    public static async Task<DeliveryZone?> ChooseAsync(IOnlineOrderRepository orders, int tenantId, string? area,
        IReadOnlyList<OrderLine> lines, IClock clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(area)) return null;
        var zones = (await orders.GetActiveZonesAsync(tenantId, ct)).Where(z => z.Covers(area)).ToList();
        if (zones.Count <= 1 || lines.Count == 0) return zones.FirstOrDefault();

        var hasStock = new Dictionary<int, bool>();
        foreach (var branchId in zones.Select(z => z.BranchId).Distinct())
        {
            var batches = await orders.GetBatchesAsync(tenantId, branchId, lines.Select(l => l.ItemId).Distinct(), ct);
            hasStock[branchId] = lines.GroupBy(l => l.ItemId).All(g =>
                batches.Where(b => b.ItemId == g.Key && b.IsSellable(clock.Today)).Sum(b => b.Quantity) >= g.Sum(l => l.BaseUnits));
        }
        return OrderRouter.Choose(zones, area, branchId => hasStock[branchId]);
    }
}

#endregion

#region Customer notifications (ONL-09)

/// <summary>Queues a WhatsApp message to the customer at each status change, with the tracking link.</summary>
internal static class OrderNotifier
{
    public static async Task NotifyAsync(IOnlineOrderRepository orders, IMessagingRepository messaging, OnlineOrder order, BusinessRules rules,
        IClock clock, CancellationToken ct)
    {
        var contact = await orders.GetCustomerContactAsync(order.TenantId, order.PatientId, ct);
        if (contact is null || contact.IsAnonymised || string.IsNullOrWhiteSpace(contact.Mobile)) return;

        var body = TextFor(order, TrackingLink(order, rules));
        if (body is null) return;
        await messaging.AddMessagesAsync([OutboundMessage.Queue(order.TenantId, order.PatientId, MessageChannel.WhatsApp, contact.Mobile,
            body, MessagePurpose.OrderUpdate, order.Id, clock.UtcNow)], ct);
    }

    public static string TrackingLink(OnlineOrder order, BusinessRules rules) =>
        string.Format(CultureInfo.InvariantCulture, rules.Online.TrackingLinkTemplate, order.TrackingToken);

    private static string? TextFor(OnlineOrder o, string link)
    {
        var total = o.Total.ToString("0.00", CultureInfo.InvariantCulture);
        return o.Status switch
        {
            OrderStatus.New => $"استلمنا طلبك رقم {o.Id}، وهنراجعه ونرد عليك حالًا. تابع الطلب من هنا: {link}",
            OrderStatus.Quoted when o.PaymentMethod == OrderPaymentMethod.Online && o.PaymentLink is not null =>
                $"طلبك رقم {o.Id} جاهز بإجمالي {total} جنيه. ادفع من هنا عشان نبدأ التجهيز: {o.PaymentLink}",
            OrderStatus.Quoted => $"طلبك رقم {o.Id} جاهز بإجمالي {total} جنيه. رد بـ \"تمام\" للتأكيد. التفاصيل: {link}",
            OrderStatus.Confirmed => $"تم تأكيد طلبك رقم {o.Id} وبنجهزه دلوقتي.",
            OrderStatus.Ready when o.Fulfilment == Fulfilment.Pickup => $"طلبك رقم {o.Id} جاهز للاستلام من الفرع.",
            OrderStatus.OutForDelivery =>
                $"طلبك رقم {o.Id} خرج مع المندوب" + (o.EtaMinutes is { } eta ? $" ويوصلك خلال حوالي {eta} دقيقة." : ".")
                + (o.AmountToCollect > 0 ? $" المطلوب عند الاستلام {total} جنيه." : string.Empty),
            OrderStatus.Delivered => $"تم توصيل طلبك رقم {o.Id}. يسعدنا تقييمك للخدمة من هنا: {link}",
            OrderStatus.Cancelled => $"تم إلغاء طلبك رقم {o.Id}: {o.CancelReason}"
                + (o.PaymentStatus is OrderPaymentStatus.RefundPending or OrderPaymentStatus.Refunded ? " وهيرجعلك المبلغ على نفس وسيلة الدفع." : string.Empty),
            _ => null
        };
    }
}

#endregion

#region Images and tokens

internal static class OrderFiles
{
    public static async Task<Result<IReadOnlyList<string>>> SaveImagesAsync(IPrescriptionImageStore store, int tenantId,
        IReadOnlyList<UploadedImage>? images, BusinessRules rules, CancellationToken ct)
    {
        images ??= [];
        if (images.Count > rules.Online.MaxRxImages)
            return Error.Validation("Order.Images", $"Send at most {rules.Online.MaxRxImages} images.");
        foreach (var image in images)
            if (DocumentChecks.Validate(image.Content, image.ContentType, rules) is { } error) return error;

        var keys = new List<string>();
        foreach (var image in images) keys.Add(await store.SaveAsync(tenantId, image.Content, ct));
        return keys;
    }

    /// <summary>US-ONL-2: 128 random bits, so a tracking link cannot be guessed.</summary>
    public static string NewTrackingToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

#endregion
