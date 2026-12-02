using RxSuite.Domain.Catalog;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Sales;

namespace RxSuite.Application.Features.Customers;

// Read models of BRD 8.11, as the stored procedures return them.

#region Customers (CRM-01, CRM-03)

/// <summary>US-CRM-1: one row of the counter's "find customer" list.</summary>
public sealed class CustomerSummaryDto
{
    public int Id { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Mobile { get; set; }
    public Gender Gender { get; set; }
    public DateOnly? BirthDate { get; set; }
    public int PointsBalance { get; set; }
    public decimal CreditBalance { get; set; }
    public DateTime? LastVisitUtc { get; set; }
}

/// <summary>CRM-03: one purchased line, from any branch.</summary>
public sealed class PurchaseHistoryLine
{
    public long SaleId { get; set; }
    public DateTime SoldAtUtc { get; set; }
    public string BranchName { get; set; } = string.Empty;
    public int ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public UnitType UnitType { get; set; }
    public int Quantity { get; set; }
    public int ReturnedQuantity { get; set; }
    public decimal LineTotal { get; set; }
}

/// <summary>Health data, present only for pharmacists and the owner (BR-CRM-2).</summary>
public sealed record CustomerHealthDto(IReadOnlyList<PatientAllergy> Allergies, IReadOnlyList<PatientCondition> Conditions);

public sealed record CustomerLoyaltyDto(bool ProgrammeEnabled, int Balance, decimal BalanceValue, string? Tier, int PointsEarnedLastYear,
    string? NextTier, int? PointsToNextTier);

public sealed record CustomerCreditDto(decimal? Limit, decimal Balance, decimal Available);

/// <summary>The customer profile screen. Health is null for users without "customers.health".</summary>
public sealed record CustomerProfileDto(int Id, string FullName, string? Mobile, Gender Gender, DateOnly? BirthDate, string? NationalId,
    string? Address, string? Notes, bool IsAnonymised, IReadOnlyList<PatientConsent> Consents, CustomerLoyaltyDto Loyalty,
    CustomerCreditDto Credit, CustomerHealthDto? Health);

#endregion

#region Loyalty (CRM-04)

public sealed class LoyaltyEntryDto
{
    public long Id { get; set; }
    public LoyaltyEntryType Type { get; set; }
    public int Points { get; set; }
    public long? SaleId { get; set; }
    public long? SaleReturnId { get; set; }
    public DateOnly? ExpiresOn { get; set; }
    public int? RemainingPoints { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

#endregion

#region Credit (CRM-06)

public sealed class CreditStatementLine
{
    public long Id { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public CreditEntryType Type { get; set; }
    public decimal Amount { get; set; }
    public long? SaleId { get; set; }
    public long? SaleReturnId { get; set; }
    public PaymentMethod? Method { get; set; }
    public string? Reference { get; set; }
    public string? Note { get; set; }
    public string BranchName { get; set; } = string.Empty;

    /// <summary>What the customer owed after this line (worked out by the statement query).</summary>
    public decimal Balance { get; set; }
}

public sealed record CreditStatementDto(int PatientId, string FullName, decimal? Limit, DateOnly From, DateOnly To,
    decimal OpeningBalance, IReadOnlyList<CreditStatementLine> Lines, decimal ClosingBalance);

/// <summary>Who owes the pharmacy, and how much.</summary>
public sealed class CreditBalanceLine
{
    public int PatientId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Mobile { get; set; }
    public decimal? CreditLimit { get; set; }
    public decimal Balance { get; set; }
    public DateTime? LastPaymentUtc { get; set; }
}

#endregion

#region Reminders, messages, campaigns (CRM-05, CRM-07)

public sealed class RefillReminderDto
{
    public long Id { get; set; }
    public int PatientId { get; set; }
    public string PatientName { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string BranchName { get; set; } = string.Empty;
    public DateOnly DispensedOn { get; set; }
    public int DaysOfSupply { get; set; }
    public DateOnly RunsOutOn { get; set; }
    public DateOnly DueOn { get; set; }
    public RefillReminderStatus Status { get; set; }
    public string? Note { get; set; }
}

/// <summary>A reminder that is due, with what the sending job needs to know about the customer.</summary>
public sealed record DueReminder(RefillReminder Reminder, string PatientName, string? Mobile, bool HasConsent, bool IsAnonymised,
    string ItemName);

public sealed class CampaignDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public MessageChannel Channel { get; set; }
    public CampaignStatus Status { get; set; }
    public string? ConditionCode { get; set; }
    public int? InactiveDays { get; set; }
    public int? BranchId { get; set; }
    public string? TierName { get; set; }
    public int MatchedCount { get; set; }
    public int RecipientCount { get; set; }
    public int MessagesSent { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? SentAtUtc { get; set; }
}

#endregion
