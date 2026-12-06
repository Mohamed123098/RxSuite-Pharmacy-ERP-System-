using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;

namespace RxSuite.Domain.Customers;

// BRD 8.11 messages to customers:
//   CRM-05 / AC-CRM-1  refill reminders worked out from the quantity and the dose (days of supply)
//   CRM-07 / BR-CRM-1  segments and campaigns, sent only to customers with marketing consent
// Both go through one queue of outgoing WhatsApp/SMS messages, sent by a background job.

#region Refill reminders (CRM-05, AC-CRM-1)

public enum RefillReminderStatus : byte { Scheduled = 1, Sent = 2, Skipped = 3, Cancelled = 4 }

/// <summary>
/// AGGREGATE ROOT. "This medicine runs out on day X": the reminder is due a few days before
/// (AC-CRM-1: 30 days' supply on 1 March, reminded on 26 March with 5 days' notice).
/// </summary>
public sealed class RefillReminder : TenantEntity<long>
{
    public int PatientId { get; private set; }
    public int ItemId { get; private set; }
    public int BranchId { get; private set; }
    public long? SaleId { get; private set; }
    public DateOnly DispensedOn { get; private set; }
    public int DaysOfSupply { get; private set; }
    public DateOnly RunsOutOn { get; private set; }
    public DateOnly DueOn { get; private set; }
    public RefillReminderStatus Status { get; private set; }
    public long? MessageId { get; private set; }
    public string? Note { get; private set; }

    private RefillReminder() { }

    public static RefillReminder Schedule(int tenantId, int patientId, int itemId, int branchId, long? saleId, DateOnly dispensedOn,
        int daysOfSupply, int leadDays)
    {
        if (daysOfSupply <= 0) throw new DomainException("The days of supply must be at least 1.");
        if (leadDays < 0) throw new DomainException("The reminder notice cannot be negative.");

        var runsOut = dispensedOn.AddDays(daysOfSupply);
        var due = runsOut.AddDays(-leadDays);
        return new RefillReminder
        {
            TenantId = tenantId, PatientId = patientId, ItemId = itemId, BranchId = branchId, SaleId = saleId,
            DispensedOn = dispensedOn, DaysOfSupply = daysOfSupply, RunsOutOn = runsOut,
            DueOn = due < dispensedOn ? dispensedOn : due, Status = RefillReminderStatus.Scheduled
        };
    }

    /// <summary>
    /// Days of supply from the prescription's dose: units given / (units per dose x doses a day).
    /// Unknown when the dose was not written.
    /// </summary>
    public static int? DaysOfSupplyFor(int baseUnits, decimal? doseUnits, int? frequencyPerDay) =>
        doseUnits is > 0 && frequencyPerDay is > 0 && baseUnits > 0
            ? Math.Max(1, (int)Math.Floor(baseUnits / (doseUnits.Value * frequencyPerDay.Value)))
            : null;

    public bool IsDue(DateOnly today) => Status == RefillReminderStatus.Scheduled && DueOn <= today;

    /// <summary>The customer came back before the reminder: the newer supply has its own reminder.</summary>
    public void Cancel(string reason)
    {
        if (Status != RefillReminderStatus.Scheduled) return;
        Status = RefillReminderStatus.Cancelled;
        Note = reason;
    }

    public void MarkSent(long messageId)
    {
        if (Status != RefillReminderStatus.Scheduled) throw new DomainException("Only a scheduled reminder can be sent.");
        Status = RefillReminderStatus.Sent;
        MessageId = messageId;
    }

    /// <summary>Due, but not sent: no consent, no mobile, or the customer was anonymised. The reason is kept.</summary>
    public void Skip(string reason)
    {
        if (Status != RefillReminderStatus.Scheduled) return;
        Status = RefillReminderStatus.Skipped;
        Note = reason;
    }
}

#endregion

#region Outgoing messages

public enum MessageChannel : byte { WhatsApp = 1, Sms = 2 }
public enum MessagePurpose : byte { RefillReminder = 1, Campaign = 2, OrderUpdate = 3, Report = 4, Alert = 5 }  // 4 a scheduled report, 5 an alert to staff (INT-01)
/// <summary>Delivered and Read come from the provider's status callbacks after the message was sent (BR-INT-1).</summary>
public enum MessageStatus : byte { Queued = 1, Sent = 2, Failed = 3, Cancelled = 4, Delivered = 5, Read = 6 }

