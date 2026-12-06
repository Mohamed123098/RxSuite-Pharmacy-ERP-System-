using System.Text.Json;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Integrations;

namespace RxSuite.Application.Features.Integrations;

// USE CASES (BRD 8.16 INT-11 and key data "Integration"): connect a provider with its credentials (kept
// encrypted, never shown back), and the health screen: each provider's state and the retry queues.

#region Providers with a built adapter

/// <summary>
/// The providers RxSuite has an adapter for, and the credential fields each needs. Other integrations can be
/// saved with any fields (their adapters come later); these must be complete, or messages would fail.
/// </summary>
public static class ProviderCatalogue
{
    public sealed record Provider(IntegrationType Type, string Name, IReadOnlyList<string> Required, IReadOnlyList<string> Optional, string? ExternalIdField);

    public const string MetaCloudApi = "Meta Cloud API";
    public const string SmsMisr = "SMS Misr";

    public static readonly IReadOnlyList<Provider> All =
    [
        // INT-02: the pharmacy's WhatsApp Business number on Meta's Cloud API. language: "ar" (default) or "en".
        new(IntegrationType.WhatsApp, MetaCloudApi, ["phoneNumberId", "accessToken"], ["language", "businessAccountId"], "phoneNumberId"),
        // INT-03: SMS Misr. environment: "1" live (default), "2" test.
        new(IntegrationType.Sms, SmsMisr, ["username", "password", "sender"], ["environment"], null)
    ];

    public static Provider? Find(IntegrationType type, string name) =>
        All.FirstOrDefault(p => p.Type == type && string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Types that can only use a listed provider (sending would fail with any other).</summary>
    public static bool HasAdapters(IntegrationType type) => All.Any(p => p.Type == type);
}

#endregion

#region Command: connect a provider

/// <param name="Credentials">Field name to value, e.g. { "apiKey": "...", "senderId": "..." }.</param>
[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record ConfigureIntegrationCommand(IntegrationType Type, string Provider, IReadOnlyDictionary<string, string> Credentials, bool Enabled = true)
    : ICommand<Unit>;

internal sealed class ConfigureIntegrationHandler(IIntegrationRepository integrations, ISecretProtector protector, ICurrentUser currentUser, IClock clock,
    IAuditTrail audit) : IRequestHandler<ConfigureIntegrationCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(ConfigureIntegrationCommand c, CancellationToken ct)
    {
        if (!Enum.IsDefined(c.Type)) return Error.Validation("Integration.Type", "Unknown integration.");
        var credentials = (c.Credentials ?? new Dictionary<string, string>()).Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim());
        if (c.Enabled && credentials.Count == 0) return Error.Validation("Integration.Credentials", "Enter the provider's credentials.");

        string? externalId = null;
        if (ProviderCatalogue.HasAdapters(c.Type))
        {
            var provider = ProviderCatalogue.Find(c.Type, c.Provider);
            if (provider is null)
                return Error.Validation("Integration.Provider", $"{c.Type} supports: " +
                    string.Join(", ", ProviderCatalogue.All.Where(p => p.Type == c.Type).Select(p => p.Name)) + ".");
            var missing = provider.Required.Where(k => !credentials.ContainsKey(k)).ToList();
            if (c.Enabled && missing.Count > 0)
                return Error.Validation("Integration.Credentials", $"{provider.Name} needs: {string.Join(", ", missing)}.");
            var unknown = credentials.Keys.Except(provider.Required.Concat(provider.Optional)).ToList();
            if (unknown.Count > 0) return Error.Validation("Integration.Credentials", $"Unknown field(s) for {provider.Name}: {string.Join(", ", unknown)}.");

            // The provider's own id for the account routes its callbacks (one pharmacy per WhatsApp number).
            if (provider.ExternalIdField is { } field && credentials.TryGetValue(field, out var id))
            {
                var owner = await integrations.GetByExternalIdAsync(c.Type, id, ct);
                if (owner is not null && owner.TenantId != currentUser.TenantId)
                    return Error.Conflict("Integration.External", "This WhatsApp number is already connected to another pharmacy.");
                externalId = id;
            }
        }

        var integration = await integrations.GetAsync(currentUser.TenantId, c.Type, ct) ?? Integration.Track(currentUser.TenantId, c.Type, clock.UtcNow);
        integration.Configure(ProviderCatalogue.Find(c.Type, c.Provider)?.Name ?? c.Provider, protector.Protect(JsonSerializer.Serialize(credentials)),
            credentials.Keys, c.Enabled, clock.UtcNow, externalId);
        await integrations.SaveAsync(integration, ct);

        // The audit names the fields changed, never their values.
        await audit.RecordAsync("Integrations", "IntegrationConfigured", (int)c.Type, newValue: $"{integration.Provider}: {integration.CredentialKeys}" +
            (c.Enabled ? string.Empty : " (disabled)"), ct: ct);
        return Unit.Value;
    }
}

#endregion

#region Query: health (INT-11)

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record GetIntegrationHealthQuery : IQuery<IntegrationHealthDto>;

internal sealed class GetIntegrationHealthHandler(IIntegrationRepository integrations, ICurrentUser currentUser, IClock clock)
    : IRequestHandler<GetIntegrationHealthQuery, IntegrationHealthDto>
{
    public async Task<Result<IntegrationHealthDto>> HandleAsync(GetIntegrationHealthQuery q, CancellationToken ct)
    {
        var saved = (await integrations.GetAllForTenantAsync(currentUser.TenantId, ct)).ToDictionary(i => i.Type);
        var list = Enum.GetValues<IntegrationType>().Select(t => saved.TryGetValue(t, out var i)
                ? new IntegrationDto(t, i.Provider, i.IsEnabled, i.Status, i.CredentialKeys.Split(',', StringSplitOptions.RemoveEmptyEntries), i.LastSuccessAtUtc,
                    i.LastFailureAtUtc, i.LastError, i.ConsecutiveFailures)
                : new IntegrationDto(t, string.Empty, false, IntegrationStatus.NotConfigured, [], null, null, null, 0))
            .ToList();
        var queues = await integrations.GetQueuesAsync(clock.UtcNow, ct);
        return new IntegrationHealthDto(list, queues,
            list.All(i => i.Status is IntegrationStatus.Healthy or IntegrationStatus.NotConfigured or IntegrationStatus.Disabled)
            && queues.All(x => x.FailedLast24Hours == 0));
    }
}

#endregion
