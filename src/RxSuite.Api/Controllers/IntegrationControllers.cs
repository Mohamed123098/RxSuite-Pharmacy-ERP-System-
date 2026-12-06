using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using RxSuite.Api.Common;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Integrations;
using RxSuite.Domain.Integrations;

namespace RxSuite.Api.Controllers;

// ENDPOINTS for BRD 8.16: notifications and preferences, integrations and health, API clients,
// webhooks, the import wizard, the OAuth2 token endpoint and the public API v1.

#region Notifications (INT-01, US-INT-1, BR-INT-1)

[Route("api/notifications")]
public sealed class NotificationsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record ReadRequest(IReadOnlyList<long>? Ids);
    public sealed record PreferencesRequest(IReadOnlyList<PreferenceDto> Preferences);

    /// <summary>The bell: my notifications and the unread count.</summary>
    [HttpGet]
    public Task<ActionResult<MyNotificationsDto>> Mine([FromQuery] bool unreadOnly = false, [FromQuery] int max = 50, CancellationToken ct = default) =>
        Send(new GetMyNotificationsQuery(unreadOnly, max), ct);

    /// <summary>Marks the given notifications read, or all when no ids are sent.</summary>
    [HttpPost("read")]
    public Task<IActionResult> Read([FromBody] ReadRequest? r, CancellationToken ct) => SendNoContent(new MarkNotificationsReadCommand(r?.Ids), ct);

    [HttpGet("preferences")]
    public Task<ActionResult<IReadOnlyList<PreferenceDto>>> Preferences(CancellationToken ct) => Send(new GetMyNotificationPreferencesQuery(), ct);

    /// <summary>My channels per alert type (flags: InApp, Push, Email, Sms, WhatsApp; None switches an alert off).</summary>
    [HttpPut("preferences")]
    public Task<IActionResult> SetPreferences([FromBody] PreferencesRequest r, CancellationToken ct) =>
        SendNoContent(new SetMyNotificationPreferencesCommand(r.Preferences), ct);

    /// <summary>BR-INT-1: every alert and how each channel went.</summary>
    [HttpGet("log")]
    public Task<ActionResult<IReadOnlyList<NotificationLogRow>>> Log([FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] NotificationType? type,
        CancellationToken ct) => Send(new GetNotificationLogQuery(from, to, type), ct);
}

#endregion

#region Integrations, API clients and webhooks (INT-09, INT-11)

[Route("api/integrations")]
public sealed class IntegrationsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    public sealed record ConfigureRequest(string Provider, IReadOnlyDictionary<string, string> Credentials, bool Enabled = true);
    public sealed record ApiClientRequest(string Name, IReadOnlyList<string> Scopes);
    public sealed record WebhookRequest(string Url, IReadOnlyList<string> Events);

    /// <summary>INT-11: each provider's state and the retry queues.</summary>
    [HttpGet("health")]
    public Task<ActionResult<IntegrationHealthDto>> Health(CancellationToken ct) => Send(new GetIntegrationHealthQuery(), ct);

    /// <summary>Connects a provider; the credentials are stored encrypted and never returned.</summary>
    [HttpPut("{type}")]
    public Task<IActionResult> Configure(IntegrationType type, [FromBody] ConfigureRequest r, CancellationToken ct) =>
        SendNoContent(new ConfigureIntegrationCommand(type, r.Provider, r.Credentials, r.Enabled), ct);

    [HttpGet("api-clients")]
    public Task<ActionResult<IReadOnlyList<ApiClientDto>>> ApiClients(CancellationToken ct) => Send(new GetApiClientsQuery(), ct);

    /// <summary>Returns the client secret once.</summary>
    [HttpPost("api-clients")]
    public Task<ActionResult<ApiClientCreated>> CreateApiClient([FromBody] ApiClientRequest r, CancellationToken ct) =>
        SendCreated(new CreateApiClientCommand(r.Name, r.Scopes), ct);

    [HttpPost("api-clients/{id:int}/revoke")]
    public Task<IActionResult> RevokeApiClient(int id, CancellationToken ct) => SendNoContent(new RevokeApiClientCommand(id), ct);

    [HttpGet("webhooks")]
    public Task<ActionResult<IReadOnlyList<WebhookSubscriptionDto>>> Webhooks(CancellationToken ct) => Send(new GetWebhooksQuery(), ct);

    /// <summary>Returns the signing secret once.</summary>
    [HttpPost("webhooks")]
    public Task<ActionResult<WebhookCreated>> CreateWebhook([FromBody] WebhookRequest r, CancellationToken ct) =>
        SendCreated(new CreateWebhookCommand(r.Url, r.Events), ct);

    [HttpPost("webhooks/{id:int}/deactivate")]
    public Task<IActionResult> DeactivateWebhook(int id, CancellationToken ct) => SendNoContent(new DeactivateWebhookCommand(id), ct);

    [HttpGet("webhooks/deliveries")]
    public Task<ActionResult<IReadOnlyList<WebhookDeliveryDto>>> Deliveries([FromQuery] int? subscriptionId, [FromQuery] WebhookDeliveryStatus? status,
        CancellationToken ct) => Send(new GetWebhookDeliveriesQuery(subscriptionId, status), ct);

    [HttpPost("webhooks/deliveries/{id:long}/retry")]
    public Task<IActionResult> Retry(long id, CancellationToken ct) => SendNoContent(new RetryWebhookDeliveryCommand(id), ct);
}

