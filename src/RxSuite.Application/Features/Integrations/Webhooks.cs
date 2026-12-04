using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Integrations;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Integrations;

// USE CASES (BRD 8.16 INT-09, INT-11): webhook subscriptions, their delivery log, a manual retry, and
// the background job that sends due deliveries, signed, with retries that wait longer each time.

#region Subscriptions

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record CreateWebhookCommand(string Url, IReadOnlyList<string> Events) : ICommand<WebhookCreated>;

internal sealed class CreateWebhookHandler(IWebhookRepository webhooks, IPlatformRepository platform, ISecretProtector protector,
    ICurrentUser currentUser, IClock clock, BusinessRules rules, IAuditTrail audit) : IRequestHandler<CreateWebhookCommand, WebhookCreated>
{
    public async Task<Result<WebhookCreated>> HandleAsync(CreateWebhookCommand c, CancellationToken ct)
    {
        if (await ApiPlan.RateAsync(currentUser.TenantId, platform, rules, ct) is null) return ApiPlan.NoApi;
        if ((await webhooks.GetSubscriptionsAsync(currentUser.TenantId, ct)).Count(s => s.IsActive) >= 10)
            return Error.Conflict("Webhook.Limit", "A tenant has at most 10 active webhooks.");

        var (subscription, secret) = WebhookSubscription.Create(currentUser.TenantId, c.Url, c.Events ?? [], protector.Protect, clock.UtcNow);
        var id = await webhooks.AddSubscriptionAsync(subscription, ct);
        await audit.RecordAsync("Integrations", "WebhookCreated", id, newValue: $"{subscription.Url}: {string.Join(", ", subscription.Events)}", ct: ct);
        return new WebhookCreated(id, secret);
    }
}

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record GetWebhooksQuery : IQuery<IReadOnlyList<WebhookSubscriptionDto>>;

internal sealed class GetWebhooksHandler(IWebhookRepository webhooks, ICurrentUser currentUser) : IRequestHandler<GetWebhooksQuery, IReadOnlyList<WebhookSubscriptionDto>>
{
    public async Task<Result<IReadOnlyList<WebhookSubscriptionDto>>> HandleAsync(GetWebhooksQuery q, CancellationToken ct) =>
        (await webhooks.GetSubscriptionsAsync(currentUser.TenantId, ct))
            .Select(s => new WebhookSubscriptionDto(s.Id, s.Url, s.Events, s.IsActive, s.ConsecutiveFailures, s.DisabledReason, s.CreatedAtUtc)).ToList();
}

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record DeactivateWebhookCommand(int Id) : ICommand<Unit>;

internal sealed class DeactivateWebhookHandler(IWebhookRepository webhooks, ICurrentUser currentUser) : IRequestHandler<DeactivateWebhookCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(DeactivateWebhookCommand c, CancellationToken ct)
    {
        var s = await webhooks.GetSubscriptionAsync(currentUser.TenantId, c.Id, ct);
        if (s is null) return Errors.NotFound("Webhook", c.Id);
        s.Deactivate();
        await webhooks.UpdateSubscriptionAsync(s, ct);
        return Unit.Value;
    }
}

#endregion

#region Delivery log and manual retry

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record GetWebhookDeliveriesQuery(int? SubscriptionId = null, WebhookDeliveryStatus? Status = null, int Max = 100)
    : IQuery<IReadOnlyList<WebhookDeliveryDto>>;

internal sealed class GetWebhookDeliveriesHandler(IWebhookRepository webhooks) : IRequestHandler<GetWebhookDeliveriesQuery, IReadOnlyList<WebhookDeliveryDto>>
{
    public async Task<Result<IReadOnlyList<WebhookDeliveryDto>>> HandleAsync(GetWebhookDeliveriesQuery q, CancellationToken ct) =>
        (await webhooks.GetDeliveriesAsync(q.SubscriptionId, q.Status, Math.Clamp(q.Max, 1, 500), ct))
            .Select(d => new WebhookDeliveryDto(d.Id, d.SubscriptionId, d.Event, d.Status, d.Attempts, d.NextAttemptAtUtc, d.LastStatusCode, d.LastError,
                d.CreatedAtUtc, d.DeliveredAtUtc)).ToList();
}

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record RetryWebhookDeliveryCommand(long DeliveryId) : ICommand<Unit>;

internal sealed class RetryWebhookDeliveryHandler(IWebhookRepository webhooks, IClock clock) : IRequestHandler<RetryWebhookDeliveryCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RetryWebhookDeliveryCommand c, CancellationToken ct)
    {
        var d = await webhooks.GetDeliveryAsync(c.DeliveryId, ct);
        if (d is null) return Errors.NotFound("WebhookDelivery", c.DeliveryId);
        d.Retry(clock.UtcNow);
        await webhooks.UpdateDeliveryAsync(d, ct);
        return Unit.Value;
    }
}

#endregion

#region Background job: send due deliveries

[NoUserRequired]
public sealed record SendDueWebhooksCommand(int Max = 100) : ICommand<int>;

internal sealed class SendDueWebhooksHandler(IWebhookRepository webhooks, IWebhookSender sender, ISecretProtector protector, IIntegrationHealth health,
    INotifier notifier, IClock clock) : IRequestHandler<SendDueWebhooksCommand, int>
{
    public async Task<Result<int>> HandleAsync(SendDueWebhooksCommand c, CancellationToken ct)
    {
        var delivered = 0;
        var subscriptions = new Dictionary<(int, int), WebhookSubscription?>();
        foreach (var d in await webhooks.GetDueDeliveriesAsync(clock.UtcNow, c.Max, ct))
        {
            if (!subscriptions.TryGetValue((d.TenantId, d.SubscriptionId), out var s))
                subscriptions[(d.TenantId, d.SubscriptionId)] = s = await webhooks.GetSubscriptionAsync(d.TenantId, d.SubscriptionId, ct);

            if (s is not { IsActive: true })
            {
                d.Abandon("The subscription is switched off.");
                await webhooks.UpdateDeliveryAsync(d, ct);
                continue;
            }

            var signature = WebhookSubscription.Sign(protector.Unprotect(s.ProtectedSecret), d.Payload, clock.UtcNow);
            var result = await sender.SendAsync(s.Url, d.Event, d.Payload, signature, d.Id, ct);
            if (result.Success)
            {
                d.MarkDelivered(result.StatusCode ?? 200, clock.UtcNow);
                s.RecordSuccess();
                delivered++;
            }
            else
            {
                d.MarkFailed(result.StatusCode, result.Error ?? $"HTTP {result.StatusCode}", clock.UtcNow);
                if (s.RecordFailure())
                    await notifier.NotifyAsync(s.TenantId, NotificationType.IntegrationFailure, null, "A webhook was switched off",
                        $"{s.Url}: {s.DisabledReason}", s.Id, $"WEBHOOK-OFF:{s.Id}", ct: ct);
            }

            await webhooks.UpdateDeliveryAsync(d, ct);
            await webhooks.UpdateSubscriptionAsync(s, ct);
            await health.RecordAsync(d.TenantId, IntegrationType.Webhooks, result.Success, result.Error, ct);
        }
        return delivered;
    }
}

#endregion
