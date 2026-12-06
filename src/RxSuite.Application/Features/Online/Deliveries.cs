using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Sales;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Online;
using RxSuite.Domain.Rules;
using RxSuite.Domain.Sales;
using RxSuite.Domain.Tax;

namespace RxSuite.Application.Features.Online;

// USE CASES (BRD 8.12) for the driver (ONL-07, ONL-08, US-ONL-4). A delivery run is a shift: the
// cash collected at the door is the run's cash, and ending the run is counting it like a till.

#region The receipt of an order

internal static class OrderSales
{
    /// <summary>
    /// Turns the order into a receipt on the given shift. The stock already left the batches when the order
    /// was confirmed (BR-ONL-3), so the receipt takes its batches from the reservation and moves no stock.
    /// </summary>
    public static async Task<Result<Sale>> CreateAsync(OnlineOrder order, Shift shift, int cashierId, IReadOnlyList<TenderedPayment> payments,
        IItemRepository items, ISaleRepository sales, IEtaDocumentRepository etaDocuments, IClock clock, BusinessRules rules, CancellationToken ct)
    {
        var byId = (await items.GetByIdsAsync(order.Lines.Select(l => l.ItemId).Distinct(), ct)).ToDictionary(i => i.Id);
        var lines = order.Lines.Select(l => SaleLine.Create(l.LineNumber, byId[l.ItemId], l.Unit, l.Quantity, l.UnitPrice, 0, 0,
            order.Reservations.Where(r => r.LineNumber == l.LineNumber).Select(r => new BatchAllocation(r.BatchId, r.Quantity, r.UnitCost)))).ToList();

        var sale = Sale.Create(order.TenantId, order.BranchId!.Value, shift.Id, cashierId, order.PharmacistReviewed ? order.QuotedBy : null,
            null, null, 0, lines, payments, clock.UtcNow, rules.Pos.BuyerIdentificationThreshold);
        sale.AttachCustomer(order.PatientId);
        await sales.AddAsync(sale, ct);

        // POS-13: the receipt goes to ETA like any other.
        await etaDocuments.AddAsync(EtaDocument.ForSale(sale.TenantId, sale.BranchId, sale.Id, sale.IsBusinessSale, clock.UtcNow), ct);
        return sale;
    }
}

#endregion

#region Run: start, deliveries, end (ONL-07, ONL-08)

/// <summary>The driver starts a run at a branch, with the change they carry.</summary>
[RequiresPermission(Permissions.OnlineDeliver)]
public sealed record StartDeliveryRunCommand(int BranchId, decimal OpeningFloat) : ICommand<int>;

internal sealed class StartDeliveryRunHandler(IShiftRepository shifts, ICurrentUser currentUser, IClock clock)
    : IRequestHandler<StartDeliveryRunCommand, int>
{
    public async Task<Result<int>> HandleAsync(StartDeliveryRunCommand c, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(c.BranchId)) return Errors.BranchNotAllowed;
        if (await shifts.GetOpenAsync(c.BranchId, currentUser.UserId, ct) is not null) return Errors.ShiftAlreadyOpen;
        return await shifts.AddAsync(Shift.Open(currentUser.TenantId, c.BranchId, currentUser.UserId, "DELIVERY", c.OpeningFloat, clock.UtcNow), ct);
    }
}

/// <summary>US-ONL-4: the driver's orders, with a map link, a call link and what to collect.</summary>
[RequiresPermission(Permissions.OnlineDeliver)]
public sealed record GetMyDeliveriesQuery : IQuery<IReadOnlyList<DriverDeliveryDto>>;

