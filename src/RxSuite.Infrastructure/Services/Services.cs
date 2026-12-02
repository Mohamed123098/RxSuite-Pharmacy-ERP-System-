using Microsoft.AspNetCore.Identity;
using RxSuite.Application.Abstractions;
using RxSuite.Domain.Tax;

namespace RxSuite.Infrastructure.Services;

#region Clock

/// <summary>The real clock. "Today" is the date in Cairo (NFR-09), whatever the server's time zone.</summary>
internal sealed class SystemClock : IClock
{
    private static readonly TimeZoneInfo Cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");

    public DateTime UtcNow => DateTime.UtcNow;
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Cairo));
}

#endregion

#region Secret hashing

/// <summary>
/// ADAPTER over ASP.NET Core's built-in password hasher (PBKDF2 with a random salt per hash).
/// Used for passwords and PINs; nothing is ever stored in clear (NFR-06).
/// </summary>
internal sealed class SecretHasher : ISecretHasher
{
    private static readonly object NoUser = new();
    private readonly PasswordHasher<object> _hasher = new();

    public string Hash(string secret) => _hasher.HashPassword(NoUser, secret);

    public bool Verify(string hash, string secret) =>
        _hasher.VerifyHashedPassword(NoUser, hash, secret) != PasswordVerificationResult.Failed;
}

#endregion

#region ETA gateway placeholder

/// <summary>
/// Stands in until the real ETA adapter is written (signing + the ETA API, ACC-01/03).
/// It answers "unavailable", so documents stay safely in the queue and nothing is lost.
/// </summary>
internal sealed class UnconfiguredEtaGateway : IEtaGateway
{
    public Task<EtaSubmissionResult> SubmitAsync(EtaDocument document, CancellationToken cancellationToken) =>
        Task.FromResult(new EtaSubmissionResult(EtaOutcome.Unavailable));
}

/// <summary>
/// ADAPTER used until an insurer's eligibility API is connected (INS-03). It answers "not checked",
/// so the counter calls the insurer and types the reference number they give on the phone.
/// Each insurer with an API gets its own adapter behind the same port.
/// </summary>
internal sealed class UnconfiguredInsuranceEligibilityGateway : IInsuranceEligibilityGateway
{
    public Task<EligibilityResult> CheckAsync(string insurerCode, string memberId, CancellationToken ct) =>
        Task.FromResult(new EligibilityResult(Checked: false, Eligible: false, Reference: null, Message: null));
}

#endregion

/// <summary>
/// ADAPTER used until a WhatsApp Business or SMS provider is connected (CRM-05, CRM-07). It answers
/// "not configured", so messages wait in the queue and leave as soon as a real adapter replaces it.
/// </summary>
internal sealed class UnconfiguredMessageGateway : IMessageGateway
{
    public Task<MessageSendResult> SendAsync(RxSuite.Domain.Customers.MessageChannel channel, string mobile, string body, CancellationToken ct) =>
        Task.FromResult(new MessageSendResult(MessageOutcome.NotConfigured));
}

/// <summary>
/// ADAPTER used until Paymob is connected (BRD 8.12). No payment link is made, so the quote asks the
/// customer to confirm by message, and refunds wait for the accountant (BR-ONL-2).
/// </summary>
internal sealed class UnconfiguredOnlinePaymentGateway : IOnlinePaymentGateway
{
    public Task<PaymentLinkResult> CreateLinkAsync(int tenantId, long orderId, decimal amount, string? mobile, CancellationToken ct) =>
        Task.FromResult(new PaymentLinkResult(false));

    public Task<RefundResult> RefundAsync(int tenantId, string paymentReference, decimal amount, CancellationToken ct) =>
        Task.FromResult(new RefundResult(RefundOutcome.NotConfigured));
}
