using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Sales;

namespace RxSuite.Application.Features.Customers;

// USE CASES (BRD 8.11): the points programme (CRM-04, US-CRM-3) and credit accounts (CRM-06).
// Earning and spending points, and selling on account, happen in the sale (CustomerAtTill).

#region Loyalty programme (CRM-04)

public sealed record LoyaltyProgramDto(bool IsEnabled, decimal PointsPerEgp, decimal PrescriptionMultiplier, decimal OverTheCounterMultiplier,
    decimal ControlledMultiplier, decimal PointValue, int MinRedeemPoints, int ExpiryMonths, IReadOnlyList<LoyaltyTier> Tiers,
    IReadOnlyCollection<int> ExcludedItemIds);

[RequiresPermission(Permissions.LoyaltyManage)]
public sealed record ConfigureLoyaltyCommand(bool IsEnabled, decimal PointsPerEgp, decimal PrescriptionMultiplier,
    decimal OverTheCounterMultiplier, decimal ControlledMultiplier, decimal PointValue, int MinRedeemPoints, int ExpiryMonths,
    IReadOnlyList<LoyaltyTier>? Tiers, IReadOnlyList<int>? ExcludedItemIds) : ICommand<Unit>;

internal sealed class ConfigureLoyaltyHandler(ILoyaltyRepository loyalty, IAuditTrail audit) : IRequestHandler<ConfigureLoyaltyCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(ConfigureLoyaltyCommand c, CancellationToken ct)
    {
        var program = await loyalty.GetProgramAsync(ct);
        var before = $"{(program.IsEnabled ? "on" : "off")}, {program.PointsPerEgp} pt/EGP, 1 pt = {program.PointValue} EGP";

        program.Configure(c.IsEnabled, c.PointsPerEgp, c.PrescriptionMultiplier, c.OverTheCounterMultiplier, c.ControlledMultiplier,
            c.PointValue, c.MinRedeemPoints, c.ExpiryMonths, c.Tiers ?? [], c.ExcludedItemIds ?? []);
        await loyalty.SaveProgramAsync(program, ct);

        await audit.RecordAsync("Loyalty", "ProgrammeChanged", program.TenantId, oldValue: before,
            newValue: $"{(program.IsEnabled ? "on" : "off")}, {program.PointsPerEgp} pt/EGP, 1 pt = {program.PointValue} EGP", ct: ct);
        return Unit.Value;
    }
}

[RequiresPermission(Permissions.CustomersView)]
public sealed record GetLoyaltyProgramQuery : IQuery<LoyaltyProgramDto>;

internal sealed class GetLoyaltyProgramHandler(ILoyaltyRepository loyalty) : IRequestHandler<GetLoyaltyProgramQuery, LoyaltyProgramDto>
{
    public async Task<Result<LoyaltyProgramDto>> HandleAsync(GetLoyaltyProgramQuery q, CancellationToken ct)
    {
        var p = await loyalty.GetProgramAsync(ct);
        return new LoyaltyProgramDto(p.IsEnabled, p.PointsPerEgp, p.PrescriptionMultiplier, p.OverTheCounterMultiplier,
            p.ControlledMultiplier, p.PointValue, p.MinRedeemPoints, p.ExpiryMonths, p.Tiers, p.ExcludedItemIds.ToList());
    }
}

/// <summary>The customer's points history: earned, spent, expired, taken back by returns.</summary>
[RequiresPermission(Permissions.CustomersView)]
public sealed record GetLoyaltyHistoryQuery(int PatientId) : IQuery<IReadOnlyList<LoyaltyEntryDto>>;

internal sealed class GetLoyaltyHistoryHandler(ILoyaltyRepository loyalty)
    : IRequestHandler<GetLoyaltyHistoryQuery, IReadOnlyList<LoyaltyEntryDto>>
{
    public async Task<Result<IReadOnlyList<LoyaltyEntryDto>>> HandleAsync(GetLoyaltyHistoryQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<LoyaltyEntryDto>>.Success(await loyalty.GetEntriesAsync(q.PatientId, ct));
}

/// <summary>A manual correction of a customer's points, with a reason (audited).</summary>
[RequiresPermission(Permissions.LoyaltyManage)]
public sealed record AdjustLoyaltyPointsCommand(int PatientId, int Points, string Reason) : ICommand<int>;

internal sealed class AdjustLoyaltyPointsHandler(IPatientRepository patients, ILoyaltyRepository loyalty, IClock clock, IAuditTrail audit)
    : IRequestHandler<AdjustLoyaltyPointsCommand, int>
{
    public async Task<Result<int>> HandleAsync(AdjustLoyaltyPointsCommand c, CancellationToken ct)
    {
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);
        if (customer.IsAnonymised) return Error.Conflict("Customer.Anonymised", "This customer was anonymised.");

        var program = await loyalty.GetProgramAsync(ct);
        var account = await loyalty.GetAccountAsync(customer.Id, clock.UtcNow.AddYears(-1), ct);
        account.Adjust(c.Points, c.Reason, program.ExpiryFor(clock.Today));
        await loyalty.SaveAccountAsync(account, clock.UtcNow, ct);

        await audit.RecordAsync("Loyalty", "PointsAdjusted", customer.Id, newValue: c.Points.ToString("+0;-0"), reason: c.Reason, ct: ct);
        return account.Balance;
    }
}

/// <summary>Nightly: points past their expiry date are written off (CRM-04).</summary>
[NoUserRequired]
public sealed record ExpireLoyaltyPointsCommand : ICommand<int>;

internal sealed class ExpireLoyaltyPointsHandler(ILoyaltyRepository loyalty, IClock clock) : IRequestHandler<ExpireLoyaltyPointsCommand, int>
{
    public async Task<Result<int>> HandleAsync(ExpireLoyaltyPointsCommand c, CancellationToken ct) =>
        await loyalty.ExpirePointsAsync(clock.Today, clock.UtcNow, ct);
}

