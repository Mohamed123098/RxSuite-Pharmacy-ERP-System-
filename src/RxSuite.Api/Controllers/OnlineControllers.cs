using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using RxSuite.Api.Common;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Online;
using RxSuite.Application.Features.Sales;
using RxSuite.Domain.Online;

namespace RxSuite.Api.Controllers;

#region Patient side: shop and tracking (ONL-01, US-ONL-2, ONL-10)

/// <summary>
/// The pharmacy's web shop and patient app. No login: the shop is identified by the pharmacy (tenant)
/// in the route, and an order by its secret tracking token. Requests are rate-limited per caller.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.Public)]
[Route("api/public")]
public sealed class ShopController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record RatingRequest(int Stars, string? Feedback);

    /// <summary>ONL-11: over-the-counter items only.</summary>
    [HttpGet("shops/{tenantId:int}/catalogue")]
    public Task<ActionResult<IReadOnlyList<CatalogueItem>>> Catalogue(int tenantId, [FromQuery] string? term, [FromQuery] int? branchId,
        CancellationToken ct) =>
        Send(new GetCatalogueQuery(tenantId, term, branchId), ct);

    /// <summary>ONL-06: fee, minimum and time for an area.</summary>
    [HttpGet("shops/{tenantId:int}/delivery-options")]
    public Task<ActionResult<IReadOnlyList<DeliveryOptionDto>>> DeliveryOptions(int tenantId, [FromQuery] string area, CancellationToken ct) =>
        Send(new GetDeliveryOptionsQuery(tenantId, area), ct);

    /// <summary>ONL-01: places an order (prescription photos as Base64 in "rxImages").</summary>
    [HttpPost("shops/{tenantId:int}/orders")]
    [RequestSizeLimit(30 * 1024 * 1024)]
    public Task<ActionResult<OrderPlacedDto>> Place(int tenantId, [FromBody] PlaceOnlineOrderCommand command, CancellationToken ct) =>
        Send(command with { TenantId = tenantId }, ct);

    /// <summary>US-ONL-2: the order's progress, without personal data.</summary>
    [HttpGet("orders/{token}")]
    public Task<ActionResult<OrderTrackingDto>> Track(string token, CancellationToken ct) => Send(new TrackOrderQuery(token), ct);

    /// <summary>ONL-10: one rating after delivery.</summary>
    [HttpPost("orders/{token}/rating")]
    public Task<IActionResult> Rate(string token, [FromBody] RatingRequest r, CancellationToken ct) =>
        SendNoContent(new RateOrderCommand(token, r.Stars, r.Feedback), ct);
}

#endregion

#region Branch side: inbox, quote, preparation (ONL-03..ONL-06)

[Route("api/online-orders")]
public sealed class OnlineOrdersController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record AssignRequest(int BranchId, Fulfilment Fulfilment, string? Area, string? Address);
    public sealed record QuoteRequest(IReadOnlyList<OrderLineRequest> Lines, OrderPaymentMethod? Payment = null);
    public sealed record StepRequest(OrderStep Step);
    public sealed record DispatchRequest(int DriverId);
    public sealed record PickupRequest(IReadOnlyList<PaymentRequest>? Payments);
    public sealed record CancelRequest(string Reason);
    public sealed record RefundRequest(string Reference);

    /// <summary>ONL-04 / US-ONL-3: one inbox, late orders first.</summary>
    [HttpGet]
    public Task<ActionResult<IReadOnlyList<InboxItemDto>>> Inbox([FromQuery] int? branchId, [FromQuery] OrderStatus? status, CancellationToken ct) =>
        Send(new GetOrderInboxQuery(branchId, status), ct);

    [HttpGet("{orderId:long}")]
    public Task<ActionResult<OnlineOrderDto>> Get(long orderId, CancellationToken ct) => Send(new GetOnlineOrderQuery(orderId), ct);

    /// <summary>A prescription photo of the order (0 = the first). Every view is logged.</summary>
    [HttpGet("{orderId:long}/images/{index:int}")]
    public async Task<IActionResult> Image(long orderId, int index, CancellationToken ct)
    {
        var result = await Dispatcher.SendAsync(new GetOrderImageQuery(orderId, index), ct);
        if (result.IsFailure) return ToProblem(result.Error);
        Response.Headers.CacheControl = "no-store";
        return File(result.Value.Content, result.Value.ContentType);
    }

    /// <summary>ONL-05: route an order (a WhatsApp order once the area is known) or move it to another branch.</summary>
    [HttpPost("{orderId:long}/assign")]
    public Task<IActionResult> Assign(long orderId, [FromBody] AssignRequest r, CancellationToken ct) =>
        SendNoContent(new AssignOnlineOrderCommand(orderId, r.BranchId, r.Fulfilment, r.Area, r.Address), ct);

    /// <summary>ONL-03: prices the order; prescription items need a pharmacist (BR-ONL-1). Returns the total.</summary>
    [HttpPost("{orderId:long}/quote")]
    public Task<ActionResult<decimal>> Quote(long orderId, [FromBody] QuoteRequest r, CancellationToken ct) =>
        Send(new QuoteOnlineOrderCommand(orderId, r.Lines, r.Payment), ct);

    /// <summary>The customer accepted: stock is reserved (BR-ONL-3).</summary>
    [HttpPost("{orderId:long}/confirm")]
    public Task<IActionResult> Confirm(long orderId, CancellationToken ct) => SendNoContent(new ConfirmOnlineOrderCommand(orderId), ct);

    /// <summary>StartPreparing or MarkReady.</summary>
    [HttpPost("{orderId:long}/advance")]
    public Task<ActionResult<OrderStatus>> Advance(long orderId, [FromBody] StepRequest r, CancellationToken ct) =>
        Send(new AdvanceOnlineOrderCommand(orderId, r.Step), ct);

    [HttpPost("{orderId:long}/dispatch")]
    public Task<IActionResult> Dispatch(long orderId, [FromBody] DispatchRequest r, CancellationToken ct) =>
        SendNoContent(new DispatchOnlineOrderCommand(orderId, r.DriverId), ct);

    /// <summary>A pickup order collected at the counter; returns the receipt Id.</summary>
    [HttpPost("{orderId:long}/pickup")]
    public Task<ActionResult<long>> Pickup(long orderId, [FromBody] PickupRequest r, CancellationToken ct) =>
        Send(new CompletePickupCommand(orderId, r.Payments), ct);

    /// <summary>Releases the stock; a paid order is refunded (BR-ONL-2). Returns the payment status.</summary>
    [HttpPost("{orderId:long}/cancel")]
    public Task<ActionResult<OrderPaymentStatus>> Cancel(long orderId, [FromBody] CancelRequest r, CancellationToken ct) =>
        Send(new CancelOnlineOrderCommand(orderId, r.Reason), ct);

    [HttpPost("{orderId:long}/refund")]
    public Task<IActionResult> RecordRefund(long orderId, [FromBody] RefundRequest r, CancellationToken ct) =>
        SendNoContent(new RecordOrderRefundCommand(orderId, r.Reference), ct);
}

