using System.Text.Json;
using RxSuite.Application.Abstractions;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Integrations;

namespace RxSuite.Application.Features.Integrations;

// SERVICES other features call when something happens: raise an alert (INT-01), publish a webhook
// event (INT-09), record how a provider answered (INT-11). They run with or without a user, so the
// tenant is always given.

#region Notifier (INT-01, US-INT-1, BR-INT-1)

public interface INotifier
{
    /// <param name="dedupKey">The same key is never raised twice (e.g. one low-stock alert per branch per day).</param>
    /// <param name="onlyUserId">Just this user (e.g. the one who ran an import).</param>
    /// <returns>How many users were notified.</returns>
    Task<int> NotifyAsync(int tenantId, NotificationType type, int? branchId, string title, string body, long? referenceId = null,
        string? dedupKey = null, int? onlyUserId = null, CancellationToken ct = default);
}

internal sealed class Notifier(INotificationRepository notifications, IMessagingRepository messaging, IIntegrationRepository integrations, IClock clock)
    : INotifier
{
    public async Task<int> NotifyAsync(int tenantId, NotificationType type, int? branchId, string title, string body, long? referenceId = null,
        string? dedupKey = null, int? onlyUserId = null, CancellationToken ct = default)
    {
        if (dedupKey is not null && await notifications.ExistsAsync(tenantId, type, dedupKey, ct)) return 0;

        var recipients = await notifications.GetRecipientsAsync(tenantId, type, onlyUserId is null ? NotificationDefaults.PermissionFor(type) : null,
            branchId, onlyUserId, ct);
        if (recipients.Count == 0) return 0;

        var configured = (await integrations.GetAllForTenantAsync(tenantId, ct)).Where(i => i.IsEnabled && i.Status != IntegrationStatus.NotConfigured)
            .Select(i => i.Type).ToHashSet();
        var list = new List<(Notification N, NotificationRecipient R, NotificationChannels C)>();
        foreach (var r in recipients)
        {
            var n = Notification.Create(tenantId, r.UserId, type, branchId, title, body, referenceId, dedupKey, clock.UtcNow);
            var channels = r.Channels ?? NotificationDefaults.For(type);
            if (channels.HasFlag(NotificationChannels.InApp)) n.AddDelivery(NotificationChannels.InApp, DeliveryStatus.Shown);
            foreach (var (channel, type_) in new[] { (NotificationChannels.Push, IntegrationType.Push), (NotificationChannels.Email, IntegrationType.Email) })
                if (channels.HasFlag(channel))
                {
                    if (channel == NotificationChannels.Email && string.IsNullOrWhiteSpace(r.Email))
                        n.AddDelivery(channel, DeliveryStatus.NoContact, "No e-mail address");
                    else n.AddDelivery(channel, DeliveryStatus.NoProvider, configured.Contains(type_) ? "Provider adapter not built yet" : "No provider connected");
                }
            foreach (var channel in new[] { NotificationChannels.WhatsApp, NotificationChannels.Sms })
                if (channels.HasFlag(channel))
                    n.AddDelivery(channel, string.IsNullOrWhiteSpace(r.Mobile) ? DeliveryStatus.NoContact : DeliveryStatus.Queued,
                        string.IsNullOrWhiteSpace(r.Mobile) ? "No mobile number" : r.Mobile);
            list.Add((n, r, channels));
        }

        await notifications.AddAsync(list.Select(x => x.N).ToList(), ct);

        // WhatsApp and SMS go through the message queue, which logs each one's delivery (BR-INT-1).
        var text = $"{title}\n{body}".Trim();
        var messages = list.SelectMany(x => x.N.Deliveries
                .Where(d => d.Status == DeliveryStatus.Queued)
                .Select(d => OutboundMessage.QueueAlert(tenantId, d.Channel == NotificationChannels.WhatsApp ? MessageChannel.WhatsApp : MessageChannel.Sms,
                    x.R.Mobile!, text, x.N.Id, clock.UtcNow, [title, string.IsNullOrWhiteSpace(body) ? title : body])))   // INT-02: "{{1}} - {{2}}"
            .ToList();
        if (messages.Count > 0) await messaging.AddMessagesAsync(messages, ct);
        return list.Count;
    }
}

#endregion

#region Integration health (INT-11)

public interface IIntegrationHealth
{
    Task RecordAsync(int tenantId, IntegrationType type, bool success, string? error, CancellationToken ct);
}

internal sealed class IntegrationHealth(IIntegrationRepository integrations, INotifier notifier, IClock clock) : IIntegrationHealth
{
    public async Task RecordAsync(int tenantId, IntegrationType type, bool success, string? error, CancellationToken ct)
    {
        var integration = await integrations.GetAsync(tenantId, type, ct) ?? Integration.Track(tenantId, type, clock.UtcNow);
        if (success)
        {
            if (integration.ConsecutiveFailures == 0 && integration.Status == IntegrationStatus.Healthy) return;   // nothing new to save
            integration.RecordSuccess(clock.UtcNow);
            await integrations.SaveAsync(integration, ct);
            return;
        }

        var wentDown = integration.RecordFailure(error ?? "Unknown error", clock.UtcNow);
        await integrations.SaveAsync(integration, ct);
        if (wentDown)
            await notifier.NotifyAsync(tenantId, NotificationType.IntegrationFailure, null, $"{type} is down",
                $"{integration.ConsecutiveFailures} failures in a row. Last error: {integration.LastError}", (long)type,
                $"DOWN:{type}:{clock.UtcNow:yyyyMMddHH}", ct: ct);
    }
}

#endregion

#region Webhook publisher (INT-09)

public interface IWebhookPublisher
{
    /// <summary>Queues the event for every active subscription of the tenant that wants it.</summary>
    Task PublishAsync(int tenantId, string eventName, object data, CancellationToken ct);
}

internal sealed class WebhookPublisher(IWebhookRepository webhooks, IClock clock) : IWebhookPublisher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task PublishAsync(int tenantId, string eventName, object data, CancellationToken ct)
    {
        var subscribers = (await webhooks.GetSubscriptionsAsync(tenantId, ct)).Where(s => s.Wants(eventName)).ToList();
        if (subscribers.Count == 0) return;

        var payload = JsonSerializer.Serialize(new { @event = eventName, tenantId, occurredAtUtc = clock.UtcNow, data }, Json);
        await webhooks.AddDeliveriesAsync(subscribers.Select(s => WebhookDelivery.Create(tenantId, s.Id, eventName, payload, clock.UtcNow)).ToList(), ct);
    }
}

#endregion
