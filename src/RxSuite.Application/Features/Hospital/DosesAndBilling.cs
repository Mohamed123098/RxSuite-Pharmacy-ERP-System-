using System.Globalization;
using System.Text;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Controlled;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Common;
using RxSuite.Domain.Hospital;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Hospital;

// USE CASES (BRD 8.13): the ward carts (HSP-04, AC-HSP-1), STAT and PRN doses (BR-HSP-1), the nurse's
// MAR (HSP-06), returns (HSP-07), the patient's medicine bill (HSP-08, BR-HSP-2) and the discharge
// print (HSP-09).

#region Issuing doses (shared)

internal static class DoseIssuer
{
    /// <summary>
    /// Takes each dose's units from the branch's batches First-Expiry-First-Out, saves the doses and moves
    /// the stock to the ward. The price of a unit is the branch's price at the time of issue.
    /// </summary>
    public static async Task<Result<IReadOnlyList<Dose>>> IssueAsync(IReadOnlyList<CartDose> plan, int branchId, IHospitalRepository hospital,
        IStockRepository stock, IItemRepository items, IBranchItemSettingRepository settings, ICurrentUser user, IClock clock, BusinessRules rules,
        CancellationToken ct)
    {
        if (plan.Count == 0) return Result<IReadOnlyList<Dose>>.Success([]);

        var itemIds = plan.Select(d => d.Order.ItemId).Distinct().ToList();
        var byId = (await items.GetByIdsAsync(itemIds, ct)).ToDictionary(i => i.Id);
        var branchPrices = (await settings.GetAsync(branchId, itemIds, ct)).ToDictionary(s => s.ItemId);
        var batches = await stock.GetBatchesAsync(branchId, itemIds, ct);

        var doses = new List<Dose>();
        foreach (var d in plan)
        {
            var allocation = FefoAllocator.Allocate(batches.Where(b => b.ItemId == d.Order.ItemId), d.Order.BaseUnitsPerDose, clock.Today);
            if (allocation.IsFailure)
                return Error.Conflict("Hospital.NoStock", $"Not enough sellable stock of {d.Order.ItemName} for the doses.");
            foreach (var part in allocation.Value) batches.First(b => b.Id == part.BatchId).Take(part.Quantity);

            var item = byId[d.Order.ItemId];
            var unitPrice = item.PriceFor(UnitType.Unit, rules.Pos.UnitPriceRounding, branchPrices.GetValueOrDefault(item.Id)?.SellingPrice);
            doses.Add(Dose.Issue(d.Order, d.ScheduledAtUtc, allocation.Value.Select(a => new DoseAllocation(a.BatchId, a.Quantity, a.UnitCost)).ToList(),
                unitPrice, user.UserId, clock.UtcNow));
        }

        await hospital.AddDosesAsync(doses, ct);
        var moved = await stock.ApplyMovementsAsync(branchId,
            doses.SelectMany(dose => dose.Allocations.Select(a => new StockMovement(a.BatchId, -a.Quantity, MovementType.WardIssue, "Dose", dose.Id))), ct);
        return moved ? doses : Errors.StockChanged;
    }
}

#endregion

#region Carts (HSP-04, AC-HSP-1)

/// <summary>The ward's cart for the next hours (24 by default): every scheduled dose not issued yet, with labels.</summary>
[RequiresPermission(Permissions.HospitalDispense)]
public sealed record GetCartQuery(int WardId, DateTime? FromUtc = null) : IQuery<CartDto>;

