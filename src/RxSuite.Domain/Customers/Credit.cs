using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Sales;

namespace RxSuite.Domain.Customers;

// BRD 8.11 CRM-06 "Credit accounts with limit, statement and payment collection". The balance is
// what the customer owes; a negative balance is money the pharmacy owes the customer (a refund to
// the account), which they can spend at the counter.

public enum CreditEntryType : byte { Charge = 1, Payment = 2, Refund = 3, Adjustment = 4 }

/// <summary>One line of the customer's statement. A positive amount raises what they owe.</summary>
public sealed record CreditEntry(CreditEntryType Type, decimal Amount, long? SaleId, long? SaleReturnId, PaymentMethod? Method,
    string? Reference, string? Note);

/// <summary>DOMAIN SERVICE. The rules of the account; the balance comes from the statement.</summary>
public static class CustomerCredit
{
    /// <summary>What the customer can still put on the account: the unused limit, plus any credit in their favour.</summary>
    public static decimal Available(Patient customer, decimal balance) => Money.Round((customer.CreditLimit ?? 0) - balance);

    /// <summary>A sale put on the account (payment method "customer credit").</summary>
    public static CreditEntry Charge(Patient customer, decimal balance, decimal amount, long saleId)
    {
        if (customer.IsAnonymised) throw new DomainException("This customer was anonymised.");
        if (customer.CreditLimit is null && balance >= 0)
            throw new DomainException($"{customer.FullName} has no credit account.");
        if (amount > Available(customer, balance))
            throw new DomainException($"Credit limit reached: {customer.FullName} owes {balance:0.00} EGP and can add up to {Math.Max(0, Available(customer, balance)):0.00} EGP.");

        return new CreditEntry(CreditEntryType.Charge, Money.Round(amount), saleId, null, null, null, null);
    }

    /// <summary>Money the customer pays towards the balance. More than they owe is not taken.</summary>
    public static CreditEntry Collect(decimal balance, decimal amount, PaymentMethod method, string? reference)
    {
        if (amount <= 0) throw new DomainException("The amount must be greater than zero.");
        if (amount > balance) throw new DomainException($"The customer owes {Math.Max(0, balance):0.00} EGP; collect no more than that.");
        if (method is PaymentMethod.InsuranceCredit or PaymentMethod.LoyaltyPoints or PaymentMethod.CustomerCredit)
            throw new DomainException("A balance is paid with cash, card or a transfer.");

        return new CreditEntry(CreditEntryType.Payment, -Money.Round(amount), null, null, method, reference?.Trim(), null);
    }

    /// <summary>A return refunded to the account instead of cash.</summary>
    public static CreditEntry Refund(decimal amount, long saleId, long saleReturnId) =>
        new(CreditEntryType.Refund, -Money.Round(amount), saleId, saleReturnId, null, null, null);

    /// <summary>A correction by the owner or accountant, with a reason.</summary>
    public static CreditEntry Adjust(decimal amount, string reason)
    {
        if (amount == 0) throw new DomainException("The adjustment cannot be zero.");
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("The reason for the adjustment is required.");
        return new CreditEntry(CreditEntryType.Adjustment, Money.Round(amount), null, null, null, null, reason.Trim());
    }
}
