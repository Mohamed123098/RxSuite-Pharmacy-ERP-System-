using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Integrations;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Integrations;

// USE CASES (BRD 8.16 INT-09, BR-INT-2, US-INT-2): API clients for a chain's own systems, and the OAuth2
// client-credentials grant that gives them a short-lived access token. Only plans with the API can use it.

#region Plan check (BR-INT-2)

internal static class ApiPlan
{
    /// <summary>The tenant's requests per minute, or null when its plan has no API.</summary>
    public static async Task<int?> RateAsync(int tenantId, IPlatformRepository platform, BusinessRules rules, CancellationToken ct)
    {
        var subscription = await platform.GetSubscriptionAsync(tenantId, ct);
        if (subscription is null) return null;
        var code = subscription.IsTrial
            ? rules.Subscription.TrialPlanCode
            : (await platform.GetPlansAsync(ct)).FirstOrDefault(p => p.Id == subscription.PlanId)?.Code;
        return code is not null && rules.Integrations.ApiRequestsPerMinute.TryGetValue(code, out var rate) ? rate : null;
    }

    public static readonly Error NoApi = Error.Forbidden("Api.Plan", "The public API comes with the Pro and Enterprise plans.");
}

#endregion

#region Clients

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record CreateApiClientCommand(string Name, IReadOnlyList<string> Scopes) : ICommand<ApiClientCreated>;

internal sealed class CreateApiClientHandler(IApiClientRepository clients, IPlatformRepository platform, ICurrentUser currentUser, IClock clock,
    BusinessRules rules, IAuditTrail audit) : IRequestHandler<CreateApiClientCommand, ApiClientCreated>
{
    public async Task<Result<ApiClientCreated>> HandleAsync(CreateApiClientCommand c, CancellationToken ct)
    {
        if (await ApiPlan.RateAsync(currentUser.TenantId, platform, rules, ct) is null) return ApiPlan.NoApi;

        var (client, secret) = ApiClient.Create(currentUser.TenantId, c.Name, c.Scopes ?? [], currentUser.UserId, clock.UtcNow);
        var id = await clients.AddAsync(client, ct);
        await audit.RecordAsync("Integrations", "ApiClientCreated", id, newValue: $"{client.Name}: {string.Join(" ", client.Scopes)}", ct: ct);
        return new ApiClientCreated(id, client.ClientId, secret, client.Scopes);
    }
}

[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record GetApiClientsQuery : IQuery<IReadOnlyList<ApiClientDto>>;

internal sealed class GetApiClientsHandler(IApiClientRepository clients) : IRequestHandler<GetApiClientsQuery, IReadOnlyList<ApiClientDto>>
{
    public async Task<Result<IReadOnlyList<ApiClientDto>>> HandleAsync(GetApiClientsQuery q, CancellationToken ct) =>
        (await clients.GetAllAsync(ct)).Select(c => new ApiClientDto(c.Id, c.Name, c.ClientId, c.Scopes, c.IsActive, c.CreatedAtUtc, c.LastUsedAtUtc)).ToList();
}

/// <summary>Revoking takes effect at once: the guard checks the client on every call, not only at token time.</summary>
[RequiresPermission(Permissions.IntegrationsManage)]
public sealed record RevokeApiClientCommand(int Id) : ICommand<Unit>;

internal sealed class RevokeApiClientHandler(IApiClientRepository clients, IAuditTrail audit) : IRequestHandler<RevokeApiClientCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(RevokeApiClientCommand c, CancellationToken ct)
    {
        var client = await clients.GetAsync(c.Id, ct);
        if (client is null) return Errors.NotFound("ApiClient", c.Id);
        client.Revoke();
        await clients.UpdateAsync(client, ct);
        await audit.RecordAsync("Integrations", "ApiClientRevoked", client.Id, newValue: client.Name, ct: ct);
        return Unit.Value;
    }
}

#endregion

#region Token (OAuth2 client credentials)

/// <summary>The token endpoint: client id and secret for an access token with the scopes asked for (all of the client's by default).</summary>
[NoUserRequired]
public sealed record IssueApiTokenCommand(string ClientId, string ClientSecret, string? Scope = null) : ICommand<ApiTokenGrant>;

internal sealed class IssueApiTokenHandler(IApiClientRepository clients, IPlatformRepository platform, IClock clock, BusinessRules rules)
    : IRequestHandler<IssueApiTokenCommand, ApiTokenGrant>
{
    /// <summary>One answer for an unknown client and a wrong secret, so the endpoint does not reveal which client ids exist.</summary>
    private static readonly Error InvalidClient = Error.Unauthorized("invalid_client", "The client id or secret is wrong, or the client was revoked.");

    public async Task<Result<ApiTokenGrant>> HandleAsync(IssueApiTokenCommand c, CancellationToken ct)
    {
        var client = string.IsNullOrWhiteSpace(c.ClientId) ? null : await clients.GetByClientIdAsync(c.ClientId.Trim(), ct);
        if (client is null || !client.Verify(c.ClientSecret)) return InvalidClient;

        var status = await platform.GetTenantStatusAsync(client.TenantId, ct);
        if (status is null or Domain.Platform.TenantStatus.Cancelled) return InvalidClient;
        if (await ApiPlan.RateAsync(client.TenantId, platform, rules, ct) is not { } rate) return ApiPlan.NoApi;

        var scopes = client.Grant(c.Scope);
        if (scopes.Count == 0) return Error.Validation("invalid_scope", $"The client has none of the scopes asked for ({c.Scope}).");

        client.MarkUsed(clock.UtcNow);
        await clients.UpdateAsync(client, ct);
        return new ApiTokenGrant(client.TenantId, client.Id, client.ClientId, client.Name, scopes, rate, rules.Integrations.ApiTokenMinutes * 60);
    }
}

#endregion