#endregion

#region Import wizard (INT-10, AC-INT-1)

[Route("api/imports")]
public sealed class ImportsController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    /// <summary>The Excel template of a kind (Items, OpeningStock, Customers, Suppliers, Prices).</summary>
    [HttpGet("templates/{kind}")]
    public Task<IActionResult> Template(ImportKind kind, CancellationToken ct) => SendFile(new GetImportTemplateQuery(kind), ct);

    /// <summary>Checks (dryRun=true, the default) or imports an uploaded .xlsx or .csv.</summary>
    [HttpPost("{kind}")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<ActionResult<ImportResultDto>> Import(ImportKind kind, IFormFile file, [FromQuery] bool dryRun = true, [FromQuery] int? branchId = null,
        CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        return await Send(new ImportCommand(kind, file.FileName, buffer.ToArray(), branchId, dryRun), ct);
    }

    [HttpGet]
    public Task<ActionResult<IReadOnlyList<ImportJobRow>>> Jobs(CancellationToken ct) => Send(new GetImportJobsQuery(), ct);

    /// <summary>AC-INT-1: the rejected rows with their reasons, as Excel.</summary>
    [HttpGet("{jobId:int}/errors")]
    public Task<IActionResult> Errors(int jobId, CancellationToken ct) => SendFile(new GetImportErrorFileQuery(jobId), ct);

    private async Task<IActionResult> SendFile(IRequest<RxSuite.Application.Features.Controlled.ExportedFile> request, CancellationToken ct)
    {
        var result = await Dispatcher.SendAsync(request, ct);
        if (result.IsFailure) return ToProblem(result.Error);
        Response.Headers.CacheControl = "no-store";
        return File(result.Value.Content, result.Value.ContentType, result.Value.FileName);
    }
}

#endregion

#region OAuth2 token endpoint and public API v1 (INT-09, BR-INT-2)

/// <summary>
/// OAuth2 client-credentials grant (RFC 6749 §4.4): form fields grant_type, client_id, client_secret and
/// optional scope, or HTTP Basic for the client. The access token is a bearer token for /api/public/v1.
/// </summary>
[Route("api/public/oauth")]
[AllowAnonymous]
[EnableRateLimiting(RateLimits.PublicApi)]
public sealed class OAuthController(IDispatcher dispatcher, IOptionsMonitor<BearerTokenOptions> bearer, IClock clock) : ApiControllerBase(dispatcher)
{
    [HttpPost("token")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> Token([FromForm(Name = "grant_type")] string? grantType, [FromForm(Name = "client_id")] string? clientId,
        [FromForm(Name = "client_secret")] string? clientSecret, [FromForm(Name = "scope")] string? scope, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (grantType != "client_credentials") return BadRequest(new { error = "unsupported_grant_type" });

        // Client authentication by HTTP Basic is also allowed (RFC 6749 §2.3.1).
        if (clientId is null && Request.Headers.Authorization.ToString() is { } auth && auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            var pair = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..].Trim())).Split(':', 2);
            if (pair.Length == 2) (clientId, clientSecret) = (Uri.UnescapeDataString(pair[0]), Uri.UnescapeDataString(pair[1]));
        }

        var result = await Dispatcher.SendAsync(new IssueApiTokenCommand(clientId ?? string.Empty, clientSecret ?? string.Empty, scope), ct);
        if (result.IsFailure)
            return result.Error.Code switch
            {
                "invalid_client" => Unauthorized(new { error = "invalid_client", error_description = result.Error.Message }),
                "invalid_scope" => BadRequest(new { error = "invalid_scope", error_description = result.Error.Message }),
                _ => BadRequest(new { error = "unauthorized_client", error_description = result.Error.Message })
            };

        var grant = result.Value;
        var ticket = new AuthenticationTicket(TokenClaims.ToApiPrincipal(grant),
            new AuthenticationProperties { ExpiresUtc = new DateTimeOffset(clock.UtcNow, TimeSpan.Zero).AddSeconds(grant.ExpiresInSeconds) }, BearerTokenDefaults.AuthenticationScheme);
        var token = bearer.Get(BearerTokenDefaults.AuthenticationScheme).BearerTokenProtector.Protect(ticket);
        return Ok(new { access_token = token, token_type = "Bearer", expires_in = grant.ExpiresInSeconds, scope = string.Join(' ', grant.Scopes) });
    }
}

/// <summary>INT-09: read endpoints for a chain's own systems. Paged: ?page=1&amp;pageSize=100 (at most 500).</summary>
[Route("api/public/v1")]
[EnableRateLimiting(RateLimits.PublicApi)]
public sealed class PublicApiController(IDispatcher dispatcher) : ApiControllerBase(dispatcher)
{
    [HttpGet("items")]
    public Task<ActionResult<Page<ApiItem>>> Items([FromQuery] int page = 1, [FromQuery] int pageSize = 100, CancellationToken ct = default) =>
        Send(new ApiGetItemsQuery(new PageRequest(page, pageSize)), ct);

