using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Online;
using RxSuite.Domain.Common;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Integrations;

namespace RxSuite.Application.Features.Integrations;

// USE CASES for what WhatsApp sends back (INT-02, INT-03, BR-INT-1, ONL-03). Meta posts one webhook for the
// whole RxSuite app; the Api checks its signature, reads it, and hands these commands the facts:
//   - status reports on messages RxSuite sent (delivered, read, failed), matched by WhatsApp's message id;
//   - messages customers sent to a pharmacy's number, matched to the pharmacy by its phone number id.

#region Command: status reports (BR-INT-1, INT-03)

/// <param name="ProviderMessageId">WhatsApp's id for the message (wamid...), as returned when it was sent.</param>
/// <param name="Error">Meta's reason when the status is Failed.</param>
public sealed record ProviderStatusReport(string ProviderMessageId, ProviderStatus Status, DateTime AtUtc, string? Error = null);

/// <summary>
/// Records delivered and read, and sends a message that WhatsApp could not deliver again by SMS (INT-03).
/// Unknown ids are ignored: Meta also reports on messages sent from WhatsApp Manager by hand.
/// Returns how many messages changed.
/// </summary>
[NoUserRequired]
public sealed record ApplyWhatsAppStatusesCommand(IReadOnlyList<ProviderStatusReport> Reports) : ICommand<int>;

internal sealed class ApplyWhatsAppStatusesHandler(IMessagingRepository messaging, IIntegrationHealth health)
    : IRequestHandler<ApplyWhatsAppStatusesCommand, int>
{
    public async Task<Result<int>> HandleAsync(ApplyWhatsAppStatusesCommand c, CancellationToken ct)
    {
        var changed = 0;
        // A webhook can report the same message more than once (sent, then delivered): apply them in time order.
        foreach (var report in (c.Reports ?? []).Where(r => !string.IsNullOrWhiteSpace(r.ProviderMessageId)).OrderBy(r => r.AtUtc).ThenBy(r => r.Status))
        {
            var message = await messaging.GetMessageByProviderIdAsync(report.ProviderMessageId, ct);
            if (message is null || !message.ApplyProviderStatus(report.Status, report.AtUtc, report.Error)) continue;

            await messaging.ApplyProviderStatusAsync(message, ct);
            changed++;
            // INT-11: a message WhatsApp gave up on counts against WhatsApp's health, like a refused send.
            if (report.Status == ProviderStatus.Failed)
                await health.RecordAsync(message.TenantId, IntegrationType.WhatsApp, false, report.Error ?? "Delivery failed", ct);
        }
        return changed;
    }
}

#endregion

#region Query: an incoming message's pharmacy (ONL-03)

/// <param name="TenantId">The pharmacy whose WhatsApp number received the message.</param>
/// <param name="Image">The photo the customer sent (a prescription), fetched from WhatsApp; null if none or unavailable.</param>
public sealed record IncomingWhatsAppContext(int TenantId, UploadedImage? Image);

/// <summary>
/// Finds the pharmacy that owns the WhatsApp number a message was sent to, and fetches the photo with that
/// pharmacy's access. Nothing is saved here: ReceiveWhatsAppMessageCommand then turns it into an order.
/// </summary>
[NoUserRequired]
public sealed record PrepareIncomingWhatsAppQuery(string PhoneNumberId, string? MediaId) : IQuery<IncomingWhatsAppContext>;

internal sealed class PrepareIncomingWhatsAppHandler(IIntegrationRepository integrations, IWhatsAppMediaDownloader media)
    : IRequestHandler<PrepareIncomingWhatsAppQuery, IncomingWhatsAppContext>
{
    public async Task<Result<IncomingWhatsAppContext>> HandleAsync(PrepareIncomingWhatsAppQuery q, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q.PhoneNumberId)) return Error.Validation("WhatsApp.Number", "The message names no phone number.");
        var integration = await integrations.GetByExternalIdAsync(IntegrationType.WhatsApp, q.PhoneNumberId.Trim(), ct);
        if (integration is null || !integration.IsEnabled)
            return Error.Validation("WhatsApp.Number", "No pharmacy has this WhatsApp number connected.");

        var image = string.IsNullOrWhiteSpace(q.MediaId) ? null : await media.DownloadAsync(integration.TenantId, q.MediaId, ct);
        return new IncomingWhatsAppContext(integration.TenantId, image);
    }
}

#endregion