#endregion

#region Credit accounts (CRM-06)

/// <summary>Opens, changes or closes (null) a customer's credit account.</summary>
[RequiresPermission(Permissions.CreditManage)]
public sealed record SetCreditLimitCommand(int PatientId, decimal? Limit) : ICommand<Unit>;

internal sealed class SetCreditLimitHandler(IPatientRepository patients, ICustomerRepository customers, IAuditTrail audit)
    : IRequestHandler<SetCreditLimitCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(SetCreditLimitCommand c, CancellationToken ct)
    {
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);

        var before = customer.CreditLimit;
        customer.SetCreditLimit(c.Limit);
        await customers.SetCreditLimitAsync(customer.Id, customer.CreditLimit, ct);
        await audit.RecordAsync("Customers", "CreditLimitChanged", customer.Id, oldValue: before?.ToString("0.00") ?? "none",
            newValue: customer.CreditLimit?.ToString("0.00") ?? "none", ct: ct);
        return Unit.Value;
    }
}

/// <summary>
/// A payment towards the balance. Cash goes into the drawer of the cashier's open shift as a pay-in,
/// so the shift count still matches.
/// </summary>
[RequiresPermission(Permissions.CreditCollect)]
public sealed record CollectCreditPaymentCommand(int PatientId, int BranchId, decimal Amount, PaymentMethod Method, string? Reference)
    : ICommand<decimal>;

internal sealed class CollectCreditPaymentHandler(IPatientRepository patients, ICreditRepository credit, IShiftRepository shifts,
    ICurrentUser currentUser, IClock clock, IAuditTrail audit) : IRequestHandler<CollectCreditPaymentCommand, decimal>
{
    public async Task<Result<decimal>> HandleAsync(CollectCreditPaymentCommand c, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(c.BranchId)) return Errors.BranchNotAllowed;
        if (!Enum.IsDefined(c.Method)) return Error.Validation("Credit.Method", "The payment method is not valid.");

        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);

        var balance = await credit.GetBalanceAsync(customer.Id, ct);
        var entry = CustomerCredit.Collect(balance, c.Amount, c.Method, c.Reference);

        if (c.Method == PaymentMethod.Cash)
        {
            var shift = await shifts.GetOpenAsync(c.BranchId, currentUser.UserId, ct);
            if (shift is null) return Errors.ShiftNotOpen;
            await shifts.AddCashMovementAsync(shift.Id, CashMovementType.PayIn, -entry.Amount,
                $"Account payment: {customer.FullName} (#{customer.Id})", ct);
        }

        await credit.AddEntryAsync(customer.Id, c.BranchId, entry, clock.UtcNow, ct);
        await audit.RecordAsync("Customers", "CreditPayment", customer.Id, newValue: $"{-entry.Amount:0.00} EGP by {c.Method}",
            branchId: c.BranchId, ct: ct);
        return balance + entry.Amount;
    }
}

[RequiresPermission(Permissions.CreditManage)]
public sealed record AdjustCreditCommand(int PatientId, decimal Amount, string Reason) : ICommand<decimal>;

internal sealed class AdjustCreditHandler(IPatientRepository patients, ICreditRepository credit, IClock clock, IAuditTrail audit)
    : IRequestHandler<AdjustCreditCommand, decimal>
{
    public async Task<Result<decimal>> HandleAsync(AdjustCreditCommand c, CancellationToken ct)
    {
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);

        var entry = CustomerCredit.Adjust(c.Amount, c.Reason);
        var balance = await credit.GetBalanceAsync(customer.Id, ct);
        await credit.AddEntryAsync(customer.Id, null, entry, clock.UtcNow, ct);
        await audit.RecordAsync("Customers", "CreditAdjusted", customer.Id, newValue: $"{entry.Amount:+0.00;-0.00} EGP", reason: entry.Note, ct: ct);
        return balance + entry.Amount;
    }
}

/// <summary>CRM-06: the customer statement for a period, with the running balance.</summary>
[RequiresPermission(Permissions.CustomersView)]
public sealed record GetCreditStatementQuery(int PatientId, DateOnly From, DateOnly To) : IQuery<CreditStatementDto>;

internal sealed class GetCreditStatementHandler(IPatientRepository patients, ICreditRepository credit)
    : IRequestHandler<GetCreditStatementQuery, CreditStatementDto>
{
    public async Task<Result<CreditStatementDto>> HandleAsync(GetCreditStatementQuery q, CancellationToken ct)
    {
        if (q.To < q.From) return Error.Validation("Statement.Dates", "The end date is before the start date.");
        var customer = await patients.GetByIdAsync(q.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", q.PatientId);

        var (opening, lines) = await credit.GetStatementAsync(customer.Id, q.From, q.To, ct);
        var running = opening;
        foreach (var line in lines) line.Balance = running += line.Amount;

        return new CreditStatementDto(customer.Id, customer.FullName, customer.CreditLimit, q.From, q.To, opening, lines, running);
    }
}

/// <summary>Customers who owe money (or hold credit), largest balance first.</summary>
[RequiresPermission(Permissions.CreditCollect)]
public sealed record GetCreditBalancesQuery : IQuery<IReadOnlyList<CreditBalanceLine>>;

internal sealed class GetCreditBalancesHandler(ICreditRepository credit) : IRequestHandler<GetCreditBalancesQuery, IReadOnlyList<CreditBalanceLine>>
{
    public async Task<Result<IReadOnlyList<CreditBalanceLine>>> HandleAsync(GetCreditBalancesQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<CreditBalanceLine>>.Success(await credit.GetBalancesAsync(ct));
}

#endregion
