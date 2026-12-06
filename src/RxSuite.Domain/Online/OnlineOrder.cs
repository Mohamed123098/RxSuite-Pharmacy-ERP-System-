using RxSuite.Domain.Catalog;
using RxSuite.Domain.Common;

namespace RxSuite.Domain.Online;

// BRD 8.12 "Online orders and delivery". The online order (key data "Online order") from any
// channel, through the inbox statuses of ONL-04, with:
//   BR-ONL-1  Rx-only items reviewed by a pharmacist before confirmation
//   BR-ONL-2  online payments refunded when the order is cancelled
//   BR-ONL-3  stock reserved at confirmation, released on cancellation
//   ONL-11    Rx-only items only through a prescription image and the pharmacist's quote

#region Enums and parts

public enum OrderChannel : byte { App = 1, Web = 2, WhatsApp = 3, Phone = 4 }
public enum Fulfilment : byte { Delivery = 1, Pickup = 2 }

/// <summary>ONL-04 statuses.</summary>
public enum OrderStatus : byte
{
    New = 1, Quoted = 2, Confirmed = 3, Preparing = 4, Ready = 5, OutForDelivery = 6, Delivered = 7, Cancelled = 8
}

public enum OrderPaymentMethod : byte { CashOnDelivery = 1, Online = 2 }
public enum OrderPaymentStatus : byte { Unpaid = 1, Paid = 2, RefundPending = 3, Refunded = 4 }

/// <summary>One priced line, as quoted. BaseUnits is the quantity in the smallest unit (for stock).</summary>
public sealed record OrderLine(int LineNumber, int ItemId, string ItemName, UnitType Unit, int Quantity, int BaseUnits,
    decimal UnitPrice, decimal LineTotal, bool IsRxOnly);

/// <summary>BR-ONL-3: stock set aside for a line, from one batch.</summary>
public sealed record OrderReservation(int LineNumber, int BatchId, int Quantity, decimal UnitCost);

/// <summary>Key data "status history": who moved the order, when, and why.</summary>
public sealed record OrderStatusChange(OrderStatus Status, DateTime AtUtc, int? ByUserId, string? Note);

#endregion

/// <summary>AGGREGATE ROOT. An order from the app, the web shop, WhatsApp or the phone.</summary>
public sealed class OnlineOrder : TenantEntity<long>
{
    #region State

    private readonly List<OrderLine> _lines = [];
    private readonly List<string> _rxImageKeys = [];
    private readonly List<OrderReservation> _reservations = [];
    private readonly List<OrderStatusChange> _history = [];

    public OrderChannel Channel { get; private set; }
    public int PatientId { get; private set; }

    /// <summary>Null for a WhatsApp message whose area is not known yet: the order waits unassigned.</summary>
    public int? BranchId { get; private set; }
    public Fulfilment Fulfilment { get; private set; }
    public string? Area { get; private set; }
    public string? Address { get; private set; }
    public int? ZoneId { get; private set; }
    public decimal DeliveryFee { get; private set; }
    public decimal MinOrder { get; private set; }
    public int? EtaMinutes { get; private set; }

    public OrderPaymentMethod PaymentMethod { get; private set; }
    public OrderPaymentStatus PaymentStatus { get; private set; }
    public string? PaymentReference { get; private set; }
    public string? PaymentLink { get; private set; }

