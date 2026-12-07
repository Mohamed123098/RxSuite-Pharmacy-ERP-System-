using RxSuite.Domain.Catalog;
using RxSuite.Domain.Online;

namespace RxSuite.Application.Features.Online;

// Read models of BRD 8.12, as the stored procedures and the use cases return them.

#region Requests

public sealed record OrderLineRequest(int ItemId, UnitType Unit, int Quantity);

/// <summary>A file sent with an order: a prescription photo or a proof-of-delivery photo.</summary>
public sealed record UploadedImage(string ContentType, byte[] Content);

#endregion

#region Patient side (ONL-01, US-ONL-2)

/// <summary>ONL-11: what the public catalogue shows. Rx-only and controlled items are never listed.</summary>
public sealed class CatalogueItem
{
    public int ItemId { get; set; }
    public string NameEn { get; set; } = string.Empty;
    public string NameAr { get; set; } = string.Empty;
    public string? DosageForm { get; set; }
    public decimal BoxPrice { get; set; }
    public bool InStock { get; set; }
}

/// <summary>Delivery to an area: which branch, at what fee, minimum and time (ONL-06).</summary>
public sealed record DeliveryOptionDto(int BranchId, int ZoneId, string ZoneName, decimal Fee, decimal MinOrder, int EtaMinutes);

public sealed record OrderPlacedDto(long OrderId, string TrackingToken, string TrackingLink, OrderStatus Status, int? BranchId, decimal ItemsTotal,
    decimal DeliveryFee);

public sealed record TrackingStepDto(OrderStatus Status, DateTime AtUtc);

/// <summary>US-ONL-2: what the tracking page shows. No names, addresses or phone numbers.</summary>
public sealed record OrderTrackingDto(long OrderId, OrderStatus Status, Fulfilment Fulfilment, int ItemCount, decimal ItemsTotal, decimal DeliveryFee,
    decimal Total, OrderPaymentMethod PaymentMethod, OrderPaymentStatus PaymentStatus, string? PaymentLink, int? EtaMinutes,
    IReadOnlyList<TrackingStepDto> Steps, bool CanRate);

#endregion

#region Staff side (ONL-04, ONL-05)

public sealed class OrderInboxRow
{
    public long Id { get; set; }
    public OrderChannel Channel { get; set; }
    public int? BranchId { get; set; }
    public string? BranchName { get; set; }
    public int PatientId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string? Mobile { get; set; }
    public Fulfilment Fulfilment { get; set; }
    public string? Area { get; set; }
    public OrderStatus Status { get; set; }
    public OrderPaymentMethod PaymentMethod { get; set; }
    public OrderPaymentStatus PaymentStatus { get; set; }
    public decimal ItemsTotal { get; set; }
    public decimal DeliveryFee { get; set; }
    public int ImageCount { get; set; }
    public bool HasRxItems { get; set; }
    public int? EtaMinutes { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime StatusChangedAtUtc { get; set; }
}

/// <summary>ONL-04: an inbox row with its SLA timer.</summary>
public sealed record InboxItemDto(OrderInboxRow Order, int MinutesInStatus, int? SlaMinutes, bool IsLate);

public sealed record OrderLineDto(int LineNumber, int ItemId, string ItemName, UnitType Unit, int Quantity, decimal UnitPrice, decimal LineTotal,
    bool IsRxOnly);

/// <summary>Order details and quote screen.</summary>
public sealed record OnlineOrderDto(long Id, OrderChannel Channel, OrderStatus Status, int PatientId, string CustomerName, string? Mobile,
    int? BranchId, Fulfilment Fulfilment, string? Area, string? Address, decimal DeliveryFee, decimal MinOrder, int? EtaMinutes,
    OrderPaymentMethod PaymentMethod, OrderPaymentStatus PaymentStatus, string? PaymentReference, string? PaymentLink, string? CustomerNote,
    IReadOnlyList<OrderLineDto> Lines, decimal ItemsTotal, decimal Total, int ImageCount, bool PharmacistReviewed, int? DriverId,
    long? SaleId, int? Rating, string? Feedback, string? CancelReason, IReadOnlyList<OrderStatusChange> History);

public sealed record CustomerContact(string FullName, string? Mobile, bool IsAnonymised);

public sealed class DeliveryZoneDto
{
    public int Id { get; set; }
    public int BranchId { get; set; }
    public string Name { get; set; } = string.Empty;
    public IReadOnlyList<string> Areas { get; set; } = [];
    public decimal Fee { get; set; }
    public decimal MinOrder { get; set; }
    public int EtaMinutes { get; set; }
    public bool IsActive { get; set; }
}

#endregion

#region Driver side (ONL-07, ONL-08)

/// <summary>US-ONL-4: one delivery on the driver's list, with the map and call links.</summary>
public sealed class DriverOrderRow
{
    public long Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string? Mobile { get; set; }
    public string? Area { get; set; }
    public string? Address { get; set; }
    public OrderPaymentMethod PaymentMethod { get; set; }
    public decimal ItemsTotal { get; set; }
    public decimal DeliveryFee { get; set; }
    public int ItemCount { get; set; }
    public DateTime StatusChangedAtUtc { get; set; }
}

public sealed record DriverDeliveryDto(DriverOrderRow Order, decimal AmountToCollect, string MapLink, string? CallLink);

public sealed class DeliveredOrderRow
{
    public long OrderId { get; set; }
    public long SaleId { get; set; }
    public OrderPaymentMethod PaymentMethod { get; set; }
    public decimal ItemsTotal { get; set; }
    public decimal DeliveryFee { get; set; }
    public decimal CashCollected { get; set; }
    public DateTime DeliveredAtUtc { get; set; }
}

/// <summary>ONL-08: the run's deliveries and the cash the driver must hand in.</summary>
public sealed record DeliveryRunReportDto(int ShiftId, bool IsOpen, decimal OpeningFloat, int Delivered, decimal CashFromOrders, decimal ExpectedCash,
    decimal? CountedCash, decimal? Variance, IReadOnlyList<DeliveredOrderRow> Orders);

#endregion
