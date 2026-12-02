using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Clinical;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Hospital;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Hospital;

// USE CASES (BRD 8.13): medication orders (HSP-02) and the pharmacist's verification queue with the
// same clinical checks as the counter plus a duplicate-order check (HSP-03, BR-HSP-1).

#region Command: enter an order (HSP-02)

/// <param name="FrequencyHours">Every N hours; for PRN the shortest interval; empty for STAT.</param>
/// <param name="PrescriberId">A doctor of the directory; otherwise the name typed in PrescriberName.</param>
[RequiresPermission(Permissions.HospitalOrders)]
public sealed record CreateMedicationOrderCommand(int AdmissionId, int ItemId, decimal DoseUnits, MedicationRoute Route, int? FrequencyHours,
    bool IsStat = false, bool IsPrn = false, bool IsDischargeMedication = false, DateTime? StartAtUtc = null, DateTime? StopAtUtc = null,
    int? PrescriberId = null, string? PrescriberName = null, string? Instructions = null) : ICommand<int>;

internal sealed class CreateMedicationOrderHandler(IHospitalRepository hospital, IItemRepository items, IPrescriberRepository prescribers,
    ICurrentUser currentUser, IClock clock, IAuditTrail audit) : IRequestHandler<CreateMedicationOrderCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreateMedicationOrderCommand c, CancellationToken ct)
    {
        var admission = await HospitalAccess.LoadAdmissionAsync(hospital, currentUser, c.AdmissionId, ct);
        if (admission.IsFailure) return admission.Error;

        var item = (await items.GetByIdsAsync([c.ItemId], ct)).FirstOrDefault(i => i.IsActive);
        if (item is null) return Errors.NotFound("Item", c.ItemId);
        if (item.IsControlled)
            return Error.Conflict("Hospital.Controlled", "Controlled medicines for wards need register entries per dose; this version does not issue them.");

        var prescriber = c.PrescriberName;
        if (c.PrescriberId is { } prescriberId)
        {
            var found = await prescribers.GetByIdAsync(prescriberId, ct);
            if (found is null) return Errors.NotFound("Prescriber", prescriberId);
            prescriber = found.FullName;
        }

        var order = MedicationOrder.Create(currentUser.TenantId, admission.Value, item.Id, item.DisplayName, c.DoseUnits, c.Route, c.FrequencyHours,
            c.IsStat, c.IsPrn, c.IsDischargeMedication, c.StartAtUtc ?? clock.UtcNow, c.StopAtUtc, c.PrescriberId, prescriber ?? string.Empty,
            c.Instructions, currentUser.UserId, clock.UtcNow);
        var id = await hospital.AddOrderAsync(order, ct);
        if (order.IsStat)
            await audit.RecordAsync("Hospital", "StatOrdered", id, newValue: order.ItemName, branchId: order.BranchId, ct: ct);
        return id;
    }
}

[RequiresPermission(Permissions.HospitalOrders)]
public sealed record StopMedicationOrderCommand(int OrderId) : ICommand<Unit>;

internal sealed class StopMedicationOrderHandler(IHospitalRepository hospital, ICurrentUser currentUser, IClock clock, IAuditTrail audit)
    : IRequestHandler<StopMedicationOrderCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(StopMedicationOrderCommand c, CancellationToken ct)
    {
        var order = await hospital.GetOrderAsync(c.OrderId, ct);
        if (order is null || !currentUser.CanAccessBranch(order.BranchId)) return Errors.NotFound("MedicationOrder", c.OrderId);

        order.Stop(clock.UtcNow);
        await hospital.UpdateOrderAsync(order, ct);
        await audit.RecordAsync("Hospital", "OrderStopped", order.Id, branchId: order.BranchId, ct: ct);
        return Unit.Value;
    }
}

#endregion

#region Verification (HSP-03, BR-HSP-1)

internal static class OrderChecks
{
    /// <summary>
    /// The counter's checks (allergies, interactions, duplicate therapy, age, daily dose) with the patient's
    /// other active orders as current medicines, plus HSP-03's duplicate-order check. A ward order is checked
    /// against the ward orders, a discharge medicine against the other discharge medicines: continuing a ward
    /// medicine at home is not a duplicate.
    /// </summary>
    public static async Task<IReadOnlyList<ClinicalAlert>> RunAsync(MedicationOrder order, IHospitalRepository hospital, IPatientRepository patients,
        IClinicalCheckService checks, IClock clock, CancellationToken ct)
    {
        var others = (await hospital.GetOrdersAsync(order.AdmissionId, ct))
            .Where(o => o.Id != order.Id && o.Status is MedicationOrderStatus.PendingVerification or MedicationOrderStatus.Verified
                        && (o.StopAtUtc is null || o.StopAtUtc > clock.UtcNow) && o.IsDischargeMedication == order.IsDischargeMedication)
            .ToList();

        var patient = await patients.GetByIdAsync(order.PatientId, ct);
        var alerts = (await checks.CheckAsync(patient, [new ItemToCheck(order.ItemId, order.DoseUnits, order.DosesPerDay)], null, ct,
            others.Select(o => o.ItemId).Distinct().ToList())).ToList();

        if (others.FirstOrDefault(o => o.ItemId == order.ItemId) is { } twin)
            alerts.Add(new ClinicalAlert($"DUP-ORDER-{order.ItemId}", AlertType.DuplicateOrder, AlertSeverity.Major, [order.ItemId],
                $"{order.ItemName} is already ordered for this patient (order {twin.Id}, {twin.Status}).",
                "Stop one of the two orders, or give the reason both are needed."));
        return alerts;
    }
}

