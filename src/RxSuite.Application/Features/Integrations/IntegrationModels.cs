using RxSuite.Domain.Integrations;

namespace RxSuite.Application.Features.Integrations;

// MODELS for BRD 8.16: notification recipients and log, integration health, API clients, webhooks,
// the public API's resources and the import wizard.

#region Notifications (INT-01)

/// <summary>A user who may receive an alert, with their contact details and their choice of channels for it.</summary>
public sealed class NotificationRecipient
{
    public int UserId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Mobile { get; set; }
    public string? Email { get; set; }

    /// <summary>The user's channels for this kind of alert; null = the default.</summary>
    public NotificationChannels? Channels { get; set; }
}

public sealed record NotificationDto(long Id, NotificationType Type, int? BranchId, string Title, string Body, long? ReferenceId, DateTime CreatedAtUtc,
    bool IsRead, IReadOnlyList<NotificationDelivery> Deliveries);

public sealed record PreferenceDto(NotificationType Type, NotificationChannels Channels, bool IsDefault);

/// <summary>BR-INT-1: one line of the log — the alert, the user and how each channel went (a queued message's own status included).</summary>
public sealed class NotificationLogRow
{
    public long NotificationId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public NotificationType Type { get; set; }
    public string Title { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public NotificationChannels Channel { get; set; }
    public DeliveryStatus Status { get; set; }
    public string? Detail { get; set; }

    /// <summary>For WhatsApp and SMS: the message queue's status (1 queued, 2 sent, 3 failed, 4 cancelled) and error.</summary>
    public byte? MessageStatus { get; set; }
    public string? MessageError { get; set; }
}

#endregion

#region Integrations and health (INT-11)

public sealed record IntegrationDto(IntegrationType Type, string Provider, bool IsEnabled, IntegrationStatus Status, IReadOnlyList<string> CredentialKeys,
    DateTime? LastSuccessAtUtc, DateTime? LastFailureAtUtc, string? LastError, int ConsecutiveFailures);

/// <summary>The retry queues: what waits and what gave up, per queue.</summary>
public sealed class QueueHealthRow
{
    public string Queue { get; set; } = string.Empty;
    public int Waiting { get; set; }
    public int FailedLast24Hours { get; set; }
    public DateTime? OldestWaitingUtc { get; set; }
}

public sealed record IntegrationHealthDto(IReadOnlyList<IntegrationDto> Integrations, IReadOnlyList<QueueHealthRow> Queues, bool AllHealthy);

#endregion

#region API clients and webhooks (INT-09)

public sealed record ApiClientDto(int Id, string Name, string ClientId, IReadOnlyList<string> Scopes, bool IsActive, DateTime CreatedAtUtc,
    DateTime? LastUsedAtUtc);

/// <summary>The client's credentials: the secret is shown here once and never again.</summary>
public sealed record ApiClientCreated(int Id, string ClientId, string ClientSecret, IReadOnlyList<string> Scopes);

/// <summary>What an access token carries; the API layer turns it into the token.</summary>
public sealed record ApiTokenGrant(int TenantId, int ClientDbId, string ClientId, string ClientName, IReadOnlyList<string> Scopes, int RequestsPerMinute,
    int ExpiresInSeconds);

public sealed record WebhookSubscriptionDto(int Id, string Url, IReadOnlyList<string> Events, bool IsActive, int ConsecutiveFailures,
    string? DisabledReason, DateTime CreatedAtUtc);

public sealed record WebhookCreated(int Id, string SigningSecret);

public sealed record WebhookDeliveryDto(long Id, int SubscriptionId, string Event, WebhookDeliveryStatus Status, int Attempts, DateTime NextAttemptAtUtc,
    int? LastStatusCode, string? LastError, DateTime CreatedAtUtc, DateTime? DeliveredAtUtc);

public sealed record WebhookSendResult(bool Success, int? StatusCode, string? Error);

#endregion

#region Public API resources (INT-09)

public sealed record PageRequest(int Page = 1, int PageSize = 100);

public sealed record Page<T>(int PageNumber, int PageSize, bool HasMore, IReadOnlyList<T> Items);

public sealed class ApiItem
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public string NameAr { get; set; } = string.Empty;
    public string? Barcodes { get; set; }
    public string? ScientificName { get; set; }
    public string? Strength { get; set; }
    public string? DosageForm { get; set; }
    public int UnitsPerBox { get; set; }
    public decimal SellingPrice { get; set; }
    public decimal? OfficialPrice { get; set; }
    public decimal VatRate { get; set; }
    public bool IsRxOnly { get; set; }
    public bool IsActive { get; set; }
}

public sealed class ApiStock
{
    public int BranchId { get; set; }
    public int ItemId { get; set; }
    public string ItemCode { get; set; } = string.Empty;
    public int Units { get; set; }
    public DateTime? NearestExpiry { get; set; }
}

public sealed class ApiSale
{
    public long Id { get; set; }
    public int BranchId { get; set; }
    public DateTime SoldAtUtc { get; set; }
    public decimal Total { get; set; }
    public decimal VatTotal { get; set; }
    public int? CustomerId { get; set; }
    public int Lines { get; set; }
    public decimal Returned { get; set; }
}

/// <summary>Contact details only: health data never leaves through the API (BR-CRM-2).</summary>
public sealed class ApiCustomer
{
    public int Id { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Mobile { get; set; }
    public bool MarketingConsent { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class ApiOrder
{
    public long Id { get; set; }
    public int? BranchId { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public DateTime PlacedAtUtc { get; set; }
}

#endregion

#region Import (INT-10)

public enum ImportKind : byte { Items = 1, OpeningStock = 2, Customers = 3, Suppliers = 4, Prices = 5 }

/// <summary>A spreadsheet as read: its column names and each row's cells by column, with the row number in the file.</summary>
public sealed record ImportSheet(IReadOnlyList<string> Headers, IReadOnlyList<ImportRow> Rows);

public sealed record ImportRow(int Number, IReadOnlyDictionary<string, string> Cells)
{
    public string Get(string column) => Cells.TryGetValue(column, out var v) ? v.Trim() : string.Empty;
}

public sealed record ImportRowError(int Row, string Errors);

/// <param name="ErrorFileAvailable">The rejected rows with their reasons can be downloaded (AC-INT-1).</param>
public sealed record ImportResultDto(int JobId, ImportKind Kind, bool DryRun, int TotalRows, int ValidRows, int InvalidRows, int Imported,
    IReadOnlyList<ImportRowError> Errors, bool ErrorFileAvailable);

public sealed class ImportJobRow
{
    public int Id { get; set; }
    public ImportKind Kind { get; set; }
    public string FileName { get; set; } = string.Empty;
    public int? BranchId { get; set; }
    public bool DryRun { get; set; }
    public int TotalRows { get; set; }
    public int ValidRows { get; set; }
    public int InvalidRows { get; set; }
    public int Imported { get; set; }
    public string CreatedByName { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Stock alerts of one branch for the morning digest (INT-01).</summary>
public sealed class StockAlertCounts
{
    public int TenantId { get; set; }
    public int BranchId { get; set; }
    public string BranchName { get; set; } = string.Empty;
    public int LowStockItems { get; set; }
    public int NearExpiryBatches { get; set; }
    public decimal NearExpiryValue { get; set; }
}

public sealed class ItemCodeRow
{
    public string Code { get; set; } = string.Empty;
    public int ItemId { get; set; }
}

#endregion