internal sealed class GetCartHandler(IHospitalRepository hospital, ICurrentUser currentUser, IClock clock, BusinessRules rules)
    : IRequestHandler<GetCartQuery, CartDto>
{
    public async Task<Result<CartDto>> HandleAsync(GetCartQuery q, CancellationToken ct)
    {
        var ward = await HospitalAccess.LoadWardAsync(hospital, currentUser, q.WardId, ct);
        if (ward.IsFailure) return ward.Error;

        var from = q.FromUtc ?? clock.UtcNow;
        var plan = await Carts.PlanAsync(hospital, q.WardId, from, rules.Hospital.CartHours, ct);
        var board = (await hospital.GetWardBoardAsync(q.WardId, ct)).Where(b => b.AdmissionId is not null).ToDictionary(b => b.AdmissionId!.Value);

        var patients = plan.GroupBy(d => d.Order.AdmissionId).Select(g =>
        {
            var bed = board[g.Key];
            return new CartPatientDto(g.Key, bed.PatientName ?? string.Empty, bed.Mrn ?? string.Empty, bed.BedCode,
                g.Select(d => new CartLabelDto(d.Order.Id, g.Key, bed.PatientName ?? string.Empty, bed.Mrn ?? string.Empty, bed.Room, bed.BedCode,
                    d.Order.ItemName, d.Order.DoseUnits, d.Order.Route, d.ScheduledAtUtc, d.Order.Instructions)).ToList());
        }).OrderBy(p => p.BedCode).ToList();

        var totals = plan.GroupBy(d => (d.Order.ItemId, d.Order.ItemName))
            .Select(g => new CartItemTotal(g.Key.ItemId, g.Key.ItemName, g.Sum(d => d.Order.BaseUnitsPerDose))).ToList();
        return new CartDto(q.WardId, from, from.AddHours(rules.Hospital.CartHours), plan.Count, patients, totals);
    }
}

/// <summary>The prepared cart leaves for the ward: the doses are issued, charged and taken from stock.</summary>
[RequiresPermission(Permissions.HospitalDispense)]
public sealed record IssueCartCommand(int WardId, DateTime FromUtc) : ICommand<CartIssuedDto>;

internal sealed class IssueCartHandler(IHospitalRepository hospital, IStockRepository stock, IItemRepository items,
    IBranchItemSettingRepository settings, ICurrentUser currentUser, IClock clock, IAuditTrail audit, BusinessRules rules)
    : IRequestHandler<IssueCartCommand, CartIssuedDto>
{
    public async Task<Result<CartIssuedDto>> HandleAsync(IssueCartCommand c, CancellationToken ct)
    {
        var ward = await HospitalAccess.LoadWardAsync(hospital, currentUser, c.WardId, ct);
        if (ward.IsFailure) return ward.Error;

        var plan = await Carts.PlanAsync(hospital, c.WardId, c.FromUtc, rules.Hospital.CartHours, ct);
        if (plan.Count == 0) return Error.Conflict("Cart.Empty", "Every dose of this period is already issued.");

        var doses = await DoseIssuer.IssueAsync(plan, ward.Value.BranchId, hospital, stock, items, settings, currentUser, clock, rules, ct);
        if (doses.IsFailure) return doses.Error;

        await audit.RecordAsync("Hospital", "CartIssued", ward.Value.Id, newValue: $"{doses.Value.Count} dose(s)", branchId: ward.Value.BranchId, ct: ct);
        return new CartIssuedDto(doses.Value.Count, doses.Value.Sum(d => d.Charge), doses.Value.Select(d => d.Id).ToList());
    }
}

internal static class Carts
{
    public static async Task<IReadOnlyList<CartDose>> PlanAsync(IHospitalRepository hospital, int wardId, DateTime fromUtc, int hours, CancellationToken ct)
    {
        var orders = await hospital.GetWardOrdersAsync(wardId, ct);
        var issued = (await hospital.GetIssuedTimesAsync(orders.Select(o => o.Id), fromUtc, fromUtc.AddHours(hours), ct)).ToHashSet();
        return CartPlanner.Plan(orders, issued, fromUtc, hours);
    }
}

#endregion

#region STAT and PRN doses (BR-HSP-1)

public enum SingleDoseKind : byte { Stat = 1, Prn = 2 }

/// <summary>
/// A dose sent now. A STAT dose may leave before verification (BR-HSP-1) and only once; it then waits in
/// the verification queue, flagged when overdue. A PRN dose needs a verified order.
/// </summary>
[RequiresPermission(Permissions.HospitalDispense)]
public sealed record IssueSingleDoseCommand(int OrderId, SingleDoseKind Kind) : ICommand<long>;