/// <summary>What the provider reported about a message after accepting it.</summary>
public enum ProviderStatus : byte { Sent = 1, Delivered = 2, Read = 3, Failed = 4 }

/// <summary>
/// AGGREGATE ROOT. One WhatsApp or SMS message waiting in the queue or sent: to a customer, or to a
/// member of staff (a scheduled report, REP-08), in which case there is no patient.
/// </summary>
public sealed class OutboundMessage : TenantEntity<long>
{
    public int? PatientId { get; private set; }
    public MessageChannel Channel { get; private set; }
    public string Mobile { get; private set; } = string.Empty;
    public string Body { get; private set; } = string.Empty;
    public MessagePurpose Purpose { get; private set; }

    /// <summary>The reminder or campaign the message belongs to.</summary>
    public long ReferenceId { get; private set; }
    public MessageStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public string? LastError { get; private set; }
    public string? ProviderMessageId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? SentAtUtc { get; private set; }
    public DateTime? DeliveredAtUtc { get; private set; }
    public DateTime? ReadAtUtc { get; private set; }

    /// <summary>A queued message is not picked up before this time (no provider yet for its pharmacy, or a retry wait).</summary>
    public DateTime? NextAttemptAtUtc { get; private set; }

    /// <summary>INT-02: the values of the WhatsApp template's variables, in order, as JSON (the column as stored).</summary>
    public string? TemplateParametersJson { get; private set; }

    private OutboundMessage() { }

    /// <summary>INT-02: the values of the WhatsApp template's numbered variables, in order.</summary>
    public IReadOnlyList<string> TemplateParameters =>
        TemplateParametersJson is null ? [] : System.Text.Json.JsonSerializer.Deserialize<List<string>>(TemplateParametersJson) ?? [];

    /// <param name="templateParameters">The values of the WhatsApp template's variables; the body is the same message as plain text (SMS).</param>
    public static OutboundMessage Queue(int tenantId, int patientId, MessageChannel channel, string mobile, string body,
        MessagePurpose purpose, long referenceId, DateTime nowUtc, IReadOnlyList<string>? templateParameters = null)
    {
        if (string.IsNullOrWhiteSpace(mobile)) throw new DomainException("The customer has no mobile number.");
        if (string.IsNullOrWhiteSpace(body)) throw new DomainException("The message is empty.");
        if (body.Length > 1000) throw new DomainException("A message can have at most 1,000 characters.");

        var message = new OutboundMessage
        {
            TenantId = tenantId, PatientId = patientId, Channel = channel, Mobile = mobile, Body = body.Trim(),
            Purpose = purpose, ReferenceId = referenceId, Status = MessageStatus.Queued, CreatedAtUtc = nowUtc
        };
        if (templateParameters is { Count: > 0 })
        {
            var expected = Integrations.WhatsAppTemplates.VariablesOf(message.Template);
            if (templateParameters.Count != expected)
                throw new DomainException($"Template {message.Template} has {expected} variable(s), not {templateParameters.Count}.");
            message.TemplateParametersJson = System.Text.Json.JsonSerializer.Serialize(templateParameters.Select(p => p ?? string.Empty));
        }
        return message;
    }

    /// <summary>REP-08: a report for the owner or a manager. Staff asked for the time, so quiet hours do not apply.</summary>
    public static OutboundMessage QueueToStaff(int tenantId, MessageChannel channel, string mobile, string body, long referenceId, DateTime nowUtc,
        IReadOnlyList<string>? templateParameters = null)
    {
        var message = Queue(tenantId, 0, channel, mobile, body, MessagePurpose.Report, referenceId, nowUtc, templateParameters);
        message.PatientId = null;
        return message;
    }

    /// <summary>INT-01: an alert for a member of staff who chose to get it by WhatsApp or SMS.</summary>
    public static OutboundMessage QueueAlert(int tenantId, MessageChannel channel, string mobile, string body, long notificationId, DateTime nowUtc,
        IReadOnlyList<string>? templateParameters = null)
    {
        var message = Queue(tenantId, 0, channel, mobile, body, MessagePurpose.Alert, notificationId, nowUtc, templateParameters);
        message.PatientId = null;
        return message;
    }

