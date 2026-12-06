using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Integrations;
using RxSuite.Domain.Integrations;
using RxSuite.Infrastructure.Persistence.Connection;

namespace RxSuite.Infrastructure.Persistence.Repositories;

// REPOSITORIES for BRD 8.16 (16_Integrations.sql). Alerts, health records and webhook deliveries also
// happen in background jobs with no user, so those methods take the tenant from their arguments.

#region Notifications

internal sealed class NotificationRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), INotificationRepository
{
    private readonly ICurrentUser _user = currentUser;

    public Task<IReadOnlyList<NotificationRecipient>> GetRecipientsAsync(int tenantId, NotificationType type, string? permission, int? branchId,
        int? onlyUserId, CancellationToken ct) =>
        QueryAsync<NotificationRecipient>("dbo.usp_Notification_GetRecipients", new
        {
            TenantId = tenantId, Type = (byte)type, Permission = permission, BranchId = branchId, OnlyUserId = onlyUserId
        }, ct);

    public Task<bool> ExistsAsync(int tenantId, NotificationType type, string dedupKey, CancellationToken ct) =>
        ExecuteScalarAsync<bool>("dbo.usp_Notification_Exists", new { TenantId = tenantId, Type = (byte)type, DedupKey = dedupKey }, ct);

    public async Task AddAsync(IReadOnlyList<Notification> notifications, CancellationToken ct)
    {
        foreach (var tenant in notifications.GroupBy(n => n.TenantId))
        {
            var list = tenant.ToList();
            var ids = await QueryAsync<IdRow>("dbo.usp_Notification_InsertMany", new
            {
                TenantId = tenant.Key, CreatedAtUtc = list[0].CreatedAtUtc,
                NotificationsJson = Json(list.Select((n, i) => new
                {
                    Ordinal = i, n.UserId, Type = (byte)n.Type, n.BranchId, n.Title, n.Body, n.ReferenceId, n.DedupKey
                })),
                DeliveriesJson = Json(list.SelectMany((n, i) => n.Deliveries.Select(d => new { Ordinal = i, Channel = (byte)d.Channel, Status = (byte)d.Status, d.Detail })))
            }, ct);
            foreach (var row in ids) list[row.Ordinal].AssignId(row.Id);
        }
    }

    public Task<IReadOnlyList<Notification>> GetForUserAsync(bool unreadOnly, int max, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_Notification_GetForUser", Scoped(new { UserId = _user.UserId, UnreadOnly = unreadOnly, Max = max }), async grid =>
        {
            var list = (await grid.ReadAsync<Notification>()).ToList();
            var deliveries = (await grid.ReadAsync<DeliveryRow>()).ToLookup(d => d.NotificationId);
            foreach (var n in list) n.LoadDeliveries(deliveries[n.Id].Select(d => new NotificationDelivery(d.Channel, d.Status, d.Detail)));
            return (IReadOnlyList<Notification>)list;
        }, ct);

