using RxSuite.Domain.Customers;
namespace RxSuite.Domain.Rules;

/// <summary>
/// Every configurable number the BRD names, in one place. Bound from the "BusinessRules" section
/// of appsettings.json (OPTIONS pattern), so changing a rule is a configuration change.
/// The BRD wants several of these per tenant; this version keeps them per installation.
/// </summary>
public sealed class BusinessRules
{
    public const string SectionName = "BusinessRules";

    public SubscriptionRules Subscription { get; init; } = new();
    public SecurityRules Security { get; init; } = new();
    public InventoryRules Inventory { get; init; } = new();
    public PurchasingRules Purchasing { get; init; } = new();
    public PosRules Pos { get; init; } = new();
    public ClinicalRules Clinical { get; init; } = new();
    public ControlledRules Controlled { get; init; } = new();
    public CustomerRules Customers { get; init; } = new();
    public OnlineRules Online { get; init; } = new();
    public HospitalRules Hospital { get; init; } = new();
    public ForecastingRules Forecasting { get; init; } = new();
    public IntegrationRules Integrations { get; init; } = new();
}

#region Subscription (BRD 8.1)

public sealed class SubscriptionRules
{
    /// <summary>SUB-04: 14-day free trial.</summary>
    public int TrialDays { get; init; } = 14;
    public int TrialMaxBranches { get; init; } = 2;
    public int TrialMaxUsers { get; init; } = 5;

    /// <summary>Code of the plan whose features the trial runs on (SUB-04: Pro).</summary>
    public string TrialPlanCode { get; init; } = "PRO";

    /// <summary>BR-SUB-4: days after a failed renewal before the tenant becomes read-only.</summary>
    public int GraceDays { get; init; } = 7;

    /// <summary>BR-SUB-3: yearly billing = 10 x monthly price.</summary>
    public int YearlyPriceMultiplier { get; init; } = 10;
}

#endregion

#region Security (BRD 8.2)

public sealed class SecurityRules
{
    /// <summary>USR-04: minimum password length; letters and numbers are always required.</summary>
    public int MinPasswordLength { get; init; } = 8;
    public int MaxFailedLogins { get; init; } = 5;
    public int LockoutMinutes { get; init; } = 15;
}

#endregion

#region Inventory (BRD 8.4)

public sealed class InventoryRules
{
    /// <summary>INV-07: batches expiring within this many days appear on the near-expiry board.</summary>
    public int NearExpiryDays { get; init; } = 90;

    /// <summary>BR-INV-3: a stock reduction worth more than this needs manager approval.</summary>
    public decimal AdjustmentApprovalLimit { get; init; } = 1000m;
}

#endregion

#region Purchasing (BRD 8.5)

public sealed class PurchasingRules
{
    /// <summary>PUR-04 / AC-PUR-1: orders above this value wait for approval.</summary>
    public decimal OrderApprovalLimit { get; init; } = 20000m;

    /// <summary>PUR-07: receiving an item that expires sooner than this needs a reason.</summary>
    public int MinimumShelfLifeMonths { get; init; } = 6;
}

#endregion

#region Point of sale (BRD 8.3)

public sealed class PosRules
{
    /// <summary>BR-POS-3: strip and unit prices are rounded to this step.</summary>
    public decimal UnitPriceRounding { get; init; } = 0.25m;

    /// <summary>Returns flow: days after the sale in which a return is accepted.</summary>
    public int ReturnPolicyDays { get; init; } = 14;

    /// <summary>Shift flow: a cash variance above this needs a manager's sign-off.</summary>
    public decimal ShiftVarianceTolerance { get; init; } = 50m;

    /// <summary>BR-POS-6: from this receipt total the buyer's national ID and name are required.</summary>
    public decimal BuyerIdentificationThreshold { get; init; } = 150000m;
}

#endregion

#region Prescriptions (BRD 8.6)

public sealed class ClinicalRules
{
    /// <summary>
    /// BR-RX-1: lets a pharmacist sell an Rx-only item before the prescription is recorded. Off by
    /// default. Never applies to controlled items (CTL-03).
    /// </summary>
    public bool AllowRecordPrescriptionLater { get; init; }

    /// <summary>RX-02: medicines dispensed to the patient within this many days count as current medication.</summary>
    public int CurrentMedicationDays { get; init; } = 30;

    /// <summary>RX-05: largest prescription image accepted.</summary>
    public int MaxImageBytes { get; init; } = 5 * 1024 * 1024;
}

#endregion

#region Controlled drugs (BRD 8.7)

public sealed class ControlledRules
{
    /// <summary>CTL-06: a balance check is due when the last one is older than this.</summary>
    public int BalanceCheckIntervalDays { get; init; } = 7;