    /// <summary>Customer messages wait for the allowed hours; reports and alerts to staff do not.</summary>
    public bool RespectsQuietHours => Purpose is not (MessagePurpose.Report or MessagePurpose.Alert);

    /// <summary>INT-02: the WhatsApp template this message is sent with.</summary>
    public string Template => Integrations.WhatsAppTemplates.For(Purpose);

    /// <summary>
    /// INT-03: WhatsApp refused the message (no WhatsApp on the number, template rejected, provider down), so
    /// it goes again by SMS, with the attempts counted afresh. An SMS failure has no further fallback.
    /// </summary>
    public bool FallBackToSms(string error)
    {
        if (Channel != MessageChannel.WhatsApp || Status != MessageStatus.Queued) return false;
        Channel = MessageChannel.Sms;
        Attempts = 0;
        NextAttemptAtUtc = null;
        LastError = $"WhatsApp failed ({(error.Length > 200 ? error[..200] : error)}); sent by SMS";
        return true;
    }

    public void MarkSent(string? providerMessageId, DateTime nowUtc)
    {
        Attempts++;
        Status = MessageStatus.Sent;
        ProviderMessageId = providerMessageId;
        SentAtUtc = nowUtc;
        NextAttemptAtUtc = null;
        // Keep the note of an SMS fallback (INT-03) so the log says why this went by SMS.
        if (LastError is null || !LastError.StartsWith("WhatsApp failed", StringComparison.Ordinal)) LastError = null;
    }

    /// <summary>
    /// The pharmacy has no provider for this channel yet: the message waits, without using up an attempt,
    /// and the queue moves on to other pharmacies' messages.
    /// </summary>
    public void Defer(DateTime untilUtc, string reason)
    {
        if (Status != MessageStatus.Queued) return;
        NextAttemptAtUtc = untilUtc;
        LastError = reason.Length <= 300 ? reason : reason[..300];
    }

    /// <summary>
    /// BR-INT-1: the provider's later report on a message it accepted. Reports can arrive out of order, so a
    /// message never steps back (a late "delivered" does not undo "read"). A WhatsApp message that fails after
    /// it was accepted (the number has no WhatsApp, the user blocked templates) goes again by SMS (INT-03).
    /// Returns true when the message changed.
    /// </summary>
    public bool ApplyProviderStatus(ProviderStatus status, DateTime atUtc, string? error = null)
    {
        if (Status is MessageStatus.Queued or MessageStatus.Cancelled or MessageStatus.Failed) return false;
        switch (status)
        {
            case ProviderStatus.Delivered when Status == MessageStatus.Sent:
                Status = MessageStatus.Delivered;
                DeliveredAtUtc = atUtc;
                return true;
            case ProviderStatus.Read when Status is MessageStatus.Sent or MessageStatus.Delivered:
                Status = MessageStatus.Read;
                DeliveredAtUtc ??= atUtc;
                ReadAtUtc = atUtc;
                return true;
            case ProviderStatus.Failed when Status != MessageStatus.Read:
                var reason = string.IsNullOrWhiteSpace(error) ? "The provider could not deliver the message." : error;
                if (Channel == MessageChannel.WhatsApp)
                {
                    Status = MessageStatus.Queued;
                    ProviderMessageId = null;
                    SentAtUtc = null;
                    DeliveredAtUtc = null;
                    return FallBackToSms(reason);
                }
                Status = MessageStatus.Failed;
                LastError = reason.Length <= 300 ? reason : reason[..300];
                return true;
            default:
                return false;
        }
    }

    /// <summary>A failed attempt stays queued for a retry until the attempts run out.</summary>
    public void MarkFailed(string error, int maxAttempts)
    {
        Attempts++;
        LastError = error;
        if (Attempts >= maxAttempts) Status = MessageStatus.Failed;
    }

    public void Cancel()
    {
        if (Status == MessageStatus.Queued) Status = MessageStatus.Cancelled;
    }
}

