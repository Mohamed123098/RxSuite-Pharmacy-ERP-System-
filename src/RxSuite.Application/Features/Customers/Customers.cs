using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Identity;

namespace RxSuite.Application.Features.Customers;

// USE CASES (BRD 8.11): the customer profile and consents (CRM-01, CRM-02), finding a customer at the
// counter (US-CRM-1), purchase history across branches (CRM-03) and health data kept to pharmacists
// and the owner (BR-CRM-2).

#region Requests

public sealed record ConsentRequest(ConsentType Type, bool Granted, ConsentChannel Channel);

#endregion

#region Commands: register and update a customer (CRM-01, CRM-02)

/// <summary>The counter registers a customer: profile and the consents given there. Health data is added by a pharmacist.</summary>
[RequiresPermission(Permissions.CustomersManage)]
public sealed record CreateCustomerCommand(string FullName, string? Mobile, Gender Gender = Gender.Unspecified, DateOnly? BirthDate = null,
    string? NationalId = null, string? Address = null, string? Notes = null, IReadOnlyList<ConsentRequest>? Consents = null)
    : ICommand<int>;

internal sealed class CreateCustomerHandler(IPatientRepository patients, ICustomerRepository customers, ICurrentUser currentUser,
    IClock clock, IAuditTrail audit) : IRequestHandler<CreateCustomerCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreateCustomerCommand c, CancellationToken ct)
    {
        var customer = Patient.Create(currentUser.TenantId, c.FullName, c.NationalId, c.Mobile, c.BirthDate, [], clock.Today);
        customer.UpdateProfile(c.FullName, c.Mobile, c.Gender, c.BirthDate, c.NationalId, c.Address, c.Notes, clock.Today);

        var duplicate = await CustomerChecks.DuplicateAsync(customer, null, patients, customers, ct);
        if (duplicate is not null) return duplicate;

        var id = await patients.AddAsync(customer, ct);
        foreach (var consent in c.Consents ?? [])
            if (customer.RecordConsent(consent.Type, consent.Granted, consent.Channel, currentUser.UserId, clock.UtcNow) is { } recorded)
                await customers.AddConsentAsync(id, recorded, ct);

        await audit.RecordAsync("Customers", "CustomerCreated", id, ct: ct);
        return id;
    }
}

[RequiresPermission(Permissions.CustomersManage)]
public sealed record UpdateCustomerCommand(int PatientId, string FullName, string? Mobile, Gender Gender, DateOnly? BirthDate,
    string? NationalId, string? Address, string? Notes) : ICommand<Unit>;

internal sealed class UpdateCustomerHandler(IPatientRepository patients, ICustomerRepository customers, IClock clock, IAuditTrail audit)
    : IRequestHandler<UpdateCustomerCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(UpdateCustomerCommand c, CancellationToken ct)
    {
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);

        var oldNationalId = customer.NationalId;
        customer.UpdateProfile(c.FullName, c.Mobile, c.Gender, c.BirthDate, c.NationalId, c.Address, c.Notes, clock.Today);

        var duplicate = await CustomerChecks.DuplicateAsync(customer, oldNationalId, patients, customers, ct);
        if (duplicate is not null) return duplicate;

        await customers.UpdateProfileAsync(customer, ct);
        await audit.RecordAsync("Customers", "CustomerUpdated", customer.Id, ct: ct);
        return Unit.Value;
    }
}

/// <summary>CRM-02: a consent given or withdrawn, with the channel. Returns false when nothing changed.</summary>
[RequiresPermission(Permissions.CustomersManage)]
public sealed record RecordConsentCommand(int PatientId, ConsentType Type, bool Granted, ConsentChannel Channel) : ICommand<bool>;