    public OrderStatus Status { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime StatusChangedAtUtc { get; private set; }
    public string? CustomerNote { get; private set; }
    public string? CancelReason { get; private set; }

    /// <summary>The user who priced the order; for Rx-only items, the reviewing pharmacist (BR-ONL-1).</summary>
    public int? QuotedBy { get; private set; }
    public bool PharmacistReviewed { get; private set; }

    public int? DriverId { get; private set; }
    public long? SaleId { get; private set; }
    public decimal? CashCollected { get; private set; }
    public string? ProofImageKey { get; private set; }
    public DateTime? DeliveredAtUtc { get; private set; }
    public int? Rating { get; private set; }
    public string? Feedback { get; private set; }

    /// <summary>US-ONL-2: the secret in the patient's tracking link.</summary>
    public string TrackingToken { get; private set; } = string.Empty;

    public IReadOnlyList<OrderLine> Lines => _lines;
    public IReadOnlyList<string> RxImageKeys => _rxImageKeys;
    public IReadOnlyList<OrderReservation> Reservations => _reservations;
    public IReadOnlyList<OrderStatusChange> History => _history;

    public decimal ItemsTotal => _lines.Sum(l => l.LineTotal);
    public decimal Total => ItemsTotal + DeliveryFee;
    public bool HasRxItems => _lines.Any(l => l.IsRxOnly);

    /// <summary>Cash the driver collects at the door.</summary>
    public decimal AmountToCollect => PaymentMethod == OrderPaymentMethod.CashOnDelivery ? Total : 0;

    private OnlineOrder() { }

    #endregion

    #region Placing (ONL-01, ONL-03)

    /// <summary>
    /// A new order. Lines from the public catalogue are over-the-counter only (ONL-11); a prescription is
    /// sent as images and priced by the pharmacist. A WhatsApp message may have only text or an image.
    /// </summary>
    public static OnlineOrder Place(int tenantId, OrderChannel channel, int patientId, Fulfilment fulfilment, string? area, string? address,
        OrderPaymentMethod payment, IEnumerable<OrderLine> lines, IEnumerable<string> rxImageKeys, string? note, string trackingToken,
        DateTime nowUtc)
    {
        if (!Enum.IsDefined(channel) || !Enum.IsDefined(fulfilment) || !Enum.IsDefined(payment))
            throw new DomainException("The channel, delivery choice or payment method is not valid.");

        var order = new OnlineOrder
        {
            TenantId = tenantId, Channel = channel, PatientId = patientId, Fulfilment = fulfilment, Area = Clean(area),
            Address = Clean(address), PaymentMethod = payment, PaymentStatus = OrderPaymentStatus.Unpaid, CustomerNote = Clean(note),
            TrackingToken = trackingToken, CreatedAtUtc = nowUtc
        };

        var lineList = lines.ToList();
        if (lineList.Any(l => l.IsRxOnly))
            throw new DomainException("Prescription medicines are ordered by sending the prescription, not from the catalogue.");
        order._lines.AddRange(lineList);
        order._rxImageKeys.AddRange(rxImageKeys);

        if (order._lines.Count == 0 && order._rxImageKeys.Count == 0 && order.CustomerNote is null)
            throw new DomainException("An order needs items, a prescription image or a message.");
        if (fulfilment == Fulfilment.Delivery && channel != OrderChannel.WhatsApp && (order.Area is null || order.Address is null))
            throw new DomainException("A delivery needs the area and the address.");

        order.MoveTo(OrderStatus.New, nowUtc, null, null);
        return order;
    }

    /// <summary>ONL-03: another WhatsApp message or image for an order that is still being priced.</summary>
    public void AddCustomerMessage(string? text, string? imageKey)
    {
        if (Status is not (OrderStatus.New or OrderStatus.Quoted)) throw new DomainException("This order is already confirmed.");
        if (Clean(text) is { } message) CustomerNote = CustomerNote is null ? message : $"{CustomerNote}\n{message}";
        if (imageKey is not null) _rxImageKeys.Add(imageKey);
    }

    #endregion

    #region Routing (ONL-05, ONL-06)

    /// <summary>The branch that serves the order, with the zone's fee, minimum and time. Not after confirmation: the stock is held there.</summary>
    public void AssignTo(int branchId, DeliveryZone? zone, Fulfilment fulfilment, string? area, string? address)
    {
        if (Status is not (OrderStatus.New or OrderStatus.Quoted))
            throw new DomainException("A confirmed order stays with its branch: its stock is reserved there.");
        if (fulfilment == Fulfilment.Delivery && (zone is null || zone.BranchId != branchId || !zone.Covers(area)))
            throw new DomainException("This branch does not deliver to that area.");
        if (fulfilment == Fulfilment.Delivery && Clean(address) is null) throw new DomainException("A delivery needs the address.");

        BranchId = branchId;
        Fulfilment = fulfilment;
        Area = Clean(area);
        Address = Clean(address);
        ZoneId = fulfilment == Fulfilment.Delivery ? zone!.Id : null;
        DeliveryFee = fulfilment == Fulfilment.Delivery ? zone!.Fee : 0;
        MinOrder = fulfilment == Fulfilment.Delivery ? zone!.MinOrder : 0;
        EtaMinutes = fulfilment == Fulfilment.Delivery ? zone!.EtaMinutes : null;

        // Prices depend on the branch, so a quote made for another branch is withdrawn.
        if (Status == OrderStatus.Quoted) { _lines.Clear(); Status = OrderStatus.New; }
    }

    #endregion

    #region Pricing and confirmation (ONL-03, BR-ONL-1, BR-ONL-3)

    /// <summary>How the customer pays, as agreed while pricing (a WhatsApp order may choose to pay online).</summary>
    public void ChoosePayment(OrderPaymentMethod method)
    {
        if (!Enum.IsDefined(method)) throw new DomainException("The payment method is not valid.");
        if (Status is not (OrderStatus.New or OrderStatus.Quoted) || PaymentStatus != OrderPaymentStatus.Unpaid)
            throw new DomainException("The payment method is fixed once the order is confirmed or paid.");
        PaymentMethod = method;
    }

    /// <summary>
    /// The pharmacy's quote: the lines at the branch's prices. Rx-only lines need a pharmacist
    /// (BR-ONL-1) and a prescription image; controlled medicines are never sold online.
    /// </summary>
    public void Quote(IEnumerable<OrderLine> lines, Item[] items, int quotedBy, bool byPharmacist, string? paymentLink, DateTime nowUtc)
    {
        if (Status is not (OrderStatus.New or OrderStatus.Quoted)) throw new DomainException($"An order that is {Status} cannot be priced again.");
        if (BranchId is null) throw new DomainException("Assign the order to a branch first.");

        var lineList = lines.ToList();
        if (lineList.Count == 0) throw new DomainException("A quote needs at least one item.");
        if (items.Any(i => i.IsControlled)) throw new DomainException("Controlled medicines are not sold online.");
        if (lineList.Any(l => l.IsRxOnly))
        {
            if (!byPharmacist) throw new DomainException("Prescription items are priced by a pharmacist (BR-ONL-1).");
            if (_rxImageKeys.Count == 0) throw new DomainException("Prescription items need the prescription image.");
        }

        var itemsTotal = lineList.Sum(l => l.LineTotal);
        if (Fulfilment == Fulfilment.Delivery && itemsTotal < MinOrder)
            throw new DomainException($"The minimum order for delivery to {Area} is {MinOrder:0.00} EGP.");

        _lines.Clear();
        _lines.AddRange(lineList);
        QuotedBy = quotedBy;
        PharmacistReviewed = byPharmacist;
        PaymentLink = PaymentMethod == OrderPaymentMethod.Online ? paymentLink : null;
        MoveTo(OrderStatus.Quoted, nowUtc, quotedBy, $"{Total:0.00} EGP");
    }

    /// <summary>
    /// The customer accepts. Stock is reserved now (BR-ONL-3). An order from the catalogue with no
    /// prescription items can be confirmed without a quote; prescription items always need the review.
    /// </summary>
    public void Confirm(IEnumerable<OrderReservation> reservations, int? byUserId, DateTime nowUtc)
    {
        if (WhyNotConfirmable() is { } reason) throw new DomainException(reason);

        var list = reservations.ToList();
        foreach (var line in _lines)
            if (list.Where(r => r.LineNumber == line.LineNumber).Sum(r => r.Quantity) != line.BaseUnits)
                throw new DomainException($"Line {line.LineNumber}: the reserved stock does not match the quantity.");

        _reservations.Clear();
        _reservations.AddRange(list);
        MoveTo(OrderStatus.Confirmed, nowUtc, byUserId, null);
    }

    /// <summary>Null when the order can be confirmed; otherwise why not. Checked before any stock moves.</summary>
    public string? WhyNotConfirmable() =>
        Status is not (OrderStatus.New or OrderStatus.Quoted) ? $"An order that is {Status} cannot be confirmed."
        : BranchId is null ? "Assign the order to a branch first."
        : _lines.Count == 0 ? "Price the order before confirming it."
        : HasRxItems && !PharmacistReviewed ? "A pharmacist must review the prescription items first (BR-ONL-1)."
        : Fulfilment == Fulfilment.Delivery && ItemsTotal < MinOrder ? $"The minimum order for delivery to {Area} is {MinOrder:0.00} EGP."
        : null;

    /// <summary>AC-ONL-1: the online payment arrived.</summary>
    public void MarkPaid(string? reference, DateTime nowUtc)
    {
        if (PaymentMethod != OrderPaymentMethod.Online) throw new DomainException("This order is paid on delivery.");
        if (Status is OrderStatus.Cancelled) throw new DomainException("This order was cancelled.");
        if (PaymentStatus == OrderPaymentStatus.Paid) return;
        if (string.IsNullOrWhiteSpace(reference)) throw new DomainException("The payment reference is required.");

        PaymentStatus = OrderPaymentStatus.Paid;
        PaymentReference = reference.Trim();
        _history.Add(new OrderStatusChange(Status, nowUtc, null, $"Paid online, {reference.Trim()}"));
    }

    #endregion

    #region Preparation and delivery (ONL-04, ONL-07)

    public void StartPreparing(int byUserId, DateTime nowUtc) => Move(OrderStatus.Confirmed, OrderStatus.Preparing, byUserId, nowUtc);

    public void MarkReady(int byUserId, DateTime nowUtc) => Move(OrderStatus.Preparing, OrderStatus.Ready, byUserId, nowUtc);

    /// <summary>The packed order leaves with a driver. An online order leaves only once it is paid.</summary>
    public void Dispatch(int driverId, int byUserId, DateTime nowUtc)
    {
        if (Fulfilment != Fulfilment.Delivery) throw new DomainException("This order is collected at the branch.");
        if (PaymentMethod == OrderPaymentMethod.Online && PaymentStatus != OrderPaymentStatus.Paid)
            throw new DomainException("The online payment has not arrived yet.");
        Move(OrderStatus.Ready, OrderStatus.OutForDelivery, byUserId, nowUtc);
        DriverId = driverId;
    }

    /// <summary>
    /// ONL-07: delivered (or collected at the branch). The receipt is made now; cash on delivery must be
    /// collected in full. A proof photo is kept when the driver takes one.
    /// </summary>
    public void Deliver(long saleId, decimal cashCollected, string? proofImageKey, int byUserId, DateTime nowUtc)
    {
        var expected = Fulfilment == Fulfilment.Delivery ? OrderStatus.OutForDelivery : OrderStatus.Ready;
        if (Status != expected) throw new DomainException($"An order that is {Status} cannot be delivered.");
        if (Fulfilment == Fulfilment.Delivery && DriverId != byUserId) throw new DomainException("This order is assigned to another driver.");
        if (cashCollected != AmountToCollect)
            throw new DomainException($"Collect {AmountToCollect:0.00} EGP for this order.");

        SaleId = saleId;
        CashCollected = cashCollected;
        ProofImageKey = proofImageKey;
        DeliveredAtUtc = nowUtc;
        MoveTo(OrderStatus.Delivered, nowUtc, byUserId, null);
    }

    /// <summary>The customer was not there: the order goes back to the branch, still reserved.</summary>
    public void ReturnToBranch(string reason, int byUserId, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Say why the order could not be delivered.");
        if (Status != OrderStatus.OutForDelivery || DriverId != byUserId) throw new DomainException("This order is not out with you.");
        DriverId = null;
        MoveTo(OrderStatus.Ready, nowUtc, byUserId, $"Not delivered: {reason.Trim()}");
    }

    #endregion

    #region Cancellation and after-sales (BR-ONL-2, BR-ONL-3, ONL-10)

    /// <summary>
    /// Cancels the order before it leaves the branch. Returns the reservations to put back on the shelf;
    /// a paid online order waits for its refund (BR-ONL-2).
    /// </summary>
    public IReadOnlyList<OrderReservation> Cancel(string reason, int? byUserId, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("The reason for cancelling is required.");
        if (Status is OrderStatus.OutForDelivery) throw new DomainException("The order is out for delivery: bring it back to the branch first.");
        if (Status is OrderStatus.Delivered or OrderStatus.Cancelled) throw new DomainException($"An order that is {Status} cannot be cancelled.");

        var released = _reservations.ToList();
        _reservations.Clear();
        CancelReason = reason.Trim();
        if (PaymentStatus == OrderPaymentStatus.Paid) PaymentStatus = OrderPaymentStatus.RefundPending;
        MoveTo(OrderStatus.Cancelled, nowUtc, byUserId, CancelReason);
        return released;
    }

    public void MarkRefunded(string reference, DateTime nowUtc)
    {
        if (PaymentStatus != OrderPaymentStatus.RefundPending) throw new DomainException("No refund is waiting for this order.");
        if (string.IsNullOrWhiteSpace(reference)) throw new DomainException("The refund reference is required.");
        PaymentStatus = OrderPaymentStatus.Refunded;
        _history.Add(new OrderStatusChange(Status, nowUtc, null, $"Refunded, {reference.Trim()}"));
    }

    /// <summary>ONL-10: one rating, after delivery.</summary>
    public void Rate(int stars, string? feedback)
    {
        if (Status != OrderStatus.Delivered) throw new DomainException("An order is rated after it is delivered.");
        if (Rating is not null) throw new DomainException("This order was already rated.");
        if (stars is < 1 or > 5) throw new DomainException("The rating is 1 to 5 stars.");
        Rating = stars;
        var text = Clean(feedback);
        Feedback = text is { Length: > 500 } ? text[..500] : text;
    }

    #endregion

    #region Helpers

    public void Load(IEnumerable<OrderLine> lines, IEnumerable<string> images, IEnumerable<OrderReservation> reservations,
        IEnumerable<OrderStatusChange> history)
    {
        _lines.AddRange(lines);
        _rxImageKeys.AddRange(images);
        _reservations.AddRange(reservations);
        _history.AddRange(history);
    }

    /// <summary>The history entries added since the order was loaded (the repository appends them).</summary>
    public IEnumerable<OrderStatusChange> HistorySince(int loadedCount) => _history.Skip(loadedCount);

    private void Move(OrderStatus from, OrderStatus to, int byUserId, DateTime nowUtc)
    {
        if (Status != from) throw new DomainException($"An order that is {Status} cannot become {to}.");
        MoveTo(to, nowUtc, byUserId, null);
    }

    private void MoveTo(OrderStatus status, DateTime nowUtc, int? byUserId, string? note)
    {
        Status = status;
        StatusChangedAtUtc = nowUtc;
        _history.Add(new OrderStatusChange(status, nowUtc, byUserId, note));
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    #endregion
}