internal sealed class GetMyDeliveriesHandler(IOnlineOrderRepository orders, ICurrentUser currentUser)
    : IRequestHandler<GetMyDeliveriesQuery, IReadOnlyList<DriverDeliveryDto>>
{
    public async Task<Result<IReadOnlyList<DriverDeliveryDto>>> HandleAsync(GetMyDeliveriesQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<DriverDeliveryDto>>.Success((await orders.GetDriverOrdersAsync(currentUser.UserId, ct))
            .Select(o => new DriverDeliveryDto(o,
                o.PaymentMethod == OrderPaymentMethod.CashOnDelivery ? o.ItemsTotal + o.DeliveryFee : 0,
                "https://www.google.com/maps/search/?api=1&query=" + Uri.EscapeDataString($"{o.Address}, {o.Area}"),
                o.Mobile is null ? null : $"tel:{o.Mobile}"))
            .ToList());
}

/// <summary>
/// ONL-07: delivered. The receipt is made on the driver's run; cash on delivery is the run's cash, and
/// the delivery fee goes in as a pay-in so the run's count includes it. A proof photo is optional.
/// </summary>
[RequiresPermission(Permissions.OnlineDeliver)]
public sealed record MarkDeliveredCommand(long OrderId, decimal CashCollected, UploadedImage? ProofPhoto = null) : ICommand<long>;

internal sealed class MarkDeliveredHandler(IOnlineOrderRepository orders, IShiftRepository shifts, IItemRepository items, ISaleRepository sales,
    IEtaDocumentRepository etaDocuments, IPrescriptionImageStore store, IMessagingRepository messaging, ICurrentUser currentUser, IClock clock,
    BusinessRules rules) : IRequestHandler<MarkDeliveredCommand, long>
{
    public async Task<Result<long>> HandleAsync(MarkDeliveredCommand c, CancellationToken ct)
    {
        var order = await orders.GetByIdAsync(c.OrderId, ct);
        if (order is null || order.DriverId != currentUser.UserId) return Errors.NotFound("Order", c.OrderId);
        if (c.CashCollected != order.AmountToCollect) return Error.Validation("Delivery.Cash", $"Collect {order.AmountToCollect:0.00} EGP for this order.");

        var run = await shifts.GetOpenAsync(order.BranchId!.Value, currentUser.UserId, ct);
        if (run is null) return Errors.ShiftNotOpen;

        string? proof = null;
        if (c.ProofPhoto is not null)
        {
            var saved = await OrderFiles.SaveImagesAsync(store, order.TenantId, [c.ProofPhoto], rules, ct);
            if (saved.IsFailure) return saved.Error;
            proof = saved.Value[0];
        }

        var payments = order.PaymentMethod == OrderPaymentMethod.Online
            ? new[] { new TenderedPayment(PaymentMethod.OnlinePayment, order.ItemsTotal, order.PaymentReference) }
            : [new TenderedPayment(PaymentMethod.Cash, order.ItemsTotal, null)];
        var sale = await OrderSales.CreateAsync(order, run, currentUser.UserId, payments, items, sales, etaDocuments, clock, rules, ct);
        if (sale.IsFailure) return sale.Error;

        if (order.PaymentMethod == OrderPaymentMethod.CashOnDelivery && order.DeliveryFee > 0)
            await shifts.AddCashMovementAsync(run.Id, CashMovementType.PayIn, order.DeliveryFee, $"Delivery fee, order {order.Id}", ct);

        var loaded = order.History.Count;
        order.Deliver(sale.Value.Id, c.CashCollected, proof, currentUser.UserId, clock.UtcNow);
        await orders.UpdateAsync(order, loaded, ct);
        await OrderNotifier.NotifyAsync(orders, messaging, order, rules, clock, ct);
        return sale.Value.Id;
    }
}

/// <summary>Nobody at the door: the order goes back to the branch, still reserved.</summary>
[RequiresPermission(Permissions.OnlineDeliver)]
public sealed record ReturnOrderToBranchCommand(long OrderId, string Reason) : ICommand<Unit>;

internal sealed class ReturnOrderToBranchHandler(IOnlineOrderRepository orders, ICurrentUser currentUser, IAuditTrail audit, IClock clock)
    : IRequestHandler<ReturnOrderToBranchCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(ReturnOrderToBranchCommand c, CancellationToken ct)
    {
        var order = await orders.GetByIdAsync(c.OrderId, ct);
        if (order is null || order.DriverId != currentUser.UserId) return Errors.NotFound("Order", c.OrderId);

        var loaded = order.History.Count;
        order.ReturnToBranch(c.Reason, currentUser.UserId, clock.UtcNow);
        await orders.UpdateAsync(order, loaded, ct);
        await audit.RecordAsync("Online", "DeliveryFailed", order.Id, reason: c.Reason, branchId: order.BranchId, ct: ct);
        return Unit.Value;
    }
}

