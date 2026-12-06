using RxSuite.Domain.Common;

namespace RxSuite.Domain.Integrations;

// DOMAIN for BRD 8.16 INT-01: the notification centre. An event (low stock, a shift variance, a new
// online order...) becomes one notification per user who may see it, sent on the channels that user
// chose for that kind of alert (US-INT-1). Every channel's outcome is kept (BR-INT-1).

#region Enums

public enum NotificationType : byte
{
    LowStock = 1, NearExpiry = 2, ShiftVariance = 3, OnlineOrder = 4, EtaRejected = 5, IntegrationFailure = 6, ImportFinished = 7
}

[Flags]
public enum NotificationChannels : byte { None = 0, InApp = 1, Push = 2, Email = 4, Sms = 8, WhatsApp = 16 }

/// <summary>What happened on one channel: shown in the app, queued for the message provider, or not possible.</summary>
public enum DeliveryStatus : byte { Shown = 1, Queued = 2, NoProvider = 3, NoContact = 4 }

#endregion

#region Aggregate: Notification

public sealed record NotificationDelivery(NotificationChannels Channel, DeliveryStatus Status, string? Detail = null);

/// <summary>AGGREGATE ROOT. One alert for one user, with how it went out on each channel.</summary>
public sealed class Notification : TenantEntity<long>
{
    private readonly List<NotificationDelivery> _deliveries = [];

    public int UserId { get; private set; }
    public NotificationType Type { get; private set; }
    public int? BranchId { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string Body { get; private set; } = string.Empty;
    public long? ReferenceId { get; private set; }

    /// <summary>The same alert is not raised twice for the same thing (e.g. "low stock, branch 2, 3 Dec").</summary>
    public string? DedupKey { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? ReadAtUtc { get; private set; }
    public IReadOnlyList<NotificationDelivery> Deliveries => _deliveries;

    private Notification() { }

    public static Notification Create(int tenantId, int userId, NotificationType type, int? branchId, string title, string body, long? referenceId,
        string? dedupKey, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new DomainException("A notification needs a title.");
        return new Notification
        {
            TenantId = tenantId, UserId = userId, Type = type, BranchId = branchId, Title = Cut(title.Trim(), 150), Body = Cut(body?.Trim() ?? string.Empty, 1000),
            ReferenceId = referenceId, DedupKey = dedupKey, CreatedAtUtc = nowUtc
        };
    }

    public void AddDelivery(NotificationChannels channel, DeliveryStatus status, string? detail = null) =>
        _deliveries.Add(new NotificationDelivery(channel, status, detail));

    public void LoadDeliveries(IEnumerable<NotificationDelivery> deliveries)
    {
        _deliveries.Clear();
        _deliveries.AddRange(deliveries);
    }

    public bool IsRead => ReadAtUtc is not null;

    public void MarkRead(DateTime nowUtc) => ReadAtUtc ??= nowUtc;

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

#endregion

#region Preferences (US-INT-1)

public static class NotificationDefaults
{
    /// <summary>Without a choice of their own, users see every alert in the app; the owner also gets integration failures by WhatsApp.</summary>
    public static NotificationChannels For(NotificationType type) => type == NotificationType.IntegrationFailure
        ? NotificationChannels.InApp | NotificationChannels.WhatsApp
        : NotificationChannels.InApp;

    /// <summary>Who may receive each kind of alert: the permission that already shows them the underlying data.</summary>
    public static string? PermissionFor(NotificationType type) => type switch
    {
        NotificationType.LowStock or NotificationType.NearExpiry => Identity.Permissions.InventoryView,
        NotificationType.ShiftVariance => Identity.Permissions.PosOverride,
        NotificationType.OnlineOrder => Identity.Permissions.OnlineOrders,
        NotificationType.EtaRejected => Identity.Permissions.EtaManage,
        NotificationType.IntegrationFailure => Identity.Permissions.IntegrationsManage,
        _ => null   // ImportFinished: only the user who imported
    };
}

#endregion