internal sealed class IssueSingleDoseHandler(IHospitalRepository hospital, IStockRepository stock, IItemRepository items,
    IBranchItemSettingRepository settings, ICurrentUser currentUser, IClock clock, IAuditTrail audit, BusinessRules rules)
    : IRequestHandler<IssueSingleDoseCommand, long>
{
    public async Task<Result<long>> HandleAsync(IssueSingleDoseCommand c, CancellationToken ct)
    {
        var order = await hospital.GetOrderAsync(c.OrderId, ct);
        if (order is null || !currentUser.CanAccessBranch(order.BranchId)) return Errors.NotFound("MedicationOrder", c.OrderId);
        if (c.Kind == SingleDoseKind.Stat && !order.IsStat) return Error.Validation("Dose.NotStat", "This is not a STAT order.");
        if (c.Kind == SingleDoseKind.Prn && !order.IsPrn) return Error.Validation("Dose.NotPrn", "This is not a PRN order.");
        if (order.IsStat && await hospital.CountDosesAsync(order.Id, ct) > 0) return Error.Conflict("Dose.StatGiven", "A STAT order is a single dose; it was already issued.");
        if ((await hospital.GetAdmissionAsync(order.AdmissionId, ct))!.Status != AdmissionStatus.Admitted)
            return Error.Conflict("Admission.Discharged", "The patient has been discharged.");

        var doses = await DoseIssuer.IssueAsync([new CartDose(order, clock.UtcNow)], order.BranchId, hospital, stock, items, settings, currentUser, clock,
            rules, ct);
        if (doses.IsFailure) return doses.Error;

        if (order.Status == MedicationOrderStatus.PendingVerification)
            await audit.RecordAsync("Hospital", "StatIssuedBeforeVerification", order.Id, newValue: order.ItemName, branchId: order.BranchId, ct: ct);
        return doses.Value[0].Id;
    }
}

#endregion

#region MAR (HSP-06) and returns (HSP-07)

[RequiresPermission(Permissions.HospitalMar)]
public sealed record GetMarQuery(int WardId, DateTime FromUtc, DateTime ToUtc) : IQuery<IReadOnlyList<MarRow>>;

internal sealed class GetMarHandler(IHospitalRepository hospital, ICurrentUser currentUser) : IRequestHandler<GetMarQuery, IReadOnlyList<MarRow>>
{
    public async Task<Result<IReadOnlyList<MarRow>>> HandleAsync(GetMarQuery q, CancellationToken ct)
    {
        var ward = await HospitalAccess.LoadWardAsync(hospital, currentUser, q.WardId, ct);
        if (ward.IsFailure) return ward.Error;
        if (q.ToUtc <= q.FromUtc || q.ToUtc - q.FromUtc > TimeSpan.FromDays(7))
            return Error.Validation("Mar.Period", "Choose a period of up to 7 days.");
        return Result<IReadOnlyList<MarRow>>.Success(await hospital.GetMarAsync(q.WardId, q.FromUtc, q.ToUtc, ct));
    }
}

/// <summary>US-HSP-2: the nurse records a dose as given, held or refused, with the time (and why, if not given).</summary>
[RequiresPermission(Permissions.HospitalMar)]
public sealed record RecordAdministrationCommand(long DoseId, DoseStatus Status, string? Reason = null, DateTime? AtUtc = null) : ICommand<Unit>;

internal sealed class RecordAdministrationHandler(IHospitalRepository hospital, ICurrentUser currentUser, IClock clock)
    : IRequestHandler<RecordAdministrationCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RecordAdministrationCommand c, CancellationToken ct)
    {
        var dose = (await hospital.GetDosesAsync([c.DoseId], ct)).FirstOrDefault();
        if (dose is null || !currentUser.CanAccessBranch(dose.BranchId)) return Errors.NotFound("Dose", c.DoseId);

        dose.Record(c.Status, c.Reason, currentUser.UserId, c.AtUtc ?? clock.UtcNow, clock.UtcNow);
        await hospital.UpdateDosesAsync([dose], ct);
        return Unit.Value;
    }
}

/// <summary>HSP-07: unused doses come back; resaleable ones go back on the shelf, and none are charged (BR-HSP-2).</summary>
[RequiresPermission(Permissions.HospitalDispense)]
public sealed record ReturnDosesCommand(IReadOnlyList<long> DoseIds, bool Resaleable = true) : ICommand<decimal>;