/// <summary>The verification queue of a hospital: STAT first, overdue STAT orders flagged.</summary>
[RequiresPermission(Permissions.HospitalVerify)]
public sealed record GetVerificationQueueQuery(int BranchId) : IQuery<IReadOnlyList<VerificationItemDto>>;

internal sealed class GetVerificationQueueHandler(IHospitalRepository hospital, IPatientRepository patients, IClinicalCheckService checks,
    ICurrentUser currentUser, IClock clock, BusinessRules rules) : IRequestHandler<GetVerificationQueueQuery, IReadOnlyList<VerificationItemDto>>
{
    public async Task<Result<IReadOnlyList<VerificationItemDto>>> HandleAsync(GetVerificationQueueQuery q, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(q.BranchId)) return Errors.BranchNotAllowed;

        var items = new List<VerificationItemDto>();
        var wards = (await hospital.GetWardsAsync(q.BranchId, ct)).ToDictionary(w => w.Id);
        foreach (var order in await hospital.GetPendingOrdersAsync(q.BranchId, ct))
        {
            var admission = (await hospital.GetAdmissionAsync(order.AdmissionId, ct))!;
            var patient = await patients.GetByIdAsync(order.PatientId, ct);
            var ward = wards.GetValueOrDefault(admission.WardId);
            items.Add(new VerificationItemDto(order.ToDto(), patient?.FullName ?? string.Empty, admission.Mrn, ward?.Name ?? string.Empty,
                ward?.Beds.FirstOrDefault(b => b.Id == admission.BedId)?.Code ?? string.Empty,
                await OrderChecks.RunAsync(order, hospital, patients, checks, clock, ct),
                order.IsVerificationOverdue(clock.UtcNow, rules.Hospital.StatVerificationMinutes), await hospital.CountDosesAsync(order.Id, ct)));
        }
        return items.OrderByDescending(i => i.IsOverdue).ThenByDescending(i => i.Order.IsStat).ThenBy(i => i.Order.EnteredAtUtc).ToList();
    }
}

/// <summary>HSP-03: a licensed pharmacist verifies; major alerts need a reason (BR-RX-2).</summary>
[RequiresPermission(Permissions.HospitalVerify)]
public sealed record VerifyMedicationOrderCommand(int OrderId, IReadOnlyList<AlertOverride>? Overrides = null) : ICommand<Unit>;

internal sealed class VerifyMedicationOrderHandler(IHospitalRepository hospital, IPatientRepository patients, IClinicalCheckService checks,
    IUserRepository users, ICurrentUser currentUser, IClock clock, IAuditTrail audit) : IRequestHandler<VerifyMedicationOrderCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(VerifyMedicationOrderCommand c, CancellationToken ct)
    {
        var order = await hospital.GetOrderAsync(c.OrderId, ct);
        if (order is null || !currentUser.CanAccessBranch(order.BranchId)) return Errors.NotFound("MedicationOrder", c.OrderId);

        var me = await users.GetByIdAsync(currentUser.UserId, ct);
        if (me is null || !me.CanActAsPharmacist(clock.Today)) return Errors.PharmacistRequired;

        var alerts = await OrderChecks.RunAsync(order, hospital, patients, checks, clock, ct);
        var missing = ClinicalChecker.MissingOverrides(alerts, c.Overrides ?? []);
        if (missing.Count > 0) return Errors.OverrideRequired(missing.Select(a => a.Code));

        order.Verify(me.Id, alerts, c.Overrides ?? [], clock.UtcNow);
        await hospital.UpdateOrderAsync(order, ct);
        if (order.Overrides.Count > 0)
            await audit.RecordAsync("Hospital", "AlertOverridden", order.Id, newValue: string.Join(", ", order.Overrides.Select(o => o.AlertCode)),
                reason: string.Join(" | ", order.Overrides.Select(o => o.Reason)), branchId: order.BranchId, ct: ct);
        return Unit.Value;
    }
}

[RequiresPermission(Permissions.HospitalVerify)]
public sealed record RejectMedicationOrderCommand(int OrderId, string Reason) : ICommand<Unit>;

internal sealed class RejectMedicationOrderHandler(IHospitalRepository hospital, ICurrentUser currentUser, IClock clock, IAuditTrail audit)
    : IRequestHandler<RejectMedicationOrderCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RejectMedicationOrderCommand c, CancellationToken ct)
    {
        var order = await hospital.GetOrderAsync(c.OrderId, ct);
        if (order is null || !currentUser.CanAccessBranch(order.BranchId)) return Errors.NotFound("MedicationOrder", c.OrderId);

        order.Reject(currentUser.UserId, c.Reason, clock.UtcNow);
        await hospital.UpdateOrderAsync(order, ct);
        await audit.RecordAsync("Hospital", "OrderRejected", order.Id, reason: order.RejectionReason, branchId: order.BranchId, ct: ct);
        return Unit.Value;
    }
}

#endregion