    [HttpGet("stock")]
    public Task<ActionResult<Page<ApiStock>>> Stock([FromQuery] int? branchId, [FromQuery] int page = 1, [FromQuery] int pageSize = 100,
        CancellationToken ct = default) => Send(new ApiGetStockQuery(branchId, new PageRequest(page, pageSize)), ct);

    [HttpGet("sales")]
    public Task<ActionResult<Page<ApiSale>>> Sales([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] int? branchId, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100, CancellationToken ct = default) =>
        Send(new ApiGetSalesQuery(from, to, branchId, new PageRequest(page, pageSize)), ct);

    [HttpGet("customers")]
    public Task<ActionResult<Page<ApiCustomer>>> Customers([FromQuery] DateTime? createdSince, [FromQuery] int page = 1, [FromQuery] int pageSize = 100,
        CancellationToken ct = default) => Send(new ApiGetCustomersQuery(createdSince, new PageRequest(page, pageSize)), ct);

    [HttpGet("orders")]
    public Task<ActionResult<Page<ApiOrder>>> Orders([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100, CancellationToken ct = default) => Send(new ApiGetOrdersQuery(from, to, new PageRequest(page, pageSize)), ct);
}

#endregion

#region Meta's WhatsApp webhook (INT-02, INT-03, BR-INT-1, ONL-03)

/// <summary>
/// The address entered in RxSuite's Meta app (one for every pharmacy's number). GET is Meta's check that the
/// address is ours; POST carries status reports and customers' messages, signed with the app secret.
/// Meta retries anything but a 200, so a signed batch is always acknowledged, even if one item fails.
/// </summary>
[AllowAnonymous]
[Route("api/webhooks/meta/whatsapp")]
public sealed class MetaWhatsAppWebhookController(IDispatcher dispatcher, RxSuite.Infrastructure.Messaging.MessagingOptions options,
    ILogger<MetaWhatsAppWebhookController> logger) : ApiControllerBase(dispatcher)
{
    private const int MaxBodyBytes = 1024 * 1024;

    /// <summary>Meta sends hub.mode=subscribe, our verify token and a challenge to echo back.</summary>
    [HttpGet]
    public IActionResult Verify([FromQuery(Name = "hub.mode")] string? mode, [FromQuery(Name = "hub.verify_token")] string? token,
        [FromQuery(Name = "hub.challenge")] string? challenge)
    {
        var expected = options.WhatsApp.VerifyToken;
        var ok = mode == "subscribe" && !string.IsNullOrEmpty(expected) && challenge is not null
                 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                     System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(token ?? string.Empty));
        return ok ? Content(challenge!, "text/plain") : Forbid();
    }

    /// <summary>Meta always posts JSON; any other type is refused before its body is read.</summary>
    [HttpPost]
    [Consumes("application/json")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        // The signature covers the exact bytes Meta sent, so read them before anything parses the body.
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var body = buffer.ToArray();
        if (!RxSuite.Infrastructure.Messaging.MetaWebhook.IsSignatureValid(body, Request.Headers[RxSuite.Infrastructure.Messaging.MetaWebhook.SignatureHeader],
                options.WhatsApp.AppSecret))
            return Unauthorized();

        RxSuite.Infrastructure.Messaging.MetaWebhookBatch batch;
        try
        {
            batch = RxSuite.Infrastructure.Messaging.MetaWebhook.Parse(body);
        }
        catch (System.Text.Json.JsonException)
        {
            return BadRequest();
        }

        if (batch.Statuses.Count > 0)
        {
            var applied = await Dispatcher.SendAsync(new ApplyWhatsAppStatusesCommand(batch.Statuses), ct);
            if (applied.IsFailure) logger.LogWarning("WhatsApp statuses not applied: {Error}", applied.Error.Message);
        }

        foreach (var m in batch.Messages)
        {
            // Find the pharmacy by the number written to, fetch the photo, then the order flow takes over (ONL-03).
            var context = await Dispatcher.SendAsync(new PrepareIncomingWhatsAppQuery(m.PhoneNumberId, m.MediaId), ct);
            if (context.IsFailure)
            {
                logger.LogWarning("WhatsApp message to {PhoneNumberId} ignored: {Error}", m.PhoneNumberId, context.Error.Message);
                continue;
            }
            var text = m.MediaId is not null && context.Value.Image is null
                ? $"{m.Text} [a photo that could not be fetched: ask the customer to send it again]".Trim()
                : m.Text;
            var received = await Dispatcher.SendAsync(new RxSuite.Application.Features.Online.ReceiveWhatsAppMessageCommand(
                context.Value.TenantId, m.From, m.Name, text, context.Value.Image), ct);
            if (received.IsFailure) logger.LogWarning("WhatsApp message from a customer not recorded: {Error}", received.Error.Message);
        }
        return Ok();
    }
}

#endregion