    public Task<int> CountUnreadAsync(CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_Notification_CountUnread", Scoped(new { UserId = _user.UserId }), ct);

    public Task MarkReadAsync(IReadOnlyList<long>? ids, DateTime nowUtc, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Notification_MarkRead", Scoped(new { UserId = _user.UserId, IdsJson = ids is null ? null : Json(ids), NowUtc = nowUtc }), ct);

    public async Task<IReadOnlyList<(NotificationType Type, NotificationChannels Channels)>> GetPreferencesAsync(CancellationToken ct) =>
        (await QueryAsync<PreferenceRow>("dbo.usp_NotificationPreference_Get", Scoped(new { UserId = _user.UserId }), ct))
            .Select(p => (p.Type, p.Channels)).ToList();

    public Task SetPreferencesAsync(IReadOnlyList<(NotificationType Type, NotificationChannels Channels)> preferences, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_NotificationPreference_Set", Scoped(new
        {
            UserId = _user.UserId, PreferencesJson = Json(preferences.Select(p => new { Type = (byte)p.Type, Channels = (byte)p.Channels }))
        }), ct);

    public Task<IReadOnlyList<NotificationLogRow>> GetLogAsync(DateTime fromUtc, DateTime toUtc, NotificationType? type, CancellationToken ct) =>
        QueryAsync<NotificationLogRow>("dbo.usp_Notification_GetLog", Scoped(new { FromUtc = fromUtc, ToUtc = toUtc, Type = (byte?)type }), ct);

    public Task<IReadOnlyList<StockAlertCounts>> GetStockAlertCountsAsync(DateOnly today, DateOnly nearExpiryUntil, CancellationToken ct) =>
        QueryAsync<StockAlertCounts>("dbo.usp_Notification_GetStockAlertCounts", new { Today = today, NearExpiryUntil = nearExpiryUntil }, ct);

    private sealed class IdRow { public int Ordinal { get; set; } public long Id { get; set; } }
    private sealed class DeliveryRow
    {
        public long NotificationId { get; set; }
        public NotificationChannels Channel { get; set; }
        public DeliveryStatus Status { get; set; }
        public string? Detail { get; set; }
    }
    private sealed class PreferenceRow { public NotificationType Type { get; set; } public NotificationChannels Channels { get; set; } }
}

#endregion

#region Integrations

internal sealed class IntegrationRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IIntegrationRepository
{
    public async Task<Integration?> GetAsync(int tenantId, IntegrationType type, CancellationToken ct) =>
        (await QueryAsync<Integration>("dbo.usp_Integration_Get", new { TenantId = tenantId, Type = (byte)type }, ct)).SingleOrDefault();

    public Task<IReadOnlyList<Integration>> GetAllForTenantAsync(int tenantId, CancellationToken ct) =>
        QueryAsync<Integration>("dbo.usp_Integration_Get", new { TenantId = tenantId, Type = (byte?)null }, ct);

    public Task SaveAsync(Integration i, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Integration_Save", new
        {
            i.TenantId, Type = (byte)i.Type, i.Provider, i.ProtectedCredentials, i.CredentialKeys, i.ExternalId, i.IsEnabled, Status = (byte)i.Status, i.LastSuccessAtUtc,
            i.LastFailureAtUtc, i.LastError, i.ConsecutiveFailures, i.UpdatedAtUtc
        }, ct);

    public async Task<Integration?> GetByExternalIdAsync(IntegrationType type, string externalId, CancellationToken ct) =>
        (await QueryAsync<Integration>("dbo.usp_Integration_GetByExternalId", new { Type = (byte)type, ExternalId = externalId }, ct)).SingleOrDefault();