/// <summary>ONL-08: the run's deliveries and the cash expected from the driver.</summary>
[RequiresPermission(Permissions.OnlineDeliver)]
public sealed record GetDeliveryRunQuery(int ShiftId) : IQuery<DeliveryRunReportDto>;

internal sealed class GetDeliveryRunHandler(IOnlineOrderRepository orders, IShiftRepository shifts, ICurrentUser currentUser)
    : IRequestHandler<GetDeliveryRunQuery, DeliveryRunReportDto>
{
    public async Task<Result<DeliveryRunReportDto>> HandleAsync(GetDeliveryRunQuery q, CancellationToken ct)
    {
        var run = await shifts.GetByIdAsync(q.ShiftId, ct);
        if (run is null || (run.CashierId != currentUser.UserId && !currentUser.Has(Permissions.OnlineOrders))) return Errors.NotFound("Run", q.ShiftId);
        if (!currentUser.CanAccessBranch(run.BranchId)) return Errors.BranchNotAllowed;
        return await DeliveryRuns.ReportAsync(orders, shifts, run, ct);
    }
}

/// <summary>ONL-08: the driver hands in the cash; a variance above the tolerance needs a manager.</summary>
[RequiresPermission(Permissions.OnlineDeliver)]
public sealed record EndDeliveryRunCommand(int ShiftId, decimal CountedCash, string? Note, ManagerOverride? Approval) : ICommand<DeliveryRunReportDto>;

internal sealed class EndDeliveryRunHandler(IOnlineOrderRepository orders, IShiftRepository shifts, IOverrideAuthorizer overrides,
    ICurrentUser currentUser, IAuditTrail audit, IClock clock, BusinessRules rules) : IRequestHandler<EndDeliveryRunCommand, DeliveryRunReportDto>
{
    public async Task<Result<DeliveryRunReportDto>> HandleAsync(EndDeliveryRunCommand c, CancellationToken ct)
    {
        var run = await shifts.GetByIdAsync(c.ShiftId, ct);
        if (run is null || !run.IsOpen || run.CashierId != currentUser.UserId) return Errors.ShiftNotOpen;
        if (await orders.CountOutWithDriverAsync(currentUser.UserId, ct) > 0)
            return Error.Conflict("Run.OrdersOut", "Deliver the remaining orders or bring them back to the branch first.");

        var totals = await shifts.GetCashTotalsAsync(run.Id, ct);
        int? approvedBy = null;
        if (Math.Abs(run.VarianceFor(c.CountedCash, totals)) > rules.Pos.ShiftVarianceTolerance)
        {
            var approval = await overrides.AuthorizeAsync(c.Approval, Permissions.PosOverride, ct);
            if (approval.IsFailure) return approval.Error;
            approvedBy = approval.Value.Id;
        }

        run.Close(c.CountedCash, totals, rules.Pos.ShiftVarianceTolerance, c.Note, approvedBy, clock.UtcNow);
        await shifts.CloseAsync(run, ct);
        if (run.Variance != 0)
            await audit.RecordAsync("Online", "DriverCashVariance", run.Id, run.ExpectedCash?.ToString("0.00"), run.CountedCash?.ToString("0.00"),
                c.Note, run.BranchId, ct);
        return await DeliveryRuns.ReportAsync(orders, shifts, run, ct);
    }
}

internal static class DeliveryRuns
{
    public static async Task<DeliveryRunReportDto> ReportAsync(IOnlineOrderRepository orders, IShiftRepository shifts, Shift run, CancellationToken ct)
    {
        var delivered = await orders.GetRunDeliveriesAsync(run.Id, ct);
        var totals = await shifts.GetCashTotalsAsync(run.Id, ct);
        return new DeliveryRunReportDto(run.Id, run.IsOpen, run.OpeningFloat, delivered.Count, delivered.Sum(d => d.CashCollected),
            run.ExpectedCash ?? run.ExpectedCashFor(totals), run.CountedCash, run.Variance, delivered);
    }
}

#endregion