internal sealed class RecordConsentHandler(IPatientRepository patients, ICustomerRepository customers, ICurrentUser currentUser,
    IClock clock, IAuditTrail audit) : IRequestHandler<RecordConsentCommand, bool>
{
    public async Task<Result<bool>> HandleAsync(RecordConsentCommand c, CancellationToken ct)
    {
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);

        var consent = customer.RecordConsent(c.Type, c.Granted, c.Channel, currentUser.UserId, clock.UtcNow);
        if (consent is null) return false;

        await customers.AddConsentAsync(customer.Id, consent, ct);
        await audit.RecordAsync("Customers", c.Granted ? "ConsentGiven" : "ConsentWithdrawn", customer.Id,
            newValue: $"{c.Type} via {c.Channel}", ct: ct);
        return true;
    }
}

internal static class CustomerChecks
{
    /// <summary>CRM-01: one customer per mobile, one per national ID.</summary>
    public static async Task<Error?> DuplicateAsync(Patient customer, string? previousNationalId, IPatientRepository patients,
        ICustomerRepository customers, CancellationToken ct)
    {
        if (customer.Mobile is { } mobile && await customers.GetIdByMobileAsync(mobile, ct) is { } owner && owner != customer.Id)
            return Error.Conflict("Customer.MobileExists", "Another customer already has this mobile number.");
        if (customer.NationalId is { } nationalId && nationalId != previousNationalId && await patients.NationalIdExistsAsync(nationalId, ct))
            return Error.Conflict("Patient.Exists", "A customer with this national ID is already registered.");
        return null;
    }
}

#endregion

#region Commands: long-term conditions (CRM-01, BR-CRM-2)

[RequiresPermission(Permissions.CustomersHealth)]
public sealed record AddChronicConditionCommand(int PatientId, string ConditionCode, string? Note) : ICommand<Unit>;

internal sealed class AddChronicConditionHandler(IPatientRepository patients, ICustomerRepository customers, IAuditTrail audit)
    : IRequestHandler<AddChronicConditionCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(AddChronicConditionCommand c, CancellationToken ct)
    {
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);
        if (!customer.AddCondition(c.ConditionCode, c.Note)) return Unit.Value;

        await customers.SaveConditionsAsync(customer.Id, customer.Conditions, ct);
        await audit.RecordAsync("Customers", "ConditionRecorded", customer.Id, newValue: customer.Conditions[^1].ConditionCode, ct: ct);
        return Unit.Value;
    }
}

[RequiresPermission(Permissions.CustomersHealth)]
public sealed record RemoveChronicConditionCommand(int PatientId, string ConditionCode) : ICommand<Unit>;

internal sealed class RemoveChronicConditionHandler(IPatientRepository patients, ICustomerRepository customers, IAuditTrail audit)
    : IRequestHandler<RemoveChronicConditionCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RemoveChronicConditionCommand c, CancellationToken ct)
    {
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);
        if (!customer.RemoveCondition(c.ConditionCode)) return Unit.Value;

        await customers.SaveConditionsAsync(customer.Id, customer.Conditions, ct);
        await audit.RecordAsync("Customers", "ConditionRemoved", customer.Id, oldValue: c.ConditionCode.Trim().ToUpperInvariant(), ct: ct);
        return Unit.Value;
    }
}

#endregion

#region Queries: find, profile, history (US-CRM-1, CRM-03, BR-CRM-2)

/// <summary>US-CRM-1: the cashier types a mobile (or a name) and picks the customer.</summary>
[RequiresPermission(Permissions.CustomersView)]
public sealed record FindCustomersQuery(string Term) : IQuery<IReadOnlyList<CustomerSummaryDto>>;

internal sealed class FindCustomersHandler(ICustomerRepository customers) : IRequestHandler<FindCustomersQuery, IReadOnlyList<CustomerSummaryDto>>
{
    public async Task<Result<IReadOnlyList<CustomerSummaryDto>>> HandleAsync(FindCustomersQuery q, CancellationToken ct)
    {
        var term = q.Term?.Trim() ?? string.Empty;
        if (term.Length < 3) return Error.Validation("Customer.SearchTerm", "Type at least three characters of a mobile, a name or a national ID.");

        // "+20 100 123" and "0100123" find the same customer: digits are searched the way mobiles are stored.
        var digits = new string(term.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length >= 3 && digits.Length == term.Count(ch => !char.IsWhiteSpace(ch) && ch is not '+' and not '-'))
            term = digits.StartsWith("0020") ? "0" + digits[4..] : digits.StartsWith("20") && digits.Length > 2 ? "0" + digits[2..] : digits;

        return Result<IReadOnlyList<CustomerSummaryDto>>.Success(await customers.FindAsync(term, ct));
    }
}