internal sealed class ReturnDosesHandler(IHospitalRepository hospital, IStockRepository stock, ICurrentUser currentUser, IClock clock,
    IAuditTrail audit) : IRequestHandler<ReturnDosesCommand, decimal>
{
    public async Task<Result<decimal>> HandleAsync(ReturnDosesCommand c, CancellationToken ct)
    {
        var ids = (c.DoseIds ?? []).Distinct().ToList();
        var doses = await hospital.GetDosesAsync(ids, ct);
        if (ids.Count == 0 || doses.Count != ids.Count || doses.Any(d => !currentUser.CanAccessBranch(d.BranchId)))
            return Errors.NotFound("Dose", ids.FirstOrDefault());
        if (doses.Select(d => d.BranchId).Distinct().Count() > 1) return Error.Validation("Dose.Branches", "Return doses of one hospital at a time.");

        var credited = doses.Sum(d => d.Charge);
        foreach (var dose in doses) dose.Return(clock.UtcNow);

        if (c.Resaleable && !await stock.ApplyMovementsAsync(doses[0].BranchId,
                doses.SelectMany(d => d.Allocations.Select(a => new StockMovement(a.BatchId, a.Quantity, MovementType.WardReturn, "Dose", d.Id))), ct))
            return Errors.StockChanged;

        await hospital.UpdateDosesAsync(doses, ct);
        await audit.RecordAsync("Hospital", "DosesReturned", doses[0].AdmissionId,
            newValue: $"{doses.Count} dose(s), {credited:0.00} EGP{(c.Resaleable ? string.Empty : ", not resaleable")}", branchId: doses[0].BranchId, ct: ct);
        return credited;
    }
}

#endregion

#region Bill and discharge print (HSP-08, BR-HSP-2, HSP-09)

/// <summary>BR-HSP-2: the patient's medicines, charged for doses issued minus doses returned.</summary>
[RequiresPermission(Permissions.HospitalBilling)]
public sealed record GetAdmissionBillQuery(int AdmissionId) : IQuery<AdmissionBillDto>;

internal sealed class GetAdmissionBillHandler(IHospitalRepository hospital, IPatientRepository patients, ICurrentUser currentUser)
    : IRequestHandler<GetAdmissionBillQuery, AdmissionBillDto>
{
    public async Task<Result<AdmissionBillDto>> HandleAsync(GetAdmissionBillQuery q, CancellationToken ct)
    {
        var a = await HospitalAccess.LoadAdmissionAsync(hospital, currentUser, q.AdmissionId, ct);
        if (a.IsFailure) return a.Error;
        return await Bills.BuildAsync(a.Value, hospital, patients, ct);
    }
}

/// <summary>HSP-08: the bill as a CSV for the HIS billing interface (or the insurer). The download is logged.</summary>
[RequiresPermission(Permissions.HospitalBilling)]
public sealed record ExportAdmissionBillQuery(int AdmissionId) : IQuery<ExportedFile>;

internal sealed class ExportAdmissionBillHandler(IHospitalRepository hospital, IPatientRepository patients, ICurrentUser currentUser, IAuditTrail audit)
    : IRequestHandler<ExportAdmissionBillQuery, ExportedFile>
{
    public async Task<Result<ExportedFile>> HandleAsync(ExportAdmissionBillQuery q, CancellationToken ct)
    {
        var a = await HospitalAccess.LoadAdmissionAsync(hospital, currentUser, q.AdmissionId, ct);
        if (a.IsFailure) return a.Error;
        var bill = await Bills.BuildAsync(a.Value, hospital, patients, ct);

        var csv = new StringBuilder();
        csv.AppendLine(Csv.Row("MRN", "Visit / رقم الزيارة", "Patient / المريض", "Item / الصنف", "Issued / المنصرف", "Returned / المرتجع",
            "Units / الوحدات", "Amount / القيمة", "Payer / الجهة"));
        foreach (var l in bill.Lines)
            csv.AppendLine(Csv.Row(bill.Mrn, a.Value.ExternalId, bill.PatientName, l.ItemName, l.DosesIssued.ToString(CultureInfo.InvariantCulture),
                l.DosesReturned.ToString(CultureInfo.InvariantCulture), l.UnitsCharged.ToString(CultureInfo.InvariantCulture), Csv.Money(l.Amount),
                bill.Payer.ToString()));

        await audit.RecordAsync("Hospital", "BillExported", a.Value.Id, newValue: $"{bill.Total:0.00} EGP", branchId: a.Value.BranchId, ct: ct);
        return new ExportedFile($"bill-{bill.Mrn}-{a.Value.Id}.csv", "text/csv", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv.ToString())]);
    }
}

