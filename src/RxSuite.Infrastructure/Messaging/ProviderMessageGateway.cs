using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Online;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Rules;

namespace RxSuite.Infrastructure.Messaging;

// ADAPTERS behind IMessageGateway and IWhatsAppMediaDownloader: pick the pharmacy's account for the channel,
// then call WhatsApp (template + values, INT-02) or SMS Misr (plain text, INT-03).

#region Gateway

internal sealed class ProviderMessageGateway(MessagingAccounts accounts, WhatsAppCloudClient whatsApp, SmsMisrClient sms) : IMessageGateway
{
    public async Task<MessageSendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        if (message.Channel == MessageChannel.WhatsApp)
        {
            var account = await accounts.WhatsAppAsync(message.TenantId, ct);
            if (account is null) return new MessageSendResult(MessageOutcome.NotConfigured);
            // A message queued before template values existed cannot fill its template: SMS takes it instead.
            if (message.TemplateParameters.Count == 0)
                return new MessageSendResult(MessageOutcome.Failed, Error: "The message has no template values.");
            return await whatsApp.SendTemplateAsync(account, message.Mobile, message.Template, message.TemplateParameters, ct);
        }

        var smsAccount = await accounts.SmsAsync(message.TenantId, ct);
        return smsAccount is null
            ? new MessageSendResult(MessageOutcome.NotConfigured)
            : await sms.SendAsync(smsAccount, message.Mobile, message.Body, ct);
    }

    public async Task<bool> IsConfiguredAsync(int tenantId, MessageChannel channel, CancellationToken ct) =>
        channel == MessageChannel.WhatsApp
            ? await accounts.WhatsAppAsync(tenantId, ct) is not null
            : await accounts.SmsAsync(tenantId, ct) is not null;
}

#endregion

#region Media

internal sealed class WhatsAppMediaDownloader(MessagingAccounts accounts, WhatsAppCloudClient whatsApp, BusinessRules rules) : IWhatsAppMediaDownloader
{
    public async Task<UploadedImage?> DownloadAsync(int tenantId, string mediaId, CancellationToken ct)
    {
        var account = await accounts.WhatsAppAsync(tenantId, ct);
        if (account is null) return null;
        var file = await whatsApp.DownloadMediaAsync(account, mediaId, rules.Clinical.MaxImageBytes, ct);
        return file is { } f ? new UploadedImage(f.ContentType, f.Content) : null;
    }
}

#endregion