/// <summary>The customer profile: points and tier, account, consents; allergies and conditions only for pharmacists and the owner.</summary>
[RequiresPermission(Permissions.CustomersView)]
public sealed record GetCustomerQuery(int PatientId) : IQuery<CustomerProfileDto>;

internal sealed class GetCustomerHandler(IPatientRepository patients, ILoyaltyRepository loyalty, ICreditRepository credit,
    ICurrentUser currentUser, IClock clock) : IRequestHandler<GetCustomerQuery, CustomerProfileDto>
{
    public async Task<Result<CustomerProfileDto>> HandleAsync(GetCustomerQuery q, CancellationToken ct)
    {
        var c = await patients.GetByIdAsync(q.PatientId, ct);
        if (c is null) return Errors.NotFound("Customer", q.PatientId);

        var program = await loyalty.GetProgramAsync(ct);
        var account = await loyalty.GetAccountAsync(c.Id, clock.UtcNow.AddYears(-1), ct);
        var tier = program.TierFor(account.PointsEarnedLastYear);
        var next = program.Tiers.FirstOrDefault(t => t.MinPointsPerYear > account.PointsEarnedLastYear);
        var balance = await credit.GetBalanceAsync(c.Id, ct);

        // BR-CRM-2: health information is visible only to the pharmacist and owner roles.
        var health = currentUser.Has(Permissions.CustomersHealth) ? new CustomerHealthDto(c.Allergies, c.Conditions) : null;

        return new CustomerProfileDto(c.Id, c.FullName, c.Mobile, c.Gender, c.BirthDate, c.NationalId, c.Address, c.Notes, c.IsAnonymised,
            c.Consents,
            new CustomerLoyaltyDto(program.IsEnabled, account.Balance, program.ValueOf(account.Balance), tier?.Name,
                account.PointsEarnedLastYear, next?.Name, next is null ? null : next.MinPointsPerYear - account.PointsEarnedLastYear),
            new CustomerCreditDto(c.CreditLimit, balance, CustomerCredit.Available(c, balance)),
            health);
    }
}

/// <summary>CRM-03: what the customer bought, in every branch, newest first.</summary>
[RequiresPermission(Permissions.CustomersView)]
public sealed record GetPurchaseHistoryQuery(int PatientId, DateOnly? From = null, DateOnly? To = null)
    : IQuery<IReadOnlyList<PurchaseHistoryLine>>;

internal sealed class GetPurchaseHistoryHandler(ICustomerRepository customers)
    : IRequestHandler<GetPurchaseHistoryQuery, IReadOnlyList<PurchaseHistoryLine>>
{
    public async Task<Result<IReadOnlyList<PurchaseHistoryLine>>> HandleAsync(GetPurchaseHistoryQuery q, CancellationToken ct) =>
        q.To < q.From
            ? Error.Validation("History.Dates", "The end date is before the start date.")
            : Result<IReadOnlyList<PurchaseHistoryLine>>.Success(await customers.GetPurchaseHistoryAsync(q.PatientId, q.From, q.To, ct));
}

/// <summary>CRM-02: every consent decision with its date and channel.</summary>
[RequiresPermission(Permissions.CustomersView)]
public sealed record GetConsentHistoryQuery(int PatientId) : IQuery<IReadOnlyList<PatientConsent>>;

internal sealed class GetConsentHistoryHandler(ICustomerRepository customers)
    : IRequestHandler<GetConsentHistoryQuery, IReadOnlyList<PatientConsent>>
{
    public async Task<Result<IReadOnlyList<PatientConsent>>> HandleAsync(GetConsentHistoryQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<PatientConsent>>.Success(await customers.GetConsentHistoryAsync(q.PatientId, ct));
}

#endregion
