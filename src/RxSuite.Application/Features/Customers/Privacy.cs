using System.Text.Json;
using System.Text.Json.Serialization;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Clinical;
using RxSuite.Application.Features.Controlled;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;

namespace RxSuite.Application.Features.Customers;

// USE CASES (BRD 8.11 CRM-08, US-CRM-4, BR-CRM-3): data subject requests. Both are audited.

#region Export

/// <summary>Everything the pharmacy holds about the customer, as one readable JSON file.</summary>
public sealed record CustomerDataExport(DateTime ExportedAtUtc, object Profile, IReadOnlyList<PatientAllergy> Allergies,
    IReadOnlyList<PatientCondition> Conditions, IReadOnlyList<PatientConsent> ConsentHistory, IReadOnlyList<InsuranceCardDto> InsuranceCards,
    IReadOnlyList<PurchaseHistoryLine> Purchases, IReadOnlyList<MedicationHistoryLine> Medications, IReadOnlyList<LoyaltyEntryDto> Points,
    CreditStatementDto? Account);

[RequiresPermission(Permissions.PrivacyRequests)]
public sealed record ExportCustomerDataQuery(int PatientId) : IQuery<ExportedFile>;

internal sealed class ExportCustomerDataHandler(IPatientRepository patients, ICustomerRepository customers, IInsuranceRepository insurance,
    ILoyaltyRepository loyalty, ICreditRepository credit, IClock clock, IAuditTrail audit) : IRequestHandler<ExportCustomerDataQuery, ExportedFile>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping   // Arabic stays readable
    };

    public async Task<Result<ExportedFile>> HandleAsync(ExportCustomerDataQuery q, CancellationToken ct)
    {
        var c = await patients.GetByIdAsync(q.PatientId, ct);
        if (c is null) return Errors.NotFound("Customer", q.PatientId);

        var (opening, lines) = await credit.GetStatementAsync(c.Id, DateOnly.MinValue, clock.Today, ct);
        var running = opening;
        foreach (var line in lines) line.Balance = running += line.Amount;

        var export = new CustomerDataExport(clock.UtcNow,
            new { c.Id, c.FullName, c.Mobile, c.Gender, c.BirthDate, c.NationalId, c.Address, c.Notes, c.CreditLimit, c.IsAnonymised },
            c.Allergies, c.Conditions, await customers.GetConsentHistoryAsync(c.Id, ct), await insurance.GetCardsByPatientAsync(c.Id, ct),
            await customers.GetPurchaseHistoryAsync(c.Id, null, null, ct), await patients.GetMedicationHistoryAsync(c.Id, ct),
            await loyalty.GetEntriesAsync(c.Id, ct),
            lines.Count == 0 ? null : new CreditStatementDto(c.Id, c.FullName, c.CreditLimit, DateOnly.MinValue, clock.Today, 0, lines, running));

        await audit.RecordAsync("Customers", "CustomerDataExported", c.Id, ct: ct);
        return new ExportedFile($"customer-{c.Id}-{clock.Today:yyyyMMdd}.json", "application/json",
            JsonSerializer.SerializeToUtf8Bytes(export, Json));
    }
}

#endregion

#region Anonymise

/// <summary>
/// US-CRM-4 / BR-CRM-3: the customer's personal and health data are removed; receipts, prescriptions
/// and the controlled register keep their own records for accounting and the law. Refused while the
/// account has a balance or an insurer still owes for the customer's sales.
/// </summary>
[RequiresPermission(Permissions.PrivacyRequests)]
public sealed record AnonymiseCustomerCommand(int PatientId, string Reason) : ICommand<Unit>;

internal sealed class AnonymiseCustomerHandler(IPatientRepository patients, ICustomerRepository customers, ICreditRepository credit,
    IPrescriptionImageStore documents, ICurrentUser currentUser, IClock clock, IAuditTrail audit) : IRequestHandler<AnonymiseCustomerCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(AnonymiseCustomerCommand c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.Reason)) return Error.Validation("Privacy.Reason", "Record the customer's request (date, channel).");

        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null) return Errors.NotFound("Customer", c.PatientId);

        var balance = await credit.GetBalanceAsync(customer.Id, ct);
        if (balance != 0)
            return Error.Conflict("Privacy.OpenBalance", $"Settle the account first: the balance is {balance:0.00} EGP.");
        if (await customers.HasOpenInsuranceClaimsAsync(customer.Id, ct))
            return Error.Conflict("Privacy.OpenClaims", "An insurer still has to answer for this customer's sales; anonymise after the claims are settled.");

        var keys = await customers.GetDocumentKeysAsync(customer.Id, ct);
        var withdrawn = customer.Anonymise(currentUser.UserId, clock.UtcNow);
        await customers.AnonymiseAsync(customer, withdrawn, ct);
        await audit.RecordAsync("Customers", "CustomerAnonymised", customer.Id, reason: c.Reason.Trim(), ct: ct);

        // Last, so a database error above leaves the documents in place.
        foreach (var key in keys) await documents.DeleteAsync(customer.TenantId, key, ct);
        return Unit.Value;
    }
}

#endregion