[Route("api/delivery-zones")]
public sealed class DeliveryZonesController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    [HttpGet]
    public Task<ActionResult<IReadOnlyList<DeliveryZoneDto>>> Get([FromQuery] int? branchId, CancellationToken ct) =>
        Send(new GetDeliveryZonesQuery(branchId), ct);

    [HttpPost]
    public Task<ActionResult<int>> Create([FromBody] SaveDeliveryZoneCommand command, CancellationToken ct) =>
        SendCreated(command with { ZoneId = null }, ct);

    [HttpPut("{zoneId:int}")]
    public Task<ActionResult<int>> Update(int zoneId, [FromBody] SaveDeliveryZoneCommand command, CancellationToken ct) =>
        Send(command with { ZoneId = zoneId }, ct);
}

#endregion

#region Driver (ONL-07, ONL-08, US-ONL-4)

[Route("api/driver")]
public sealed class DriverController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record StartRunRequest(int BranchId, decimal OpeningFloat);
    public sealed record ReturnRequest(string Reason);
    public sealed record EndRunRequest(decimal CountedCash, string? Note, ManagerOverride? Approval);

    /// <summary>Starts a delivery run: the cash the driver collects belongs to it.</summary>
    [HttpPost("runs")]
    public Task<ActionResult<int>> StartRun([FromBody] StartRunRequest r, CancellationToken ct) =>
        SendCreated(new StartDeliveryRunCommand(r.BranchId, r.OpeningFloat), ct);

    [HttpGet("deliveries")]
    public Task<ActionResult<IReadOnlyList<DriverDeliveryDto>>> Deliveries(CancellationToken ct) => Send(new GetMyDeliveriesQuery(), ct);

    /// <summary>Delivered: cash collected, and an optional proof photo (multipart field "proof"). Returns the receipt Id.</summary>
    [HttpPost("deliveries/{orderId:long}/delivered")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<ActionResult<long>> Delivered(long orderId, [FromForm] decimal cashCollected, IFormFile? proof, CancellationToken ct)
    {
        UploadedImage? photo = null;
        if (proof is not null)
        {
            using var buffer = new MemoryStream();
            await proof.CopyToAsync(buffer, ct);
            photo = new UploadedImage(proof.ContentType, buffer.ToArray());
        }
        return await Send(new MarkDeliveredCommand(orderId, cashCollected, photo), ct);
    }

    /// <summary>Not delivered: the order goes back to the branch.</summary>
    [HttpPost("deliveries/{orderId:long}/return")]
    public Task<IActionResult> Return(long orderId, [FromBody] ReturnRequest r, CancellationToken ct) =>
        SendNoContent(new ReturnOrderToBranchCommand(orderId, r.Reason), ct);

    /// <summary>ONL-08: deliveries and the cash expected.</summary>
    [HttpGet("runs/{shiftId:int}")]
    public Task<ActionResult<DeliveryRunReportDto>> Run(int shiftId, CancellationToken ct) => Send(new GetDeliveryRunQuery(shiftId), ct);

    [HttpPost("runs/{shiftId:int}/end")]
    public Task<ActionResult<DeliveryRunReportDto>> EndRun(int shiftId, [FromBody] EndRunRequest r, CancellationToken ct) =>
        Send(new EndDeliveryRunCommand(shiftId, r.CountedCash, r.Note, r.Approval), ct);
}

#endregion
