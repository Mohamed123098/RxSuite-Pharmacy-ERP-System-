using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Customers;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Rules;
using RxSuite.Domain.Sales;

namespace RxSuite.Application.Features.Sales;

// The customer's part of a sale and a return (BRD 8.11), kept out of the sale handler like the
// dispensing and insurance rules:
//   CRM-03  the receipt is linked to the customer (also through the prescription or insurance card)
//   CRM-04  points spent as a payment, points earned on what the customer paid, returns take them back
//   CRM-05  refill reminders from the prescription's dose
//   CRM-06  sales on the customer's account; refunds to the account (store credit)

#region Context and receipt

/// <summary>What the receipt shows about the customer.</summary>
public sealed record CustomerReceiptDto(int PatientId, string FullName, int PointsRedeemed, decimal PointsValue, int PointsEarned,
    int PointsBalance, decimal OnAccount, decimal AccountBalance);

internal sealed record CustomerContext(Patient Customer, LoyaltyProgram Program, LoyaltyAccount Account, decimal CreditBalance);

internal interface ICustomerAtTill
{
    /// <summary>Finds the sale's customer and loads points and account. Null when the sale has no customer.</summary>
    Task<Result<CustomerContext?>> PrepareAsync(CreateSaleCommand c, int? prescriptionPatientId, int? cardPatientId, CancellationToken ct);

    /// <summary>Checks the account payment and works out the points payment, if any.</summary>
    Result<TenderedPayment?> PrepareTender(CustomerContext? customer, CreateSaleCommand c, IReadOnlyList<TenderedPayment> tendered, decimal due);

    /// <summary>After the receipt is saved: points, account, refill reminders.</summary>
    Task<CustomerReceiptDto?> RecordSaleAsync(CustomerContext? customer, Sale sale, int redeemedPoints, DispensingPlan plan,
        IReadOnlyDictionary<int, Item> itemsById, CancellationToken ct);

    Error? CheckReturn(Sale sale, RefundMethod method);
    Task RecordReturnAsync(Sale sale, SaleReturn saleReturn, CancellationToken ct);
}

#endregion

#region Implementation