    public Task<IReadOnlyList<QueueHealthRow>> GetQueuesAsync(DateTime nowUtc, CancellationToken ct) =>
        QueryAsync<QueueHealthRow>("dbo.usp_Integration_GetQueues", Scoped(new { NowUtc = nowUtc }), ct);
}

#endregion

#region API clients

internal sealed class ApiClientRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IApiClientRepository
{
    public async Task<int> AddAsync(ApiClient c, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_ApiClient_Insert", Scoped(new
        {
            c.Name, c.ClientId, c.SecretHash, Scopes = string.Join(' ', c.Scopes), c.IsActive, c.CreatedBy, c.CreatedAtUtc
        }), ct);
        c.AssignId(id);
        return id;
    }

    public async Task<ApiClient?> GetByClientIdAsync(string clientId, CancellationToken ct) =>
        Load(await QueryAsync<ClientRow>("dbo.usp_ApiClient_GetByClientId", new { ClientId = clientId }, ct)).SingleOrDefault();

    public async Task<ApiClient?> GetAsync(int id, CancellationToken ct) =>
        Load(await QueryAsync<ClientRow>("dbo.usp_ApiClient_GetMany", Scoped(new { Id = (int?)id }), ct)).SingleOrDefault();

    public async Task<IReadOnlyList<ApiClient>> GetAllAsync(CancellationToken ct) =>
        Load(await QueryAsync<ClientRow>("dbo.usp_ApiClient_GetMany", Scoped(new { Id = (int?)null }), ct)).ToList();

    public Task UpdateAsync(ApiClient c, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_ApiClient_Update", new { c.TenantId, c.Id, c.IsActive, c.LastUsedAtUtc }, ct);

    /// <summary>The scopes are one space-separated column.</summary>
    private static IEnumerable<ApiClient> Load(IEnumerable<ClientRow> rows) => rows.Select(r => ApiClient.Load(r.Id, r.TenantId, r.Name, r.ClientId,
        r.SecretHash, r.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries), r.IsActive, r.CreatedBy, r.CreatedAtUtc, r.LastUsedAtUtc));

    private sealed class ClientRow
    {
        public int Id { get; set; }
        public int TenantId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string ClientId { get; set; } = string.Empty;
        public string SecretHash { get; set; } = string.Empty;
        public string Scopes { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public int CreatedBy { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? LastUsedAtUtc { get; set; }
    }
}

#endregion

#region Webhooks

internal sealed class WebhookRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IWebhookRepository
{
    public async Task<int> AddSubscriptionAsync(WebhookSubscription s, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_WebhookSubscription_Insert", new
        {
            s.TenantId, s.Url, Events = string.Join(',', s.Events), s.ProtectedSecret, s.IsActive, s.CreatedAtUtc
        }, ct);
        s.AssignId(id);
        return id;
    }

    public async Task<IReadOnlyList<WebhookSubscription>> GetSubscriptionsAsync(int tenantId, CancellationToken ct) =>
        (await QueryAsync<SubscriptionRow>("dbo.usp_WebhookSubscription_GetMany", new { TenantId = tenantId, Id = (int?)null }, ct)).Select(ToSubscription).ToList();

    public async Task<WebhookSubscription?> GetSubscriptionAsync(int tenantId, int subscriptionId, CancellationToken ct) =>
        (await QueryAsync<SubscriptionRow>("dbo.usp_WebhookSubscription_GetMany", new { TenantId = tenantId, Id = (int?)subscriptionId }, ct))
            .Select(ToSubscription).SingleOrDefault();

    public Task UpdateSubscriptionAsync(WebhookSubscription s, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_WebhookSubscription_Update", new { s.TenantId, s.Id, s.IsActive, s.ConsecutiveFailures, s.DisabledReason }, ct);

    public async Task AddDeliveriesAsync(IReadOnlyList<WebhookDelivery> deliveries, CancellationToken ct)
    {
        foreach (var tenant in deliveries.GroupBy(d => d.TenantId))
            await ExecuteAsync("dbo.usp_WebhookDelivery_InsertMany", new
            {
                TenantId = tenant.Key, CreatedAtUtc = tenant.First().CreatedAtUtc,
                DeliveriesJson = Json(tenant.Select(d => new { d.SubscriptionId, d.Event, d.Payload }))
            }, ct);
    }

    public Task<IReadOnlyList<WebhookDelivery>> GetDueDeliveriesAsync(DateTime nowUtc, int max, CancellationToken ct) =>
        QueryAsync<WebhookDelivery>("dbo.usp_WebhookDelivery_GetDue", new { NowUtc = nowUtc, Max = max }, ct);

    public async Task<WebhookDelivery?> GetDeliveryAsync(long deliveryId, CancellationToken ct) =>
        (await QueryAsync<WebhookDelivery>("dbo.usp_WebhookDelivery_GetMany", Scoped(new
        {
            Id = (long?)deliveryId, SubscriptionId = (int?)null, Status = (byte?)null, Max = 1
        }), ct)).SingleOrDefault();

    public Task<IReadOnlyList<WebhookDelivery>> GetDeliveriesAsync(int? subscriptionId, WebhookDeliveryStatus? status, int max, CancellationToken ct) =>
        QueryAsync<WebhookDelivery>("dbo.usp_WebhookDelivery_GetMany", Scoped(new
        {
            Id = (long?)null, SubscriptionId = subscriptionId, Status = (byte?)status, Max = max
        }), ct);

    public Task UpdateDeliveryAsync(WebhookDelivery d, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_WebhookDelivery_Update", new
        {
            d.TenantId, d.Id, Status = (byte)d.Status, d.Attempts, d.NextAttemptAtUtc, d.LastStatusCode, d.LastError, d.DeliveredAtUtc
        }, ct);

    private static WebhookSubscription ToSubscription(SubscriptionRow r) => WebhookSubscription.Load(r.Id, r.TenantId, r.Url,
        r.Events.Split(',', StringSplitOptions.RemoveEmptyEntries), r.ProtectedSecret, r.IsActive, r.ConsecutiveFailures, r.DisabledReason, r.CreatedAtUtc);

    private sealed class SubscriptionRow
    {
        public int Id { get; set; }
        public int TenantId { get; set; }
        public string Url { get; set; } = string.Empty;
        public string Events { get; set; } = string.Empty;
        public string ProtectedSecret { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public int ConsecutiveFailures { get; set; }
        public string? DisabledReason { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}

#endregion

#region Public API and imports

internal sealed class PublicApiRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IPublicApiRepository
{
    public Task<IReadOnlyList<ApiItem>> GetItemsAsync(DateTime? changedSinceUtc, int skip, int take, CancellationToken ct) =>
        QueryAsync<ApiItem>("dbo.usp_Api_GetItems", Scoped(new { Skip = skip, Take = take }), ct);

    public Task<IReadOnlyList<ApiStock>> GetStockAsync(int? branchId, DateOnly today, int skip, int take, CancellationToken ct) =>
        QueryAsync<ApiStock>("dbo.usp_Api_GetStock", Scoped(new { BranchId = branchId, Today = today, Skip = skip, Take = take }), ct);

    public Task<IReadOnlyList<ApiSale>> GetSalesAsync(DateTime fromUtc, DateTime toUtc, int? branchId, int skip, int take, CancellationToken ct) =>
        QueryAsync<ApiSale>("dbo.usp_Api_GetSales", Scoped(new { FromUtc = fromUtc, ToUtc = toUtc, BranchId = branchId, Skip = skip, Take = take }), ct);

    public Task<IReadOnlyList<ApiCustomer>> GetCustomersAsync(DateTime? createdSinceUtc, int skip, int take, CancellationToken ct) =>
        QueryAsync<ApiCustomer>("dbo.usp_Api_GetCustomers", Scoped(new { CreatedSinceUtc = createdSinceUtc, Skip = skip, Take = take }), ct);

    public Task<IReadOnlyList<ApiOrder>> GetOrdersAsync(DateTime fromUtc, DateTime toUtc, int skip, int take, CancellationToken ct) =>
        QueryAsync<ApiOrder>("dbo.usp_Api_GetOrders", Scoped(new { FromUtc = fromUtc, ToUtc = toUtc, Skip = skip, Take = take }), ct);
}

internal sealed class ImportRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IImportRepository
{
    public Task<IReadOnlyList<ItemCodeRow>> GetItemsByCodeAsync(IEnumerable<string> codes, CancellationToken ct) =>
        QueryAsync<ItemCodeRow>("dbo.usp_Import_GetItemsByCode", Scoped(new { CodesJson = Json(codes.Where(c => c.Length > 0).Distinct()) }), ct);

    public Task<IReadOnlyList<string>> GetExistingBarcodesAsync(IEnumerable<string> barcodes, CancellationToken ct) =>
        QueryAsync<string>("dbo.usp_Import_GetExistingBarcodes", Scoped(new { BarcodesJson = Json(barcodes.Distinct()) }), ct);

    public Task<int> AddJobAsync(ImportKind kind, string fileName, int? branchId, bool dryRun, int total, int valid, int invalid, int imported,
        byte[]? errorFile, DateTime nowUtc, CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_ImportJob_Insert", ScopedWithUser(new
        {
            Kind = (byte)kind, FileName = fileName.Length <= 200 ? fileName : fileName[..200], BranchId = branchId, DryRun = dryRun, TotalRows = total,
            ValidRows = valid, InvalidRows = invalid, Imported = imported, ErrorFile = errorFile, CreatedAtUtc = nowUtc
        }), ct);

    public Task<IReadOnlyList<ImportJobRow>> GetJobsAsync(int max, CancellationToken ct) =>
        QueryAsync<ImportJobRow>("dbo.usp_ImportJob_GetMany", Scoped(new { Max = max }), ct);

    public async Task<(string FileName, byte[] Content)?> GetErrorFileAsync(int jobId, CancellationToken ct) =>
        (await QueryAsync<ErrorFileRow>("dbo.usp_ImportJob_GetErrorFile", Scoped(new { JobId = jobId }), ct)).FirstOrDefault() is { } r
            ? (r.FileName, r.ErrorFile)
            : null;

    private sealed class ErrorFileRow { public string FileName { get; set; } = string.Empty; public byte[] ErrorFile { get; set; } = []; }
}

#endregion
