using System.Globalization;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Customers;

// USE CASES (BRD 8.11): refill reminders (CRM-05, US-CRM-2, AC-CRM-1), segments and campaigns
// (CRM-07, BR-CRM-1), and the queue of outgoing messages both of them use.

#region Refill reminders (CRM-05)

/// <summary>
/// A reminder for a medicine bought without a dosed prescription (for example an OTC chronic item):
/// the pharmacist enters the days of supply. Prescription sales get their reminders automatically.
/// </summary>
[RequiresPermission(Permissions.CustomersHealth)]
public sealed record ScheduleRefillReminderCommand(int PatientId, int ItemId, int BranchId, int DaysOfSupply, DateOnly? DispensedOn = null)
    : ICommand<long>;

internal sealed class ScheduleRefillReminderHandler(IPatientRepository patients, IItemRepository items, IMessagingRepository messaging,
    ICurrentUser currentUser, IClock clock, BusinessRules rules) : IRequestHandler<ScheduleRefillReminderCommand, long>
{
    public async Task<Result<long>> HandleAsync(ScheduleRefillReminderCommand c, CancellationToken ct)
    {
        if (!currentUser.CanAccessBranch(c.BranchId)) return Errors.BranchNotAllowed;
        var customer = await patients.GetByIdAsync(c.PatientId, ct);
        if (customer is null || customer.IsAnonymised) return Errors.NotFound("Customer", c.PatientId);
        if ((await items.GetByIdsAsync([c.ItemId], ct)).Count == 0) return Errors.NotFound("Item", c.ItemId);

        var dispensedOn = c.DispensedOn ?? clock.Today;
        if (dispensedOn > clock.Today) return Error.Validation("Reminder.Date", "The supply cannot start in the future.");

        var reminder = RefillReminder.Schedule(currentUser.TenantId, customer.Id, c.ItemId, c.BranchId, null, dispensedOn, c.DaysOfSupply,
            rules.Customers.RefillReminderLeadDays);
        await RefillScheduling.ReplaceAsync(messaging, [reminder], ct);
        return reminder.Id;
    }
}

/// <summary>The refill reminders screen: due or sent in a period, optionally of one status.</summary>
[RequiresPermission(Permissions.CustomersHealth)]
public sealed record GetRefillRemindersQuery(DateOnly From, DateOnly To, RefillReminderStatus? Status = null)
    : IQuery<IReadOnlyList<RefillReminderDto>>;

internal sealed class GetRefillRemindersHandler(IMessagingRepository messaging)
    : IRequestHandler<GetRefillRemindersQuery, IReadOnlyList<RefillReminderDto>>
{
    public async Task<Result<IReadOnlyList<RefillReminderDto>>> HandleAsync(GetRefillRemindersQuery q, CancellationToken ct) =>
        q.To < q.From
            ? Error.Validation("Reminder.Dates", "The end date is before the start date.")
            : Result<IReadOnlyList<RefillReminderDto>>.Success(await messaging.GetRemindersAsync(q.From, q.To, q.Status, ct));
}

internal static class RefillScheduling
{
    /// <summary>A new supply replaces the reminders still waiting for the same medicine.</summary>
    public static async Task ReplaceAsync(IMessagingRepository messaging, IReadOnlyList<RefillReminder> reminders, CancellationToken ct)
    {
        if (reminders.Count == 0) return;

        var older = await messaging.GetScheduledRemindersAsync(reminders[0].PatientId, reminders.Select(r => r.ItemId), ct);
        foreach (var reminder in older) reminder.Cancel("Refilled before the reminder was due.");
        if (older.Count > 0) await messaging.UpdateRemindersAsync(older, ct);

        await messaging.AddRemindersAsync(reminders, ct);
    }
}

/// <summary>
/// The job: due reminders become messages (AC-CRM-1), but only for customers who consented to
/// reminders and have a mobile; the others are marked "skipped" with the reason.
/// </summary>
[NoUserRequired]
public sealed record QueueDueRefillRemindersCommand(int BatchSize = 200) : ICommand<int>;