internal sealed class CustomerAtTill(IPatientRepository patients, ILoyaltyRepository loyalty, ICreditRepository credit,
    IMessagingRepository messaging, ICurrentUser currentUser, IClock clock, BusinessRules rules) : ICustomerAtTill
{
    #region Before the receipt

    public async Task<Result<CustomerContext?>> PrepareAsync(CreateSaleCommand c, int? prescriptionPatientId, int? cardPatientId,
        CancellationToken ct)
    {
        var usesAccount = c.RedeemPoints > 0 || c.Payments.Any(p => p.Method == PaymentMethod.CustomerCredit);
        var candidates = new[] { c.CustomerId, prescriptionPatientId, cardPatientId }.OfType<int>().Distinct().ToList();

        if (candidates.Count > 1)
            return Error.Validation("Customer.Mismatch", "The customer, the prescription and the insurance card must be the same person.");
        if (candidates.Count == 0)
            return usesAccount
                ? Error.Validation("Customer.Required", "Choose the customer to use their points or account.")
                : Result<CustomerContext?>.Success(null);

        var customer = await patients.GetByIdAsync(candidates[0], ct);
        if (customer is null) return Errors.NotFound("Customer", candidates[0]);
        if (customer.IsAnonymised)
            return c.CustomerId is not null || usesAccount
                ? Error.Conflict("Customer.Anonymised", "This customer was anonymised and can no longer be chosen.")
                : Result<CustomerContext?>.Success(null);

        var program = await loyalty.GetProgramAsync(ct);
        var account = await loyalty.GetAccountAsync(customer.Id, clock.UtcNow.AddYears(-1), ct);
        var balance = await credit.GetBalanceAsync(customer.Id, ct);
        return new CustomerContext(customer, program, account, balance);
    }

    public Result<TenderedPayment?> PrepareTender(CustomerContext? customer, CreateSaleCommand c, IReadOnlyList<TenderedPayment> tendered,
        decimal due)
    {
        if (tendered.Any(p => p.Method == PaymentMethod.LoyaltyPoints))
            return Error.Validation("Loyalty.PointsTendered", "Points are spent with \"redeemPoints\"; the system works out their value.");
        if (c.RedeemPoints < 0) return Error.Validation("Loyalty.Points", "Points cannot be negative.");

        // CRM-06: the account must have room for what is put on it.
        var onAccount = tendered.Where(p => p.Method == PaymentMethod.CustomerCredit).Sum(p => p.Amount);
        if (onAccount > 0 && customer is not null)
        {
            if (customer.Customer.CreditLimit is null && customer.CreditBalance >= 0)
                return Error.Conflict("Credit.NoAccount", $"{customer.Customer.FullName} has no credit account.");
            var available = CustomerCredit.Available(customer.Customer, customer.CreditBalance);
            if (onAccount > available)
                return Error.Conflict("Credit.LimitExceeded",
                    $"{customer.Customer.FullName} owes {customer.CreditBalance:0.00} EGP; at most {Math.Max(0, available):0.00} EGP more can go on the account.");
        }

        if (c.RedeemPoints == 0 || customer is null) return Result<TenderedPayment?>.Success(null);

        // CRM-04: points as a payment, worth the programme's point value.
        var program = customer.Program;
        if (!program.IsEnabled) return Error.Conflict("Loyalty.Disabled", "The points programme is not active.");
        if (c.RedeemPoints < program.MinRedeemPoints)
            return Error.Validation("Loyalty.Minimum", $"At least {program.MinRedeemPoints} points must be used at a time.");
        if (c.RedeemPoints > customer.Account.Balance)
            return Error.Conflict("Loyalty.Balance", $"The customer has only {customer.Account.Balance} points.");

        var value = program.ValueOf(c.RedeemPoints);
        if (value > due - onAccount)
            return Error.Validation("Loyalty.TooMany", $"{c.RedeemPoints} points are worth {value:0.00} EGP, more than the {due - onAccount:0.00} EGP left to pay.");

        return new TenderedPayment(PaymentMethod.LoyaltyPoints, value, $"{c.RedeemPoints} pts");
    }

    #endregion

    #region After the receipt

    public async Task<CustomerReceiptDto?> RecordSaleAsync(CustomerContext? context, Sale sale, int redeemedPoints, DispensingPlan plan,
        IReadOnlyDictionary<int, Item> itemsById, CancellationToken ct)
    {
        if (context is null) return null;
        var (customer, program, account, balance) = context;

        if (redeemedPoints > 0) account.Redeem(redeemedPoints, program.MinRedeemPoints, sale.Id);

        // Only the share the customer pays earns points: not the insurer's, not what points paid.
        var notPaidByCustomer = sale.Payments.Where(p => p.Method is PaymentMethod.InsuranceCredit or PaymentMethod.LoyaltyPoints).Sum(p => p.Amount);
        var paidShare = sale.Total == 0 ? 0 : (sale.Total - notPaidByCustomer) / sale.Total;
        var earned = program.PointsFor(sale.Lines.Select(l => new LoyaltyLine(l.ItemId, itemsById[l.ItemId].Category, l.LineTotal)),
            paidShare, program.TierFor(account.PointsEarnedLastYear));
        account.Earn(earned, sale.Id, program.ExpiryFor(clock.Today));
        if (account.NewEntries.Count > 0) await loyalty.SaveAccountAsync(account, clock.UtcNow, ct);

        var onAccount = sale.Payments.Where(p => p.Method == PaymentMethod.CustomerCredit).Sum(p => p.Amount);
        if (onAccount > 0)
        {
            await credit.AddEntryAsync(customer.Id, sale.BranchId, CustomerCredit.Charge(customer, balance, onAccount, sale.Id), clock.UtcNow, ct);
            balance += onAccount;
        }

        await RefillScheduling.ReplaceAsync(messaging, RemindersFor(customer, sale, plan, itemsById), ct);

        return new CustomerReceiptDto(customer.Id, customer.FullName, redeemedPoints, program.ValueOf(redeemedPoints), earned,
            account.Balance, onAccount, balance);
    }

    /// <summary>
    /// CRM-05: one reminder per dispensed medicine whose prescription gives a dose. Controlled medicines
    /// get none: they need a new prescription each time, and their names should not travel by WhatsApp.
    /// </summary>
    private IReadOnlyList<RefillReminder> RemindersFor(Patient customer, Sale sale, DispensingPlan plan, IReadOnlyDictionary<int, Item> itemsById)
    {
        if (plan.Dispense is not { } dispense || plan.Prescription is not { } prescription) return [];

        return dispense.Lines
            .Where(l => l.PrescriptionLineNumber is not null && !itemsById[l.ItemId].IsControlled)
            .GroupBy(l => l.ItemId)
            .Select(g =>
            {
                var rxLine = prescription.Lines.First(p => p.LineNumber == g.First().PrescriptionLineNumber);
                return (ItemId: g.Key, Days: RefillReminder.DaysOfSupplyFor(g.Sum(l => l.BaseUnits), rxLine.DoseUnits, rxLine.FrequencyPerDay));
            })
            .Where(x => x.Days is not null)
            .Select(x => RefillReminder.Schedule(currentUser.TenantId, customer.Id, x.ItemId, sale.BranchId, sale.Id, clock.Today, x.Days!.Value,
                rules.Customers.RefillReminderLeadDays))
            .ToList();
    }

    #endregion

    #region Returns

    /// <summary>What points or the account paid does not leave the drawer as cash: it goes back to the account.</summary>
    public Error? CheckReturn(Sale sale, RefundMethod method)
    {
        if (sale.Payments.Any(p => p.Method is PaymentMethod.LoyaltyPoints or PaymentMethod.CustomerCredit) && method != RefundMethod.StoreCredit)
            return Errors.CustomerAccountReturn;
        if (method == RefundMethod.StoreCredit && sale.PatientId is null) return Errors.StoreCreditNeedsCustomer;
        return null;
    }

    public async Task RecordReturnAsync(Sale sale, SaleReturn saleReturn, CancellationToken ct)
    {
        if (sale.PatientId is not { } patientId) return;

        // The returned share of the points the sale earned is taken back.
        var (earned, notYetReversed) = await loyalty.GetSalePointsAsync(sale.Id, ct);
        var toReverse = Math.Min(notYetReversed, (int)Math.Round(earned * saleReturn.RefundTotal / sale.Total, MidpointRounding.AwayFromZero));
        if (toReverse > 0)
        {
            var account = await loyalty.GetAccountAsync(patientId, clock.UtcNow.AddYears(-1), ct);
            account.ReverseForReturn(toReverse, sale.Id, saleReturn.Id);
            if (account.NewEntries.Count > 0) await loyalty.SaveAccountAsync(account, clock.UtcNow, ct);
        }

        if (saleReturn.RefundMethod == RefundMethod.StoreCredit)
            await credit.AddEntryAsync(patientId, sale.BranchId, CustomerCredit.Refund(saleReturn.RefundTotal, sale.Id, saleReturn.Id),
                clock.UtcNow, ct);
    }

    #endregion
}

#endregion