    /// <summary>CTL-08: the period the per-patient limit is counted over.</summary>
    public int PatientLimitWindowDays { get; init; } = 30;
}

#endregion

#region Customers, loyalty and online orders (BRD 8.11, 8.12)

public sealed class CustomerRules
{
    /// <summary>AC-CRM-1: the refill reminder goes this many days before the medicine runs out.</summary>
    public int RefillReminderLeadDays { get; init; } = 5;

    /// <summary>The refill reminder text: {name}, {item}, {date} (the day it runs out) and {link}.</summary>
    public string RefillReminderTemplate { get; init; } =
        "{name}، دواء {item} هيخلص يوم {date}. تقدر تطلبه تاني من هنا: {link}";

    /// <summary>CRM-05: the reorder link; {0} is the reminder number. The page itself comes with online orders (8.12).</summary>
    public string ReorderLinkTemplate { get; init; } = "https://shop.rxsuite.app/reorder/{0}";

    public MessageChannel ReminderChannel { get; init; } = MessageChannel.WhatsApp;

    /// <summary>Messages leave only between these Cairo hours, so nobody is woken up.</summary>
    public int SendFromHour { get; init; } = 9;
    public int SendUntilHour { get; init; } = 21;

    /// <summary>A message is given up after this many failed attempts.</summary>
    public int MessageMaxAttempts { get; init; } = 5;

    /// <summary>How long a message waits before trying again when its pharmacy has no provider for the channel yet.</summary>
    public int UnconfiguredRetryMinutes { get; init; } = 30;
}

/// <summary>BRD 8.12 online orders.</summary>
public sealed class OnlineRules
{
    /// <summary>ONL-04 SLA timers, in minutes: a new order priced, a confirmed one started, prepared, sent out.</summary>
    public int QuoteSlaMinutes { get; init; } = 15;
    public int StartSlaMinutes { get; init; } = 10;
    public int PrepareSlaMinutes { get; init; } = 30;
    public int DispatchSlaMinutes { get; init; } = 15;

    /// <summary>US-ONL-2: the patient's tracking page; {0} is the order's secret token.</summary>
    public string TrackingLinkTemplate { get; init; } = "https://shop.rxsuite.app/track/{0}";

    /// <summary>Most prescription images on one order.</summary>
    public int MaxRxImages { get; init; } = 5;
}

/// <summary>BRD 8.13 hospital inpatient pharmacy.</summary>
public sealed class HospitalRules
{
    /// <summary>BR-HSP-1: a STAT order issued before verification must be verified within this many minutes.</summary>
    public int StatVerificationMinutes { get; init; } = 60;

    /// <summary>HSP-04: the hours a ward cart covers.</summary>
    public int CartHours { get; init; } = 24;
}

/// <summary>BRD 8.16 notifications and integrations.</summary>
public sealed class IntegrationRules
{
    /// <summary>BR-INT-2: the plans with the public API, and each one's requests per minute per tenant.</summary>
    public IReadOnlyDictionary<string, int> ApiRequestsPerMinute { get; init; } = new Dictionary<string, int> { ["PRO"] = 120, ["ENTERPRISE"] = 600 };

    /// <summary>INT-09: lifetime of an API access token.</summary>
    public int ApiTokenMinutes { get; init; } = 60;

    /// <summary>INT-10: rows in one import file.</summary>
    public int MaxImportRows { get; init; } = 5000;
}

/// <summary>BRD 8.15 demand forecasting and reorder suggestions.</summary>
public sealed class ForecastingRules
{
    /// <summary>BR-AI-1: weeks of sales history a branch needs before forecasts are used; below it, min/max.</summary>
    public int MinHistoryWeeks { get; init; } = 8;

    /// <summary>AI-01: weeks forecast ahead (4 to 12).</summary>
    public int HorizonWeeks { get; init; } = 12;

    /// <summary>Weeks of history read (two years, so each month and event is seen twice).</summary>
    public int MaxHistoryWeeks { get; init; } = 104;

    /// <summary>AI-03: lead time when the supplier's terms for the item are not set.</summary>
    public int DefaultLeadTimeDays { get; init; } = 3;

    /// <summary>AI-03: days until the next order is reviewed; the order covers lead time + this.</summary>
    public int ReviewDays { get; init; } = 7;

    /// <summary>Safety factor for the service level (1.65 ≈ 95% of periods without a stock-out).</summary>
    public double ServiceLevelZ { get; init; } = 1.65;

    /// <summary>AI-04: no sale for this many days with stock on hand = dead stock.</summary>
    public int DeadStockDays { get; init; } = 90;

    /// <summary>AI-04: more stock than this many days of demand = slow stock.</summary>
    public int SlowCoverDays { get; init; } = 180;
}

#endregion