/// <summary>Fills the placeholders of a message template: {name}, {item}, {date}, {link}.</summary>
public static class MessageTemplate
{
    public static string Fill(string template, IReadOnlyDictionary<string, string> values) =>
        values.Aggregate(template, (text, pair) => text.Replace("{" + pair.Key + "}", pair.Value, StringComparison.OrdinalIgnoreCase));
}

#endregion

#region Segments and campaigns (CRM-07, BR-CRM-1)

/// <summary>
/// Who a campaign is for, e.g. "diabetic patients" (ConditionCode = DIABETES) or "inactive 60 days"
/// (InactiveDays = 60). Empty criteria mean every customer.
/// </summary>
public sealed record SegmentCriteria(string? ConditionCode = null, int? InactiveDays = null, int? BranchId = null, string? TierName = null);

/// <summary>A customer matched by a segment, with what the campaign needs to decide whether to message them.</summary>
public sealed record AudienceMember(int PatientId, string FullName, string? Mobile, bool HasMarketingConsent);

public enum CampaignStatus : byte { Draft = 1, Sent = 2 }

/// <summary>AGGREGATE ROOT. A message to a segment, by SMS or WhatsApp.</summary>
public sealed class Campaign : TenantEntity<int>
{
    public string Name { get; private set; } = string.Empty;
    public MessageChannel Channel { get; private set; }
    public string Body { get; private set; } = string.Empty;
    public string? ConditionCode { get; private set; }
    public int? InactiveDays { get; private set; }
    public int? BranchId { get; private set; }
    public string? TierName { get; private set; }
    public CampaignStatus Status { get; private set; }
    public int MatchedCount { get; private set; }
    public int RecipientCount { get; private set; }
    public int CreatedBy { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? SentAtUtc { get; private set; }

    public SegmentCriteria Criteria => new(ConditionCode, InactiveDays, BranchId, TierName);

    private Campaign() { }

    public static Campaign Draft(int tenantId, string name, MessageChannel channel, string body, SegmentCriteria criteria,
        int createdBy, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("The campaign needs a name.");
        if (!Enum.IsDefined(channel)) throw new DomainException("The channel is not valid.");
        if (string.IsNullOrWhiteSpace(body) || body.Length > 1000) throw new DomainException("The message needs 1 to 1,000 characters.");
        if (criteria.InactiveDays is <= 0) throw new DomainException("Inactive days must be above zero.");

        return new Campaign
        {
            TenantId = tenantId, Name = name.Trim(), Channel = channel, Body = body.Trim(),
            ConditionCode = criteria.ConditionCode?.Trim().ToUpperInvariant() is { Length: > 0 } code ? code : null,
            InactiveDays = criteria.InactiveDays, BranchId = criteria.BranchId,
            TierName = string.IsNullOrWhiteSpace(criteria.TierName) ? null : criteria.TierName.Trim(),
            Status = CampaignStatus.Draft, CreatedBy = createdBy, CreatedAtUtc = nowUtc
        };
    }

    /// <summary>
    /// BR-CRM-1: messages only for customers with marketing consent and a mobile. Returns the messages
    /// to queue; the campaign keeps how many matched and how many were reached.
    /// </summary>
    public IReadOnlyList<OutboundMessage> Send(IEnumerable<AudienceMember> audience, DateTime nowUtc)
    {
        if (Status != CampaignStatus.Draft) throw new DomainException("This campaign was already sent.");

        var matched = audience.ToList();
        var messages = matched
            .Where(m => m.HasMarketingConsent && !string.IsNullOrWhiteSpace(m.Mobile))
            .Select(m =>
            {
                var text = MessageTemplate.Fill(Body, new Dictionary<string, string> { ["name"] = m.FullName });
                return OutboundMessage.Queue(TenantId, m.PatientId, Channel, m.Mobile!, text, MessagePurpose.Campaign, Id, nowUtc,
                    [FirstName(m.FullName), text]);   // INT-02: "Hello {{1}}, {{2}} ..."
            })
            .ToList();

        MatchedCount = matched.Count;
        RecipientCount = messages.Count;
        Status = CampaignStatus.Sent;
        SentAtUtc = nowUtc;
        return messages;
    }

    private static string FirstName(string fullName) => fullName.Trim().Split(' ', 2)[0];
}

#endregion
