using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Integrations;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Integrations;

// In-memory stand-ins for the BRD 8.16 repositories (16_Integrations.sql), a webhook sender that
// records what it would post, and a reversible secret protector.
partial class Db : INotificationRepository, IIntegrationRepository, IApiClientRepository, IWebhookRepository, IPublicApiRepository, IImportRepository,
    IWebhookSender, ISecretProtector, IWhatsAppMediaDownloader
{
    public Dictionary<string, RxSuite.Application.Features.Online.UploadedImage> WhatsAppMedia = new();
    Task<RxSuite.Application.Features.Online.UploadedImage?> IWhatsAppMediaDownloader.DownloadAsync(int tenantId, string mediaId, CancellationToken ct) =>
        Task.FromResult(WhatsAppMedia.GetValueOrDefault(mediaId));
    Task<Integration?> IIntegrationRepository.GetByExternalIdAsync(IntegrationType type, string externalId, CancellationToken ct) =>
        Task.FromResult(IntegrationRows.FirstOrDefault(i => i.Type == type && i.ExternalId == externalId));
    public List<Notification> Notifications = new(); public Dictionary<(int User, NotificationType Type), NotificationChannels> Prefs = new();
    public List<Integration> IntegrationRows = new(); public List<ApiClient> ApiClients = new(); public List<WebhookSubscription> Hooks = new();
    public List<WebhookDelivery> HookDeliveries = new(); public List<(string Url, string Event, string Payload, string Signature)> Posted = new();
    public Queue<WebhookSendResult> HookResults = new(); public List<(int Id, byte[]? Errors, int Valid, int Invalid, bool DryRun)> ImportJobs = new();
    public List<StockAlertCounts> StockAlerts = new();

    // Notifications
    Task<IReadOnlyList<NotificationRecipient>> INotificationRepository.GetRecipientsAsync(int t, NotificationType type, string? perm, int? branch, int? only, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NotificationRecipient>>(Users.Where(u => u.TenantId == t && u.IsActive && (only is null || u.Id == only)).Select(u => (u, r: Roles.First(r => r.Id == u.RoleId)))
            .Where(x => perm is null || x.r.Permissions.Contains(perm))
            .Where(x => branch is null || x.r.HasAllBranches || (UserBranches.GetValueOrDefault(x.u.Id) ?? []).Contains(branch.Value))
            .Where(x => !Prefs.TryGetValue((x.u.Id, type), out var c) || c != NotificationChannels.None)
            .Select(x => new NotificationRecipient { UserId = x.u.Id, FullName = x.u.FullName, Mobile = x.u.Mobile, Email = x.u.Email, Channels = Prefs.TryGetValue((x.u.Id, type), out var c) ? c : null }).ToList());
    Task<bool> INotificationRepository.ExistsAsync(int t, NotificationType type, string key, CancellationToken ct) => Task.FromResult(Notifications.Any(n => n.TenantId == t && n.Type == type && n.DedupKey == key));
    Task INotificationRepository.AddAsync(IReadOnlyList<Notification> list, CancellationToken ct) { foreach (var n in list) { n.AssignId(Notifications.Count + 1); Notifications.Add(n); } return Task.CompletedTask; }
    Task<IReadOnlyList<Notification>> INotificationRepository.GetForUserAsync(bool unread, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<Notification>>(Notifications.Where(n => n.TenantId == Me.TenantId && n.UserId == Me.UserId && (!unread || !n.IsRead)).OrderByDescending(n => n.Id).Take(max).ToList());
    Task<int> INotificationRepository.CountUnreadAsync(CancellationToken ct) => Task.FromResult(Notifications.Count(n => n.TenantId == Me.TenantId && n.UserId == Me.UserId && !n.IsRead));
    Task INotificationRepository.MarkReadAsync(IReadOnlyList<long>? ids, DateTime now, CancellationToken ct) { foreach (var n in Notifications.Where(n => n.UserId == Me.UserId && (ids is null || ids.Contains(n.Id)))) n.MarkRead(now); return Task.CompletedTask; }
    Task<IReadOnlyList<(NotificationType Type, NotificationChannels Channels)>> INotificationRepository.GetPreferencesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<(NotificationType, NotificationChannels)>>(Prefs.Where(p => p.Key.User == Me.UserId).Select(p => (p.Key.Type, p.Value)).ToList());
    Task INotificationRepository.SetPreferencesAsync(IReadOnlyList<(NotificationType Type, NotificationChannels Channels)> list, CancellationToken ct) { foreach (var p in list) Prefs[(Me.UserId, p.Type)] = p.Channels; return Task.CompletedTask; }
    Task<IReadOnlyList<NotificationLogRow>> INotificationRepository.GetLogAsync(DateTime f, DateTime to, NotificationType? type, CancellationToken ct) => Task.FromResult<IReadOnlyList<NotificationLogRow>>(Notifications
        .Where(n => n.TenantId == Me.TenantId && n.CreatedAtUtc >= f && n.CreatedAtUtc < to && (type is null || n.Type == type))
        .SelectMany(n => n.Deliveries.Select(d => new NotificationLogRow { NotificationId = n.Id, CreatedAtUtc = n.CreatedAtUtc, Type = n.Type, Title = n.Title, UserName = Users.First(u => u.Id == n.UserId).FullName, Channel = d.Channel, Status = d.Status, Detail = d.Detail,
            MessageStatus = (byte?)Messages.FirstOrDefault(m => m.Purpose == MessagePurpose.Alert && m.ReferenceId == n.Id)?.Status })).ToList());
    Task<IReadOnlyList<StockAlertCounts>> INotificationRepository.GetStockAlertCountsAsync(DateOnly today, DateOnly until, CancellationToken ct) => Task.FromResult<IReadOnlyList<StockAlertCounts>>(StockAlerts);

    // Integrations
    Task<Integration?> IIntegrationRepository.GetAsync(int t, IntegrationType type, CancellationToken ct) => Task.FromResult(IntegrationRows.FirstOrDefault(i => i.TenantId == t && i.Type == type));
    Task<IReadOnlyList<Integration>> IIntegrationRepository.GetAllForTenantAsync(int t, CancellationToken ct) => Task.FromResult<IReadOnlyList<Integration>>(IntegrationRows.Where(i => i.TenantId == t).ToList());
    Task IIntegrationRepository.SaveAsync(Integration i, CancellationToken ct) { if (!IntegrationRows.Contains(i)) IntegrationRows.Add(i); return Task.CompletedTask; }
    Task<IReadOnlyList<QueueHealthRow>> IIntegrationRepository.GetQueuesAsync(DateTime now, CancellationToken ct) => Task.FromResult<IReadOnlyList<QueueHealthRow>>([
        new QueueHealthRow { Queue = "WhatsApp / SMS", Waiting = Messages.Count(m => m.TenantId == Me.TenantId && m.Status == MessageStatus.Queued), FailedLast24Hours = Messages.Count(m => m.TenantId == Me.TenantId && m.Status == MessageStatus.Failed) },
        new QueueHealthRow { Queue = "Webhooks", Waiting = HookDeliveries.Count(d => d.TenantId == Me.TenantId && d.Status == WebhookDeliveryStatus.Pending), FailedLast24Hours = HookDeliveries.Count(d => d.TenantId == Me.TenantId && d.Status == WebhookDeliveryStatus.Failed) }]);

    // API clients
    Task<int> IApiClientRepository.AddAsync(ApiClient c, CancellationToken ct) { c.AssignId(ApiClients.Count + 1); ApiClients.Add(c); return Task.FromResult(c.Id); }
    Task<ApiClient?> IApiClientRepository.GetByClientIdAsync(string id, CancellationToken ct) => Task.FromResult(ApiClients.FirstOrDefault(c => c.ClientId == id));
    Task<ApiClient?> IApiClientRepository.GetAsync(int id, CancellationToken ct) => Task.FromResult(ApiClients.FirstOrDefault(c => c.Id == id && c.TenantId == Me.TenantId));
    Task<IReadOnlyList<ApiClient>> IApiClientRepository.GetAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiClient>>(ApiClients.Where(c => c.TenantId == Me.TenantId).ToList());
    Task IApiClientRepository.UpdateAsync(ApiClient c, CancellationToken ct) => Task.CompletedTask;

    // Webhooks
    Task<int> IWebhookRepository.AddSubscriptionAsync(WebhookSubscription s, CancellationToken ct) { s.AssignId(Hooks.Count + 1); Hooks.Add(s); return Task.FromResult(s.Id); }
    Task<IReadOnlyList<WebhookSubscription>> IWebhookRepository.GetSubscriptionsAsync(int t, CancellationToken ct) => Task.FromResult<IReadOnlyList<WebhookSubscription>>(Hooks.Where(h => h.TenantId == t).ToList());
    Task<WebhookSubscription?> IWebhookRepository.GetSubscriptionAsync(int t, int id, CancellationToken ct) => Task.FromResult(Hooks.FirstOrDefault(h => h.TenantId == t && h.Id == id));
    Task IWebhookRepository.UpdateSubscriptionAsync(WebhookSubscription s, CancellationToken ct) => Task.CompletedTask;
    Task IWebhookRepository.AddDeliveriesAsync(IReadOnlyList<WebhookDelivery> list, CancellationToken ct) { foreach (var d in list) { d.AssignId(HookDeliveries.Count + 1); HookDeliveries.Add(d); } return Task.CompletedTask; }
    Task<IReadOnlyList<WebhookDelivery>> IWebhookRepository.GetDueDeliveriesAsync(DateTime now, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<WebhookDelivery>>(HookDeliveries.Where(d => d.Status == WebhookDeliveryStatus.Pending && d.NextAttemptAtUtc <= now).Take(max).ToList());
    Task<WebhookDelivery?> IWebhookRepository.GetDeliveryAsync(long id, CancellationToken ct) => Task.FromResult(HookDeliveries.FirstOrDefault(d => d.Id == id && d.TenantId == Me.TenantId));
    Task<IReadOnlyList<WebhookDelivery>> IWebhookRepository.GetDeliveriesAsync(int? sub, WebhookDeliveryStatus? st, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<WebhookDelivery>>(HookDeliveries.Where(d => d.TenantId == Me.TenantId && (sub is null || d.SubscriptionId == sub) && (st is null || d.Status == st)).OrderByDescending(d => d.Id).Take(max).ToList());
    Task IWebhookRepository.UpdateDeliveryAsync(WebhookDelivery d, CancellationToken ct) => Task.CompletedTask;
    Task<WebhookSendResult> IWebhookSender.SendAsync(string url, string ev, string payload, string sig, long id, CancellationToken ct)
    { Posted.Add((url, ev, payload, sig)); return Task.FromResult(HookResults.Count > 0 ? HookResults.Dequeue() : new WebhookSendResult(true, 200, null)); }
    string ISecretProtector.Protect(string plain) => "enc:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plain));
    string ISecretProtector.Unprotect(string text) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(text[4..]));

    // Public API
    Task<IReadOnlyList<ApiItem>> IPublicApiRepository.GetItemsAsync(DateTime? since, int skip, int take, CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiItem>>(Items.Where(i => i.TenantId == Me.TenantId).OrderBy(i => i.Id).Skip(skip).Take(take)
        .Select(i => new ApiItem { Id = i.Id, Code = i.Code, NameEn = i.NameEn, NameAr = i.NameAr, SellingPrice = i.SellingPrice, IsRxOnly = i.IsRxOnly, IsActive = i.IsActive }).ToList());
    Task<IReadOnlyList<ApiStock>> IPublicApiRepository.GetStockAsync(int? b, DateOnly today, int skip, int take, CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiStock>>([]);
    Task<IReadOnlyList<ApiSale>> IPublicApiRepository.GetSalesAsync(DateTime f, DateTime t, int? b, int skip, int take, CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiSale>>(Sales.Where(x => x.TenantId == Me.TenantId && x.SoldAtUtc >= f && x.SoldAtUtc < t)
        .Skip(skip).Take(take).Select(x => new ApiSale { Id = x.Id, BranchId = x.BranchId, SoldAtUtc = x.SoldAtUtc, Total = x.Total }).ToList());
    Task<IReadOnlyList<ApiCustomer>> IPublicApiRepository.GetCustomersAsync(DateTime? since, int skip, int take, CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiCustomer>>(Patients.Where(p => p.TenantId == Me.TenantId).Skip(skip).Take(take).Select(p => new ApiCustomer { Id = p.Id, FullName = p.FullName, Mobile = p.Mobile }).ToList());
    Task<IReadOnlyList<ApiOrder>> IPublicApiRepository.GetOrdersAsync(DateTime f, DateTime t, int skip, int take, CancellationToken ct) => Task.FromResult<IReadOnlyList<ApiOrder>>([]);

    // Imports
    Task<IReadOnlyList<ItemCodeRow>> IImportRepository.GetItemsByCodeAsync(IEnumerable<string> codes, CancellationToken ct) => Task.FromResult<IReadOnlyList<ItemCodeRow>>(Items.Where(i => i.TenantId == Me.TenantId && codes.Contains(i.Code, StringComparer.OrdinalIgnoreCase)).Select(i => new ItemCodeRow { Code = i.Code, ItemId = i.Id }).ToList());
    Task<IReadOnlyList<string>> IImportRepository.GetExistingBarcodesAsync(IEnumerable<string> codes, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(ItemBarcodes.Values.SelectMany(v => v).Where(codes.Contains).ToList());
    Task<int> IImportRepository.AddJobAsync(ImportKind kind, string file, int? b, bool dry, int total, int valid, int invalid, int imported, byte[]? errors, DateTime now, CancellationToken ct)
    { var id = ImportJobs.Count + 1; ImportJobs.Add((id, errors, valid, invalid, dry)); return Task.FromResult(id); }
    Task<IReadOnlyList<ImportJobRow>> IImportRepository.GetJobsAsync(int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<ImportJobRow>>(ImportJobs.Select(j => new ImportJobRow { Id = j.Id, ValidRows = j.Valid, InvalidRows = j.Invalid, DryRun = j.DryRun }).ToList());
    Task<(string FileName, byte[] Content)?> IImportRepository.GetErrorFileAsync(int id, CancellationToken ct) => Task.FromResult(ImportJobs.FirstOrDefault(j => j.Id == id).Errors is { } e ? ((string, byte[])?)($"import-{id}-errors.xlsx", e) : null);
    public Task<int> ReceiveOpeningStockAsync(int br, int item, string no, DateOnly exp, int qty, decimal cost, int job, CancellationToken ct) => ReceiveBatchAsync(br, item, no, exp, qty, cost, -job, ct);
}