internal sealed class QueueDueRefillRemindersHandler(IMessagingRepository messaging, IClock clock, BusinessRules rules)
    : IRequestHandler<QueueDueRefillRemindersCommand, int>
{
    public async Task<Result<int>> HandleAsync(QueueDueRefillRemindersCommand c, CancellationToken ct)
    {
        var queued = 0;
        foreach (var due in await messaging.GetDueRemindersAsync(clock.Today, c.BatchSize, ct))
        {
            var reminder = due.Reminder;
            if (due.IsAnonymised) reminder.Skip("The customer was anonymised.");
            else if (!due.HasConsent) reminder.Skip("No consent to refill reminders.");
            else if (string.IsNullOrWhiteSpace(due.Mobile)) reminder.Skip("No mobile number.");
            else
            {
                var values = new Dictionary<string, string>
                {
                    ["name"] = due.PatientName,
                    ["item"] = due.ItemName,
                    ["date"] = reminder.RunsOutOn.ToString("d/M", CultureInfo.InvariantCulture),
                    ["link"] = string.Format(CultureInfo.InvariantCulture, rules.Customers.ReorderLinkTemplate, reminder.Id)
                };
                var body = MessageTemplate.Fill(rules.Customers.RefillReminderTemplate, values);
                var message = OutboundMessage.Queue(reminder.TenantId, reminder.PatientId, rules.Customers.ReminderChannel, due.Mobile!,
                    body, MessagePurpose.RefillReminder, reminder.Id, clock.UtcNow,
                    [values["name"], values["item"], values["date"], values["link"]]);   // INT-02, in the template's order
                await messaging.AddMessagesAsync([message], ct);
                reminder.MarkSent(message.Id);
                queued++;
            }
            await messaging.UpdateRemindersAsync([reminder], ct);
        }
        return queued;
    }
}

#endregion

#region The message queue

/// <summary>
/// The job: sends queued messages within the allowed Cairo hours. A pharmacy without a provider for the
/// channel gets an SMS fallback if it has SMS, otherwise its messages wait without blocking other
/// pharmacies; a failure is retried until the attempts run out.
/// </summary>
[NoUserRequired]
public sealed record SendQueuedMessagesCommand(int BatchSize = 100) : ICommand<int>;

internal sealed class SendQueuedMessagesHandler(IMessagingRepository messaging, IMessageGateway gateway, Integrations.IIntegrationHealth health,
    IClock clock, BusinessRules rules) : IRequestHandler<SendQueuedMessagesCommand, int>
{
    private static readonly TimeZoneInfo Cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");

    public async Task<Result<int>> HandleAsync(SendQueuedMessagesCommand c, CancellationToken ct)
    {
        // Customers are messaged only in the allowed hours; scheduled reports to staff go at the time they chose (REP-08).
        var hour = TimeZoneInfo.ConvertTimeFromUtc(clock.UtcNow, Cairo).Hour;
        var quietHours = hour < rules.Customers.SendFromHour || hour >= rules.Customers.SendUntilHour;

        var sent = 0;
        foreach (var message in await messaging.GetQueuedMessagesAsync(c.BatchSize, quietHours, clock.UtcNow, ct))
        {
            // INT-02: WhatsApp gets the approved template with its values; the same text serves SMS.
            var result = await gateway.SendAsync(message, ct);
            if (result.Outcome == MessageOutcome.NotConfigured)
            {
                // INT-03: no WhatsApp for this pharmacy, but SMS is connected: send it by SMS. With neither, wait.
                if (!(message.Channel == MessageChannel.WhatsApp && await gateway.IsConfiguredAsync(message.TenantId, MessageChannel.Sms, ct)
                      && message.FallBackToSms("WhatsApp is not connected")))
                    message.Defer(clock.UtcNow.AddMinutes(rules.Customers.UnconfiguredRetryMinutes),
                        $"No {message.Channel} provider is connected for this pharmacy yet.");
                await messaging.UpdateMessageAsync(message, ct);
                continue;
            }

            var type = message.Channel == MessageChannel.WhatsApp ? Domain.Integrations.IntegrationType.WhatsApp : Domain.Integrations.IntegrationType.Sms;
            if (result.Outcome == MessageOutcome.Sent)
            {
                message.MarkSent(result.ProviderMessageId, clock.UtcNow);
                sent++;
            }
            else
            {
                var error = result.Error ?? "The provider refused the message.";
                // INT-03: a WhatsApp failure goes again by SMS; only an SMS failure counts toward giving up.
                if (!message.FallBackToSms(error)) message.MarkFailed(error, rules.Customers.MessageMaxAttempts);
            }

            await messaging.UpdateMessageAsync(message, ct);
            await health.RecordAsync(message.TenantId, type, result.Outcome == MessageOutcome.Sent, result.Error, ct);   // INT-11
        }
        return sent;
    }
}

