using System.Security.Cryptography;
using System.Text;
using RxSuite.Domain.Common;

namespace RxSuite.Domain.Integrations;

// DOMAIN for BRD 8.16 INT-02, INT-03, INT-09, INT-11: message templates, the providers a tenant
// connects (credentials kept encrypted) and their health, API clients for the public API, and webhook
// subscriptions with signed, retried deliveries.

#region Message templates (INT-02)

/// <summary>
/// WhatsApp Business only lets a business start a conversation with a template Meta approved. Each kind of
/// message maps to one template, registered in Arabic ("ar") and English ("en") under the same name; the
/// message carries the values of its numbered variables, and its rendered text serves the SMS fallback
/// (INT-03). Meta's rules shape the wording: a variable may not start or end the body, so each one sits
/// between fixed words.
/// </summary>
public static class WhatsAppTemplates
{
    public const string Otp = "rx_otp";
    public const string RefillReminder = "rx_refill_reminder";
    public const string Campaign = "rx_campaign";
    public const string OrderUpdate = "rx_order_update";
    public const string ReportSummary = "rx_report_summary";
    public const string StaffAlert = "rx_staff_alert";

    public sealed record Definition(string Name, string Category, IReadOnlyList<string> Variables, string Arabic, string English);

    /// <summary>What to register in WhatsApp Manager (category, variables in order, wording in both languages).</summary>
    public static readonly IReadOnlyList<Definition> All =
    [
        // Authentication templates use Meta's own fixed wording and a copy-code button; only the code varies.
        new(Otp, "AUTHENTICATION", ["code"],
            "{{1}} هو رمز التحقق الخاص بك.", "{{1}} is your verification code."),
        new(RefillReminder, "UTILITY", ["customer name", "medicine", "runs out on", "reorder link"],
            "مرحبًا {{1}}، دواء {{2}} سينفد حوالي {{3}}. لإعادة الطلب: {{4}} شكرًا لك.",
            "Hello {{1}}, your {{2}} runs out around {{3}}. Reorder here: {{4}} Thank you."),
        new(OrderUpdate, "UTILITY", ["order number", "what happened", "link"],
            "تحديث طلبك رقم {{1}}: {{2}}. التفاصيل: {{3}} شكرًا لاختيارك لنا.",
            "Update on your order {{1}}: {{2}}. Details: {{3}} Thank you for choosing us."),
        new(Campaign, "MARKETING", ["customer name", "offer text"],
            "مرحبًا {{1}}، {{2}} لإيقاف هذه الرسائل أرسل: إيقاف",
            "Hello {{1}}, {{2}} To stop these messages reply STOP"),
        new(ReportSummary, "UTILITY", ["report name", "summary"],
            "تقرير {{1}}: {{2}}. مع تحيات RxSuite.",
            "Report {{1}}: {{2}}. From RxSuite."),
        new(StaffAlert, "UTILITY", ["title", "details"],
            "تنبيه من RxSuite: {{1}} - {{2}}. افتح RxSuite للتفاصيل.",
            "RxSuite alert: {{1}} - {{2}}. Open RxSuite for details.")
    ];

    public static string For(Customers.MessagePurpose purpose) => purpose switch
    {
        Customers.MessagePurpose.RefillReminder => RefillReminder,
        Customers.MessagePurpose.Campaign => Campaign,
        Customers.MessagePurpose.OrderUpdate => OrderUpdate,
        Customers.MessagePurpose.Report => ReportSummary,
        _ => StaffAlert
    };

    /// <summary>How many variables the template of a kind of message expects.</summary>
    public static int VariablesOf(string template) => All.FirstOrDefault(d => d.Name == template)?.Variables.Count ?? 0;
}

#endregion

#region Aggregate: Integration (INT-11)

public enum IntegrationType : byte { WhatsApp = 1, Sms = 2, Email = 3, Push = 4, Eta = 5, Paymob = 6, Fawry = 7, Webhooks = 8, His = 9 }

public enum IntegrationStatus : byte { NotConfigured = 0, Healthy = 1, Degraded = 2, Down = 3, Disabled = 4 }

/// <summary>
/// AGGREGATE ROOT. A provider the tenant connects (key data "Integration"): its credentials, kept encrypted
/// and never shown again, and its health from the outcome of every call.
/// </summary>
public sealed class Integration : TenantEntity<int>
{
    public const int DownAfterFailures = 3;