internal static class Bills
{
    public static async Task<AdmissionBillDto> BuildAsync(Admission a, IHospitalRepository hospital, IPatientRepository patients, CancellationToken ct)
    {
        var lines = await hospital.GetBillAsync(a.Id, ct);
        var patient = await patients.GetByIdAsync(a.PatientId, ct);
        return new AdmissionBillDto(a.Id, patient?.FullName ?? string.Empty, a.Mrn, a.Payer, a.InsuranceCardId, a.PayerReference, a.Status, lines,
            lines.Sum(l => l.Amount), lines.Sum(l => l.DosesOnWard));
    }
}

/// <summary>HSP-09: the discharge medicines with how to take them, in English and Arabic, and the allergies.</summary>
[RequiresPermission(Permissions.HospitalOrders)]
public sealed record GetDischargeSummaryQuery(int AdmissionId) : IQuery<DischargeSummaryDto>;

internal sealed class GetDischargeSummaryHandler(IHospitalRepository hospital, IPatientRepository patients, ICurrentUser currentUser)
    : IRequestHandler<GetDischargeSummaryQuery, DischargeSummaryDto>
{
    private static readonly Dictionary<MedicationRoute, (string En, string Ar)> Routes = new()
    {
        [MedicationRoute.Oral] = ("by mouth", "بالفم"), [MedicationRoute.Intravenous] = ("into a vein", "في الوريد"),
        [MedicationRoute.Intramuscular] = ("into a muscle", "في العضل"), [MedicationRoute.Subcutaneous] = ("under the skin", "تحت الجلد"),
        [MedicationRoute.Topical] = ("on the skin", "موضعي على الجلد"), [MedicationRoute.Inhaled] = ("inhaled", "استنشاق"),
        [MedicationRoute.Rectal] = ("rectally", "شرجي"), [MedicationRoute.Other] = ("as directed", "حسب التعليمات")
    };

    public async Task<Result<DischargeSummaryDto>> HandleAsync(GetDischargeSummaryQuery q, CancellationToken ct)
    {
        var a = await HospitalAccess.LoadAdmissionAsync(hospital, currentUser, q.AdmissionId, ct);
        if (a.IsFailure) return a.Error;
        var patient = await patients.GetByIdAsync(a.Value.PatientId, ct);

        var meds = (await hospital.GetOrdersAsync(a.Value.Id, ct))
            .Where(o => o.IsDischargeMedication && o.Status is MedicationOrderStatus.Verified)
            .Select(o =>
            {
                var dose = o.DoseUnits.ToString("0.##", CultureInfo.InvariantCulture);
                var (en, ar) = Routes[o.Route];
                var every = o.FrequencyHours is { } h ? (En: $"every {h} hours", Ar: $"كل {h} ساعات") : (En: "as needed", Ar: "عند اللزوم");
                if (o.IsPrn) every = (every.En + ", only when needed", every.Ar + "، عند اللزوم فقط");
                return new DischargeMedicationDto(o.ItemName, $"{dose} unit(s) {en}, {every.En}", $"{dose} وحدة {ar} {every.Ar}", o.Instructions);
            })
            .ToList();

        return new DischargeSummaryDto(a.Value.Id, patient?.FullName ?? string.Empty, a.Value.Mrn, a.Value.AdmittedAtUtc, a.Value.DischargedAtUtc,
            patient?.Allergies.Select(x => x.AllergenCode).ToList() ?? [], meds);
    }
}

#endregion
