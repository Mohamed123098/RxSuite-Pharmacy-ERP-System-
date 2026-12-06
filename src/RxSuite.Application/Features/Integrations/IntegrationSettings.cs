using System.Text.Json;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Integrations;

namespace RxSuite.Application.Features.Integrations;

// USE CASES (BRD 8.16 INT-11 and key data "Integration"): connect a provider with its credentials (kept
// encrypted, never shown back), and the health screen: each provider's state and the retry queues.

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

        var integration = await integrations.GetAsync(currentUser.TenantId, c.Type, ct) ?? Integration.Track(currentUser.TenantId, c.Type, clock.UtcNow);
        integration.Configure(c.Provider, protector.Protect(JsonSerializer.Serialize(credentials)), credentials.Keys, c.Enabled, clock.UtcNow);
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