    public IntegrationType Type { get; private set; }
    public string Provider { get; private set; } = string.Empty;

    /// <summary>The credentials as JSON, encrypted by the application (data protection).</summary>
    public string? ProtectedCredentials { get; private set; }

    /// <summary>The names of the credential fields that are set (shown instead of the values).</summary>
    public string CredentialKeys { get; private set; } = string.Empty;

    /// <summary>
    /// The provider's id for this account, when its callbacks name the account rather than the tenant
    /// (the WhatsApp phone number id). Not a secret; it routes an incoming webhook to its pharmacy.
    /// </summary>
    public string? ExternalId { get; private set; }
    public bool IsEnabled { get; private set; }
    public IntegrationStatus Status { get; private set; }
    public DateTime? LastSuccessAtUtc { get; private set; }
    public DateTime? LastFailureAtUtc { get; private set; }
    public string? LastError { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    private Integration() { }

    public static Integration Track(int tenantId, IntegrationType type, DateTime nowUtc) =>
        new() { TenantId = tenantId, Type = type, Provider = string.Empty, IsEnabled = true, Status = IntegrationStatus.NotConfigured, UpdatedAtUtc = nowUtc };

    public void Configure(string provider, string protectedCredentials, IEnumerable<string> keys, bool enabled, DateTime nowUtc,
        string? externalId = null)
    {
        if (string.IsNullOrWhiteSpace(provider)) throw new DomainException("Name the provider.");
        Provider = provider.Trim();
        ExternalId = string.IsNullOrWhiteSpace(externalId) ? null : externalId.Trim();
        ProtectedCredentials = protectedCredentials;
        CredentialKeys = string.Join(",", keys.OrderBy(k => k));
        IsEnabled = enabled;
        Status = enabled ? (Status is IntegrationStatus.NotConfigured or IntegrationStatus.Disabled ? IntegrationStatus.Healthy : Status) : IntegrationStatus.Disabled;
        ConsecutiveFailures = 0;
        UpdatedAtUtc = nowUtc;
    }

    public void RecordSuccess(DateTime nowUtc)
    {
        LastSuccessAtUtc = nowUtc;
        ConsecutiveFailures = 0;
        if (Status != IntegrationStatus.Disabled) Status = IntegrationStatus.Healthy;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Returns true when this failure takes the integration down (time to alert someone).</summary>
    public bool RecordFailure(string error, DateTime nowUtc)
    {
        var wasDown = Status == IntegrationStatus.Down;
        LastFailureAtUtc = nowUtc;
        LastError = error.Length <= 300 ? error : error[..300];
        ConsecutiveFailures++;
        if (Status != IntegrationStatus.Disabled)
            Status = ConsecutiveFailures >= DownAfterFailures ? IntegrationStatus.Down : IntegrationStatus.Degraded;
        UpdatedAtUtc = nowUtc;
        return !wasDown && Status == IntegrationStatus.Down;
    }
}

#endregion

#region Aggregate: ApiClient (INT-09)

public static class ApiScopes
{
    public const string Items = "items.read";
    public const string Stock = "stock.read";
    public const string Sales = "sales.read";
    public const string Customers = "customers.read";
    public const string Orders = "orders.read";

    public static readonly IReadOnlyList<string> All = [Items, Stock, Sales, Customers, Orders];

    /// <summary>The permission an access token with this scope carries ("api." + scope).</summary>
    public static string Permission(string scope) => "api." + scope;
}

/// <summary>
/// AGGREGATE ROOT. A system of the customer's own (US-INT-2) that calls the public API with the OAuth2
/// client-credentials flow. The secret is shown once; only its hash is kept.
/// </summary>
public sealed class ApiClient : TenantEntity<int>
{
    private readonly List<string> _scopes = [];

    public string Name { get; private set; } = string.Empty;
    public string ClientId { get; private set; } = string.Empty;
    public string SecretHash { get; private set; } = string.Empty;
    public bool IsActive { get; private set; }
    public int CreatedBy { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? LastUsedAtUtc { get; private set; }
    public IReadOnlyList<string> Scopes => _scopes;

    private ApiClient() { }

    /// <returns>The client and its secret, which is never available again.</returns>
    public static (ApiClient Client, string Secret) Create(int tenantId, string name, IEnumerable<string> scopes, int createdBy, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("Name the API client.");
        var wanted = (scopes ?? []).Select(s => s.Trim().ToLowerInvariant()).Distinct().ToList();
        if (wanted.Count == 0) throw new DomainException("Give the client at least one scope.");
        if (wanted.FirstOrDefault(s => !ApiScopes.All.Contains(s)) is { } unknown)
            throw new DomainException($"Unknown scope {unknown}; scopes are {string.Join(", ", ApiScopes.All)}.");

        var secret = "rxs_" + Base64Url(RandomNumberGenerator.GetBytes(32));
        var client = new ApiClient
        {
            TenantId = tenantId, Name = name.Trim(), ClientId = "rxc_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant(),
            SecretHash = Hash(secret), IsActive = true, CreatedBy = createdBy, CreatedAtUtc = nowUtc
        };
        client._scopes.AddRange(wanted);
        return (client, secret);
    }

    /// <summary>Rebuilds a saved client (used by the repository).</summary>
    public static ApiClient Load(int id, int tenantId, string name, string clientId, string secretHash, IEnumerable<string> scopes, bool isActive,
        int createdBy, DateTime createdAtUtc, DateTime? lastUsedAtUtc)
    {
        var client = new ApiClient
        {
            Id = id, TenantId = tenantId, Name = name, ClientId = clientId, SecretHash = secretHash, IsActive = isActive, CreatedBy = createdBy,
            CreatedAtUtc = createdAtUtc, LastUsedAtUtc = lastUsedAtUtc
        };
        client._scopes.AddRange(scopes);
        return client;
    }

    /// <summary>Compares in constant time, so the answer's timing tells nothing about the secret.</summary>
    public bool Verify(string? secret) =>
        IsActive && secret is { Length: > 0 } && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(secret)), Encoding.ASCII.GetBytes(SecretHash));

    /// <summary>The scopes granted: those asked for that the client has, or all of them when none are asked for.</summary>
    public IReadOnlyList<string> Grant(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return _scopes;
        var asked = requested.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return _scopes.Where(asked.Contains).ToList();
    }

    public void MarkUsed(DateTime nowUtc) => LastUsedAtUtc = nowUtc;

    public void Revoke() => IsActive = false;

    /// <summary>A random 256-bit secret needs no slow hash: SHA-256 cannot be reversed or guessed.</summary>
    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

#endregion

#region Webhooks (INT-09)

public static class WebhookEvents
{
    public const string SaleCreated = "sale.created";
    public const string OnlineOrderCreated = "online_order.created";
    public const string ShiftClosed = "shift.closed";
    public const string StockLow = "stock.low";

    public static readonly IReadOnlyList<string> All = [SaleCreated, OnlineOrderCreated, ShiftClosed, StockLow];
}

/// <summary>AGGREGATE ROOT. An address of the customer's that receives events, signed with a shared secret.</summary>
public sealed class WebhookSubscription : TenantEntity<int>
{
    public const int DisableAfterFailures = 20;
    private readonly List<string> _events = [];

    public string Url { get; private set; } = string.Empty;

    /// <summary>The signing secret, encrypted by the application (it is needed to sign, so it cannot be hashed).</summary>
    public string ProtectedSecret { get; private set; } = string.Empty;
    public bool IsActive { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    public string? DisabledReason { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public IReadOnlyList<string> Events => _events;

    private WebhookSubscription() { }

    /// <returns>The subscription and its signing secret in clear, shown once.</returns>
    public static (WebhookSubscription Subscription, string Secret) Create(int tenantId, string url, IEnumerable<string> events,
        Func<string, string> protect, DateTime nowUtc)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new DomainException("A webhook address must be an https:// URL.");
        if (uri.IsLoopback || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || System.Net.IPAddress.TryParse(uri.Host, out _))
            throw new DomainException("A webhook address must be a public host name, not an IP address or a local name.");
        var wanted = (events ?? []).Select(e => e.Trim().ToLowerInvariant()).Distinct().ToList();
        if (wanted.Count == 0) throw new DomainException("Choose at least one event.");
        if (wanted.FirstOrDefault(e => !WebhookEvents.All.Contains(e)) is { } unknown)
            throw new DomainException($"Unknown event {unknown}; events are {string.Join(", ", WebhookEvents.All)}.");

        var secret = "whsec_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var subscription = new WebhookSubscription
        {
            TenantId = tenantId, Url = uri.ToString(), ProtectedSecret = protect(secret), IsActive = true, CreatedAtUtc = nowUtc
        };
        subscription._events.AddRange(wanted);
        return (subscription, secret);
    }

    /// <summary>Rebuilds a saved subscription (used by the repository).</summary>
    public static WebhookSubscription Load(int id, int tenantId, string url, IEnumerable<string> events, string protectedSecret, bool isActive,
        int consecutiveFailures, string? disabledReason, DateTime createdAtUtc)
    {
        var s = new WebhookSubscription
        {
            Id = id, TenantId = tenantId, Url = url, ProtectedSecret = protectedSecret, IsActive = isActive, ConsecutiveFailures = consecutiveFailures,
            DisabledReason = disabledReason, CreatedAtUtc = createdAtUtc
        };
        s._events.AddRange(events);
        return s;
    }

    public bool Wants(string eventName) => IsActive && _events.Contains(eventName);

    public void RecordSuccess() => ConsecutiveFailures = 0;

    /// <summary>Returns true when the subscription has just been switched off for failing too often.</summary>
    public bool RecordFailure()
    {
        ConsecutiveFailures++;
        if (!IsActive || ConsecutiveFailures < DisableAfterFailures) return false;
        IsActive = false;
        DisabledReason = $"Switched off after {DisableAfterFailures} failed deliveries in a row.";
        return true;
    }

    public void Deactivate() => IsActive = false;

    /// <summary>
    /// The signature header: t=unix time, v1=HMAC-SHA256 of "t.payload" with the secret. The receiver
    /// recomputes it, and rejects old timestamps to stop replays.
    /// </summary>
    public static string Sign(string secret, string payload, DateTime nowUtc)
    {
        var t = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{payload}"));
        return $"t={t},v1={Convert.ToHexString(mac).ToLowerInvariant()}";
    }
}

public enum WebhookDeliveryStatus : byte { Pending = 1, Delivered = 2, Failed = 3 }

/// <summary>AGGREGATE ROOT. One event for one subscription, retried with growing waits (the retry queue of INT-11).</summary>
public sealed class WebhookDelivery : TenantEntity<long>
{
    /// <summary>Minutes before each retry: 1, 5, 30 minutes, 2, 6, 12 hours; then it fails.</summary>
    public static readonly int[] RetryMinutes = [1, 5, 30, 120, 360, 720];

    public int SubscriptionId { get; private set; }
    public string Event { get; private set; } = string.Empty;
    public string Payload { get; private set; } = string.Empty;
    public WebhookDeliveryStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public DateTime NextAttemptAtUtc { get; private set; }
    public int? LastStatusCode { get; private set; }
    public string? LastError { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? DeliveredAtUtc { get; private set; }

    private WebhookDelivery() { }

    public static WebhookDelivery Create(int tenantId, int subscriptionId, string eventName, string payload, DateTime nowUtc) => new()
    {
        TenantId = tenantId, SubscriptionId = subscriptionId, Event = eventName, Payload = payload, Status = WebhookDeliveryStatus.Pending,
        NextAttemptAtUtc = nowUtc, CreatedAtUtc = nowUtc
    };

    public void MarkDelivered(int statusCode, DateTime nowUtc)
    {
        Attempts++;
        LastStatusCode = statusCode;
        LastError = null;
        Status = WebhookDeliveryStatus.Delivered;
        DeliveredAtUtc = nowUtc;
    }

    public void MarkFailed(int? statusCode, string error, DateTime nowUtc)
    {
        Attempts++;
        LastStatusCode = statusCode;
        LastError = error.Length <= 300 ? error : error[..300];
        if (Attempts > RetryMinutes.Length) Status = WebhookDeliveryStatus.Failed;
        else NextAttemptAtUtc = nowUtc.AddMinutes(RetryMinutes[Attempts - 1]);
    }

    /// <summary>Given up without sending (the subscription was switched off).</summary>
    public void Abandon(string reason)
    {
        LastError = reason;
        Status = WebhookDeliveryStatus.Failed;
    }

    /// <summary>Sent again by hand from the delivery log.</summary>
    public void Retry(DateTime nowUtc)
    {
        if (Status == WebhookDeliveryStatus.Delivered) throw new DomainException("This delivery already succeeded.");
        Status = WebhookDeliveryStatus.Pending;
        Attempts = 0;
        NextAttemptAtUtc = nowUtc;
    }
}

#endregion
