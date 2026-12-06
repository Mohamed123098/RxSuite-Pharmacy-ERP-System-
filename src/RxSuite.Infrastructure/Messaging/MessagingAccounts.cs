using System.Text.Json;
using RxSuite.Application.Abstractions;
using RxSuite.Domain.Integrations;

namespace RxSuite.Infrastructure.Messaging;

// Finds the WhatsApp or SMS account a pharmacy sends from: its own (Integrations screen, credentials
// decrypted here and nowhere else), else RxSuite's shared account, else none. A pharmacy that switched its
// own integration off gets none: it chose not to send on that channel.

#region Accounts

internal sealed record WhatsAppAccount(string PhoneNumberId, string AccessToken, string Language, bool IsShared);

internal sealed record SmsAccount(string Username, string Password, string Sender, string Environment, bool IsShared);

internal sealed class MessagingAccounts(IIntegrationRepository integrations, ISecretProtector protector, MessagingOptions options)
{
    // One lookup per pharmacy and channel for the life of the scope (one queue run, one webhook).
    private readonly Dictionary<(int, IntegrationType), object?> cache = new();

    public async Task<WhatsAppAccount?> WhatsAppAsync(int tenantId, CancellationToken ct) =>
        (WhatsAppAccount?)await GetAsync(tenantId, IntegrationType.WhatsApp, ct);

    public async Task<SmsAccount?> SmsAsync(int tenantId, CancellationToken ct) =>
        (SmsAccount?)await GetAsync(tenantId, IntegrationType.Sms, ct);

    private async Task<object?> GetAsync(int tenantId, IntegrationType type, CancellationToken ct)
    {
        if (cache.TryGetValue((tenantId, type), out var known)) return known;

        var integration = await integrations.GetAsync(tenantId, type, ct);
        object? account = integration switch
        {
            { IsEnabled: false } => null,
            { ProtectedCredentials: { Length: > 0 } secret } => Own(type, Read(secret)),
            _ => Shared(type)
        };
        cache[(tenantId, type)] = account;
        return account;
    }

    private Dictionary<string, string> Read(string protectedCredentials)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(protector.Unprotect(protectedCredentials)) ?? [];
        }
        catch (Exception e) when (e is JsonException or System.Security.Cryptography.CryptographicException)
        {
            return [];   // unreadable (the key ring changed): treated as not configured, so the owner re-enters them
        }
    }

    private object? Own(IntegrationType type, Dictionary<string, string> c) => type switch
    {
        IntegrationType.WhatsApp when c.TryGetValue("phoneNumberId", out var id) && c.TryGetValue("accessToken", out var token) =>
            new WhatsAppAccount(id, token, Language(c.GetValueOrDefault("language")), false),
        IntegrationType.Sms when c.TryGetValue("username", out var user) && c.TryGetValue("password", out var password)
                                 && c.TryGetValue("sender", out var sender) =>
            new SmsAccount(user, password, sender, c.GetValueOrDefault("environment") ?? "1", false),
        _ => null
    };

    private object? Shared(IntegrationType type)
    {
        var w = options.WhatsApp;
        var s = options.Sms;
        return type switch
        {
            IntegrationType.WhatsApp when w.SharedPhoneNumberId.Length > 0 && w.SharedAccessToken.Length > 0 =>
                new WhatsAppAccount(w.SharedPhoneNumberId, w.SharedAccessToken, Language(null), true),
            IntegrationType.Sms when s.SharedUsername.Length > 0 && s.SharedPassword.Length > 0 && s.SharedSender.Length > 0 =>
                new SmsAccount(s.SharedUsername, s.SharedPassword, s.SharedSender, s.SharedEnvironment, true),
            _ => null
        };
    }

    private string Language(string? chosen) =>
        (chosen ?? options.WhatsApp.DefaultLanguage).Trim().ToLowerInvariant() is "en" ? "en" : "ar";
}

#endregion
