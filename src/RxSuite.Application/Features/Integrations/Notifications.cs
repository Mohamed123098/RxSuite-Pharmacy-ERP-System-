using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Integrations;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Integrations;

// USE CASES (BRD 8.16 INT-01, US-INT-1, BR-INT-1): each user's notifications and their choice of
// channels per kind of alert, the log of everything sent, and the morning stock digest.

#region My notifications

public sealed record MyNotificationsDto(int Unread, IReadOnlyList<NotificationDto> Items);

/// <summary>The bell: the user's own notifications, newest first. Every logged-in user has one.</summary>
public sealed record GetMyNotificationsQuery(bool UnreadOnly = false, int Max = 50) : IQuery<MyNotificationsDto>;

internal sealed class GetMyNotificationsHandler(INotificationRepository notifications) : IRequestHandler<GetMyNotificationsQuery, MyNotificationsDto>
{
    public async Task<Result<MyNotificationsDto>> HandleAsync(GetMyNotificationsQuery q, CancellationToken ct)
    {
        var list = await notifications.GetForUserAsync(q.UnreadOnly, Math.Clamp(q.Max, 1, 200), ct);
        return new MyNotificationsDto(await notifications.CountUnreadAsync(ct), list.Select(n => new NotificationDto(n.Id, n.Type, n.BranchId, n.Title, n.Body,
            n.ReferenceId, n.CreatedAtUtc, n.IsRead, n.Deliveries)).ToList());
    }
}

/// <param name="Ids">Empty marks all the user's notifications read.</param>
public sealed record MarkNotificationsReadCommand(IReadOnlyList<long>? Ids = null) : ICommand<Unit>;

internal sealed class MarkNotificationsReadHandler(INotificationRepository notifications, IClock clock) : IRequestHandler<MarkNotificationsReadCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(MarkNotificationsReadCommand c, CancellationToken ct)
    {
        await notifications.MarkReadAsync(c.Ids is { Count: > 0 } ids ? ids : null, clock.UtcNow, ct);
        return Unit.Value;
    }
}

#endregion

#region Preferences (US-INT-1)

public sealed record GetMyNotificationPreferencesQuery : IQuery<IReadOnlyList<PreferenceDto>>;

internal sealed class GetMyNotificationPreferencesHandler(INotificationRepository notifications)
    : IRequestHandler<GetMyNotificationPreferencesQuery, IReadOnlyList<PreferenceDto>>
{
    public async Task<Result<IReadOnlyList<PreferenceDto>>> HandleAsync(GetMyNotificationPreferencesQuery q, CancellationToken ct)
    {
        var mine = (await notifications.GetPreferencesAsync(ct)).ToDictionary(p => p.Type, p => p.Channels);
        return Enum.GetValues<NotificationType>()
            .Select(t => mine.TryGetValue(t, out var c) ? new PreferenceDto(t, c, false) : new PreferenceDto(t, NotificationDefaults.For(t), true))
            .ToList();
    }
}

/// <summary>The user's channels per kind of alert; None switches that alert off for them.</summary>
public sealed record SetMyNotificationPreferencesCommand(IReadOnlyList<PreferenceDto> Preferences) : ICommand<Unit>;

internal sealed class SetMyNotificationPreferencesHandler(INotificationRepository notifications)
    : IRequestHandler<SetMyNotificationPreferencesCommand, Unit>
{
    private const NotificationChannels All = NotificationChannels.InApp | NotificationChannels.Push | NotificationChannels.Email
                                             | NotificationChannels.Sms | NotificationChannels.WhatsApp;

    public async Task<Result<Unit>> HandleAsync(SetMyNotificationPreferencesCommand c, CancellationToken ct)
    {
        var list = c.Preferences ?? [];
        if (list.Select(p => p.Type).Distinct().Count() != list.Count) return Error.Validation("Preferences.Twice", "Set each kind of alert once.");
        if (list.Any(p => !Enum.IsDefined(p.Type) || (p.Channels & ~All) != 0))
            return Error.Validation("Preferences.Unknown", "Unknown alert type or channel.");

        await notifications.SetPreferencesAsync(list.Select(p => (p.Type, p.Channels)).ToList(), ct);
        return Unit.Value;
    }
}

#endregion

#region Log (BR-INT-1)

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record GetNotificationLogQuery(DateOnly From, DateOnly To, NotificationType? Type = null) : IQuery<IReadOnlyList<NotificationLogRow>>;

internal sealed class GetNotificationLogHandler(INotificationRepository notifications) : IRequestHandler<GetNotificationLogQuery, IReadOnlyList<NotificationLogRow>>
{
    public async Task<Result<IReadOnlyList<NotificationLogRow>>> HandleAsync(GetNotificationLogQuery q, CancellationToken ct)
    {
        if (q.To < q.From || q.To.DayNumber - q.From.DayNumber > 92) return Error.Validation("Log.Period", "Choose a period of up to three months.");
        return Result<IReadOnlyList<NotificationLogRow>>.Success(
            await notifications.GetLogAsync(CairoTime.StartOfDayUtc(q.From), CairoTime.StartOfDayUtc(q.To.AddDays(1)), q.Type, ct));
    }
}

#endregion

#region Morning stock digest (background job)

/// <summary>Once a day: one alert per branch with items at their reorder level, and one with stock near expiry.</summary>
[NoUserRequired]
public sealed record RaiseStockAlertsCommand : ICommand<int>;

internal sealed class RaiseStockAlertsHandler(INotificationRepository notifications, INotifier notifier, IWebhookPublisher webhooks, IClock clock,
    BusinessRules rules) : IRequestHandler<RaiseStockAlertsCommand, int>
{
    public async Task<Result<int>> HandleAsync(RaiseStockAlertsCommand c, CancellationToken ct)
    {
        var today = CairoTime.DateOf(clock.UtcNow);
        var raised = 0;
        foreach (var b in await notifications.GetStockAlertCountsAsync(today, today.AddDays(rules.Inventory.NearExpiryDays), ct))
        {
            if (b.LowStockItems > 0)
            {
                raised += await notifier.NotifyAsync(b.TenantId, NotificationType.LowStock, b.BranchId, $"{b.BranchName}: {b.LowStockItems} item(s) to reorder",
                    "These items are at or below their reorder level. Open the reorder suggestions to order them.", b.BranchId,
                    $"LOW:{b.BranchId}:{today:yyyyMMdd}", ct: ct);
                await webhooks.PublishAsync(b.TenantId, WebhookEvents.StockLow, new { b.BranchId, b.LowStockItems, date = today }, ct);
            }
            if (b.NearExpiryBatches > 0)
                raised += await notifier.NotifyAsync(b.TenantId, NotificationType.NearExpiry, b.BranchId,
                    $"{b.BranchName}: {b.NearExpiryBatches} batch(es) expire within {rules.Inventory.NearExpiryDays} days",
                    $"Stock worth {b.NearExpiryValue:N2} EGP at cost. Sell first, return to the supplier or move to another branch.", b.BranchId,
                    $"EXP:{b.BranchId}:{today:yyyyMMdd}", ct: ct);
        }
        return raised;
    }
}

#endregion
