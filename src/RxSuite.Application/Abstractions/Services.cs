using RxSuite.Domain.Tax;

namespace RxSuite.Application.Abstractions;

// PORTS (Dependency Inversion): what the use cases need from the outside world.
// The Api and Infrastructure layers provide the adapters.

#region Who is calling

/// <summary>The logged-in user of the current request. Filled from the access token by the Api layer.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    int TenantId { get; }
    int UserId { get; }
    string UserName { get; }

    /// <summary>POS-07: the largest discount this user may give alone.</summary>
    decimal MaxDiscountPercent { get; }
    bool Has(string permission);

    /// <summary>USR-03: data and actions are limited to the user's branches.</summary>
    bool CanAccessBranch(int branchId);
}

#endregion

#region Time

/// <summary>The clock, behind an interface so tests can fix the date.</summary>
public interface IClock
{
    DateTime UtcNow { get; }

    /// <summary>Today's date in Cairo (NFR-09), used for expiry, trials and renewals.</summary>
    DateOnly Today { get; }
}

#endregion

#region Security

/// <summary>Hashes and verifies passwords and PINs (NFR-06: never stored in clear).</summary>
public interface ISecretHasher
{
    string Hash(string secret);
    bool Verify(string hash, string secret);
}

#endregion

#region Egyptian Tax Authority

public enum EtaOutcome { Accepted, Rejected, Unavailable }

/// <summary>What ETA answered for one document.</summary>
public sealed record EtaSubmissionResult(EtaOutcome Outcome, string? Uuid = null, string? LongId = null,
    string? QrCode = null, string? Errors = null);

/// <summary>
/// ADAPTER port for the ETA e-receipt / e-invoice API (ACC-03). The real adapter signs the
/// document and calls ETA; it is not part of this build (see README).
/// </summary>
public interface IEtaGateway
{
    Task<EtaSubmissionResult> SubmitAsync(EtaDocument document, CancellationToken cancellationToken);
}

#endregion

#region Prescription images (RX-05, BR-RX-3)

/// <summary>
/// ADAPTER port for storing prescription images. BR-RX-3: images are health data, so the store
/// keeps them encrypted; reading one is logged by the use case that asks for it.
/// </summary>
public interface IPrescriptionImageStore
{
    /// <summary>Encrypts and stores the image, and returns the key to find it again.</summary>
    Task<string> SaveAsync(int tenantId, byte[] content, CancellationToken cancellationToken);

    /// <summary>Reads and decrypts an image of the tenant.</summary>
    Task<byte[]> ReadAsync(int tenantId, string storageKey, CancellationToken cancellationToken);

    /// <summary>CRM-08: removes a stored document for good. A key that is already gone is not an error.</summary>
    Task DeleteAsync(int tenantId, string storageKey, CancellationToken cancellationToken);
}

#endregion

#region Insurer eligibility (INS-03)

/// <summary>What an insurer's eligibility API answered. Checked is false when there is no API for it.</summary>
public sealed record EligibilityResult(bool Checked, bool Eligible, string? Reference, string? Message);

/// <summary>ADAPTER port for insurers' eligibility APIs. Without one, the cashier confirms by phone (INS-03).</summary>
public interface IInsuranceEligibilityGateway
{
    Task<EligibilityResult> CheckAsync(string insurerCode, string memberId, CancellationToken cancellationToken);
}

#endregion

#region Online payments (BRD 8.12, Paymob)

public sealed record PaymentLinkResult(bool Configured, string? Url = null, string? Reference = null);

public enum RefundOutcome { Refunded, Failed, NotConfigured }

public sealed record RefundResult(RefundOutcome Outcome, string? Reference = null, string? Error = null);

/// <summary>PORT to the online payment provider (Paymob): payment links and refunds to the original method.</summary>
public interface IOnlinePaymentGateway
{
    Task<PaymentLinkResult> CreateLinkAsync(int tenantId, long orderId, decimal amount, string? mobile, CancellationToken ct);

    /// <summary>BR-ONL-2: back to the card or wallet that paid.</summary>
    Task<RefundResult> RefundAsync(int tenantId, string paymentReference, decimal amount, CancellationToken ct);
}

#endregion

#region Customer messages (CRM-05, CRM-07)

public enum MessageOutcome { Sent, Failed, NotConfigured }

public sealed record MessageSendResult(MessageOutcome Outcome, string? ProviderMessageId = null, string? Error = null);

/// <summary>
/// PORT to the WhatsApp and SMS providers. Each pharmacy connects its own accounts (INT-11); the adapter
/// finds the pharmacy's provider for the message's channel, or answers NotConfigured.
/// </summary>
public interface IMessageGateway
{
    /// <summary>
    /// Sends one message: on WhatsApp as its approved template with the template's values (INT-02), by SMS as
    /// its plain text. Sent means the provider accepted it; delivery is reported later (BR-INT-1).
    /// </summary>
    Task<MessageSendResult> SendAsync(RxSuite.Domain.Customers.OutboundMessage message, CancellationToken ct);

    /// <summary>Whether the pharmacy can send on a channel at all (to decide on an SMS fallback, INT-03).</summary>
    Task<bool> IsConfiguredAsync(int tenantId, RxSuite.Domain.Customers.MessageChannel channel, CancellationToken ct);
}

/// <summary>PORT. Fetches a photo a customer sent the pharmacy on WhatsApp (ONL-03), with the pharmacy's own access.</summary>
public interface IWhatsAppMediaDownloader
{
    /// <returns>The image, or null when it cannot be fetched (expired, too large, not an image).</returns>
    Task<RxSuite.Application.Features.Online.UploadedImage?> DownloadAsync(int tenantId, string mediaId, CancellationToken ct);
}

/// <summary>PORT. Encrypts the secrets the application must read back later (provider credentials, webhook signing secrets).</summary>
public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string protectedText);
}

/// <summary>PORT. Posts one signed webhook event to a customer's address (INT-09).</summary>
public interface IWebhookSender
{
    Task<RxSuite.Application.Features.Integrations.WebhookSendResult> SendAsync(string url, string eventName, string payload, string signature,
        long deliveryId, CancellationToken ct);
}

/// <summary>PORT. Reads the first sheet of an Excel workbook (.xlsx) or a CSV into named columns (INT-10).</summary>
public interface IImportFileReader
{
    RxSuite.Application.Features.Integrations.ImportSheet Read(byte[] content, string fileName);
}

#endregion