#endregion

#region Segments and campaigns (CRM-07, BR-CRM-1)

public sealed record SegmentPreviewDto(int Matched, int WithMarketingConsent, int WillReceive);

/// <summary>How many customers a segment matches, and how many of them may be messaged.</summary>
[RequiresPermission(Permissions.CampaignsManage)]
public sealed record PreviewSegmentQuery(SegmentCriteria Criteria) : IQuery<SegmentPreviewDto>;

internal sealed class PreviewSegmentHandler(IMessagingRepository messaging, IClock clock) : IRequestHandler<PreviewSegmentQuery, SegmentPreviewDto>
{
    public async Task<Result<SegmentPreviewDto>> HandleAsync(PreviewSegmentQuery q, CancellationToken ct)
    {
        var audience = await messaging.GetAudienceAsync(q.Criteria, clock.UtcNow, ct);
        return new SegmentPreviewDto(audience.Count, audience.Count(a => a.HasMarketingConsent),
            audience.Count(a => a.HasMarketingConsent && !string.IsNullOrWhiteSpace(a.Mobile)));
    }
}

/// <param name="Body">The text; {name} becomes the customer's name.</param>
[RequiresPermission(Permissions.CampaignsManage)]
public sealed record CreateCampaignCommand(string Name, MessageChannel Channel, string Body, SegmentCriteria Criteria) : ICommand<int>;

internal sealed class CreateCampaignHandler(IMessagingRepository messaging, ICurrentUser currentUser, IClock clock)
    : IRequestHandler<CreateCampaignCommand, int>
{
    public async Task<Result<int>> HandleAsync(CreateCampaignCommand c, CancellationToken ct) =>
        await messaging.AddCampaignAsync(Campaign.Draft(currentUser.TenantId, c.Name, c.Channel, c.Body, c.Criteria ?? new SegmentCriteria(),
            currentUser.UserId, clock.UtcNow), ct);
}

/// <summary>BR-CRM-1: queues the campaign's messages for consenting customers only. Returns how many were queued.</summary>
[RequiresPermission(Permissions.CampaignsManage)]
public sealed record SendCampaignCommand(int CampaignId) : ICommand<int>;

internal sealed class SendCampaignHandler(IMessagingRepository messaging, IClock clock, IAuditTrail audit)
    : IRequestHandler<SendCampaignCommand, int>
{
    public async Task<Result<int>> HandleAsync(SendCampaignCommand c, CancellationToken ct)
    {
        var campaign = await messaging.GetCampaignAsync(c.CampaignId, ct);
        if (campaign is null) return Errors.NotFound("Campaign", c.CampaignId);

        var messages = campaign.Send(await messaging.GetAudienceAsync(campaign.Criteria, clock.UtcNow, ct), clock.UtcNow);
        if (messages.Count > 0) await messaging.AddMessagesAsync(messages, ct);
        await messaging.UpdateCampaignAsync(campaign, ct);

        await audit.RecordAsync("Customers", "CampaignSent", campaign.Id,
            newValue: $"{campaign.RecipientCount} of {campaign.MatchedCount} matched customers", ct: ct);
        return campaign.RecipientCount;
    }
}

[RequiresPermission(Permissions.CampaignsManage)]
public sealed record GetCampaignsQuery : IQuery<IReadOnlyList<CampaignDto>>;

internal sealed class GetCampaignsHandler(IMessagingRepository messaging) : IRequestHandler<GetCampaignsQuery, IReadOnlyList<CampaignDto>>
{
    public async Task<Result<IReadOnlyList<CampaignDto>>> HandleAsync(GetCampaignsQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<CampaignDto>>.Success(await messaging.GetCampaignsAsync(ct));
}

#endregion
