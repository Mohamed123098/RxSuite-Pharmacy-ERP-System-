using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Customers;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Customers;
using RxSuite.Infrastructure.Persistence.Connection;

namespace RxSuite.Infrastructure.Persistence.Repositories;

// REPOSITORIES for BRD 8.11. Records that are positional in the domain (tiers, consents) are read into
// small row classes and converted here, so the domain keeps its constructors.

#region Customers (CRM-01, CRM-02, CRM-03, CRM-06, CRM-08)

internal sealed class CustomerRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), ICustomerRepository
{
    public async Task<int?> GetIdByMobileAsync(string mobile, CancellationToken ct) =>
        await QuerySingleOrDefaultAsync<int?>("dbo.usp_Customer_GetIdByMobile", Scoped(new { Mobile = mobile }), ct);

    public Task UpdateProfileAsync(Patient p, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Customer_UpdateProfile", Scoped(new
        {
            PatientId = p.Id, p.FullName, p.Mobile, Gender = (byte)p.Gender, p.BirthDate, p.NationalId, p.Address, p.Notes
        }), ct);

    public Task AddConsentAsync(int patientId, PatientConsent c, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_PatientConsent_Insert", Scoped(new
        {
            PatientId = patientId, Type = (byte)c.Type, c.Granted, Channel = (byte)c.Channel, c.RecordedAtUtc, c.RecordedBy
        }), ct);

    public Task SaveConditionsAsync(int patientId, IReadOnlyList<PatientCondition> conditions, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_PatientCondition_Save",
            Scoped(new { PatientId = patientId, ConditionsJson = Json(conditions.Select(c => new { c.ConditionCode, c.Note })) }), ct);

    public Task SetCreditLimitAsync(int patientId, decimal? limit, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Customer_SetCreditLimit", Scoped(new { PatientId = patientId, CreditLimit = limit }), ct);

    public Task<IReadOnlyList<CustomerSummaryDto>> FindAsync(string term, CancellationToken ct) =>
        QueryAsync<CustomerSummaryDto>("dbo.usp_Customer_Find", Scoped(new { Term = term }), ct);

    public Task<IReadOnlyList<PurchaseHistoryLine>> GetPurchaseHistoryAsync(int patientId, DateOnly? from, DateOnly? to, CancellationToken ct) =>
        QueryAsync<PurchaseHistoryLine>("dbo.usp_Customer_GetPurchaseHistory", Scoped(new { PatientId = patientId, From = from, To = to }), ct);

    public async Task<IReadOnlyList<PatientConsent>> GetConsentHistoryAsync(int patientId, CancellationToken ct) =>
        (await QueryAsync<ConsentRow>("dbo.usp_PatientConsent_GetHistory", Scoped(new { PatientId = patientId }), ct))
            .Select(r => r.ToConsent()).ToList();

    public Task<bool> HasOpenInsuranceClaimsAsync(int patientId, CancellationToken ct) =>
        ExecuteScalarAsync<bool>("dbo.usp_Customer_HasOpenInsuranceClaims", Scoped(new { PatientId = patientId }), ct);

    public Task<IReadOnlyList<string>> GetDocumentKeysAsync(int patientId, CancellationToken ct) =>
        QueryAsync<string>("dbo.usp_Customer_GetDocumentKeys", Scoped(new { PatientId = patientId }), ct);

    public Task AnonymiseAsync(Patient p, IReadOnlyList<PatientConsent> withdrawn, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Customer_Anonymise", Scoped(new
        {
            PatientId = p.Id, p.FullName, AnonymisedAtUtc = p.AnonymisedAtUtc,
            ConsentsJson = Json(withdrawn.Select(c => new { Type = (byte)c.Type, c.Granted, Channel = (byte)c.Channel, c.RecordedBy }))
        }), ct);
}

#endregion

#region Loyalty (CRM-04)

internal sealed class LoyaltyRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), ILoyaltyRepository
{
    /// <summary>Result sets: 1 the programme (absent until set up), 2 tiers, 3 excluded items.</summary>
    public Task<LoyaltyProgram> GetProgramAsync(CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_LoyaltyProgram_Get", Scoped(), async grid =>
        {
            var program = await grid.ReadSingleOrDefaultAsync<LoyaltyProgram>() ?? LoyaltyProgram.Disabled(CurrentTenantId);
            var tiers = await grid.ReadAsync<TierRow>();
            var excluded = await grid.ReadAsync<int>();
            program.Load(tiers.Select(t => new LoyaltyTier(t.Name, t.MinPointsPerYear, t.EarnMultiplier)), excluded);
            return program;
        }, ct);

    public Task SaveProgramAsync(LoyaltyProgram p, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_LoyaltyProgram_Save", Scoped(new
        {
            p.IsEnabled, p.PointsPerEgp, p.PrescriptionMultiplier, p.OverTheCounterMultiplier, p.ControlledMultiplier, p.PointValue,
            p.MinRedeemPoints, p.ExpiryMonths,
            TiersJson = Json(p.Tiers.Select(t => new { t.Name, t.MinPointsPerYear, t.EarnMultiplier })),
            ExcludedItemsJson = Json(p.ExcludedItemIds)
        }), ct);

    /// <summary>Result sets: 1 points earned since the date, 2 the open lots.</summary>
    public Task<LoyaltyAccount> GetAccountAsync(int patientId, DateTime yearAgoUtc, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_LoyaltyAccount_Get", Scoped(new { PatientId = patientId, YearAgoUtc = yearAgoUtc }), async grid =>
        {
            var earned = await grid.ReadSingleAsync<int>();
            var lots = await grid.ReadAsync<LoyaltyLot>();
            return LoyaltyAccount.Load(patientId, earned, lots);
        }, ct);

    /// <summary>New entries one by one (each new lot needs its Id), then what is left of the lots that were used.</summary>
    public async Task SaveAccountAsync(LoyaltyAccount account, DateTime nowUtc, CancellationToken ct)
    {
        foreach (var e in account.NewEntries)
        {
            var id = await ExecuteScalarAsync<long>("dbo.usp_LoyaltyEntry_Insert", Scoped(new
            {
                account.PatientId, Type = (byte)e.Type, e.Points, e.SaleId, e.SaleReturnId, e.ExpiresOn,
                RemainingPoints = e.Lot?.RemainingPoints, e.Note, CreatedAtUtc = nowUtc
            }), ct);
            e.Lot?.MarkSaved(id);
        }

        var used = account.Lots.Where(l => l.Changed && account.NewEntries.All(e => e.Lot != l)).ToList();
        if (used.Count > 0)
            await ExecuteAsync("dbo.usp_LoyaltyLots_Update", Scoped(new
            {
                account.PatientId, LotsJson = Json(used.Select(l => new { l.EntryId, l.RemainingPoints }))
            }), ct);
    }

    public Task<IReadOnlyList<LoyaltyEntryDto>> GetEntriesAsync(int patientId, CancellationToken ct) =>
        QueryAsync<LoyaltyEntryDto>("dbo.usp_LoyaltyEntry_GetByPatient", Scoped(new { PatientId = patientId }), ct);

    public async Task<(int Earned, int NotYetReversed)> GetSalePointsAsync(long saleId, CancellationToken ct)
    {
        var row = await QuerySingleOrDefaultAsync<SalePointsRow>("dbo.usp_LoyaltyEntry_GetSalePoints", Scoped(new { SaleId = saleId }), ct);
        return (row?.Earned ?? 0, row?.NotYetReversed ?? 0);
    }

    /// <summary>Every tenant: the nightly job runs without a user.</summary>
    public Task<int> ExpirePointsAsync(DateOnly today, DateTime nowUtc, CancellationToken ct) =>
        ExecuteScalarAsync<int>("dbo.usp_Loyalty_ExpirePoints", new { Today = today, NowUtc = nowUtc }, ct);

    private sealed class TierRow
    {
        public string Name { get; set; } = string.Empty;
        public int MinPointsPerYear { get; set; }
        public decimal EarnMultiplier { get; set; }
    }

    private sealed class SalePointsRow
    {
        public int Earned { get; set; }
        public int NotYetReversed { get; set; }
    }
}

#endregion

#region Credit accounts (CRM-06)

internal sealed class CreditRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), ICreditRepository
{
    public Task<decimal> GetBalanceAsync(int patientId, CancellationToken ct) =>
        ExecuteScalarAsync<decimal>("dbo.usp_CreditEntry_GetBalance", Scoped(new { PatientId = patientId }), ct);

    public Task AddEntryAsync(int patientId, int? branchId, CreditEntry e, DateTime nowUtc, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_CreditEntry_Insert", ScopedWithUser(new
        {
            PatientId = patientId, BranchId = branchId, Type = (byte)e.Type, e.Amount, e.SaleId, e.SaleReturnId,
            Method = (byte?)e.Method, e.Reference, e.Note, CreatedAtUtc = nowUtc
        }), ct);

    /// <summary>Result sets: 1 the balance before the period, 2 the lines of the period.</summary>
    public Task<(decimal Opening, IReadOnlyList<CreditStatementLine> Lines)> GetStatementAsync(int patientId, DateOnly from, DateOnly to,
        CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_CreditEntry_GetStatement", Scoped(new { PatientId = patientId, From = from, To = to }), async grid =>
        {
            var opening = await grid.ReadSingleAsync<decimal>();
            IReadOnlyList<CreditStatementLine> lines = (await grid.ReadAsync<CreditStatementLine>()).ToList();
            return (opening, lines);
        }, ct);

    public Task<IReadOnlyList<CreditBalanceLine>> GetBalancesAsync(CancellationToken ct) =>
        QueryAsync<CreditBalanceLine>("dbo.usp_CreditEntry_GetBalances", Scoped(), ct);
}

#endregion

#region Reminders, messages and campaigns (CRM-05, CRM-07)

internal sealed class MessagingRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IMessagingRepository
{
    #region Refill reminders

    public async Task AddRemindersAsync(IReadOnlyList<RefillReminder> reminders, CancellationToken ct)
    {
        foreach (var r in reminders)
            r.AssignId(await ExecuteScalarAsync<long>("dbo.usp_RefillReminder_Insert", Scoped(new
            {
                r.PatientId, r.ItemId, r.BranchId, r.SaleId, r.DispensedOn, r.DaysOfSupply, r.RunsOutOn, r.DueOn, Status = (byte)r.Status
            }), ct));
    }

    /// <summary>Takes the tenant from each reminder: the sending job has no user.</summary>
    public Task UpdateRemindersAsync(IEnumerable<RefillReminder> reminders, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_RefillReminder_UpdateMany", new
        {
            RemindersJson = Json(reminders.Select(r => new { r.Id, r.TenantId, Status = (byte)r.Status, r.MessageId, r.Note }))
        }, ct);

    public Task<IReadOnlyList<RefillReminder>> GetScheduledRemindersAsync(int patientId, IEnumerable<int> itemIds, CancellationToken ct) =>
        QueryAsync<RefillReminder>("dbo.usp_RefillReminder_GetScheduled",
            Scoped(new { PatientId = patientId, ItemIdsJson = Json(itemIds.Distinct()) }), ct);

    public Task<IReadOnlyList<RefillReminderDto>> GetRemindersAsync(DateOnly from, DateOnly to, RefillReminderStatus? status, CancellationToken ct) =>
        QueryAsync<RefillReminderDto>("dbo.usp_RefillReminder_GetList", Scoped(new { From = from, To = to, Status = (byte?)status }), ct);

    /// <summary>Every tenant. Result sets: 1 the reminders, 2 the customer details of each.</summary>
    public Task<IReadOnlyList<DueReminder>> GetDueRemindersAsync(DateOnly today, int max, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_RefillReminder_GetDue", new { Today = today, Max = max }, async grid =>
        {
            var reminders = (await grid.ReadAsync<RefillReminder>()).ToList();
            var details = (await grid.ReadAsync<DueRow>()).ToDictionary(d => d.ReminderId);
            var due = new List<DueReminder>();
            foreach (var r in reminders)
                if (details.TryGetValue(r.Id, out var d))
                    due.Add(new DueReminder(r, d.PatientName, d.Mobile, d.HasConsent, d.IsAnonymised, d.ItemName));
            return (IReadOnlyList<DueReminder>)due;
        }, ct);

    private sealed class DueRow
    {
        public long ReminderId { get; set; }
        public string PatientName { get; set; } = string.Empty;
        public string? Mobile { get; set; }
        public bool IsAnonymised { get; set; }
        public string ItemName { get; set; } = string.Empty;
        public bool HasConsent { get; set; }
    }

    #endregion

    #region Message queue

    /// <summary>
    /// One call for any number of messages; each message gets its Id back by its position. Messages
    /// queued together share one creation time.
    /// </summary>
    public async Task AddMessagesAsync(IReadOnlyList<OutboundMessage> messages, CancellationToken ct)
    {
        if (messages.Count == 0) return;
        var ids = await QueryAsync<NewMessageRow>("dbo.usp_OutboundMessage_InsertMany", new
        {
            messages[0].CreatedAtUtc,
            MessagesJson = Json(messages.Select((m, i) => new
            {
                Ordinal = i, m.TenantId, m.PatientId, Channel = (byte)m.Channel, m.Mobile, m.Body, Purpose = (byte)m.Purpose, m.ReferenceId,
                m.TemplateParametersJson
            }))
        }, ct);

        foreach (var row in ids) messages[row.Ordinal].AssignId(row.Id);
    }

    public Task<IReadOnlyList<OutboundMessage>> GetQueuedMessagesAsync(int max, bool staffOnly, DateTime nowUtc, CancellationToken ct) =>
        QueryAsync<OutboundMessage>("dbo.usp_OutboundMessage_GetQueued", new { Max = max, StaffOnly = staffOnly, NowUtc = nowUtc }, ct);

    public Task UpdateMessageAsync(OutboundMessage m, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_OutboundMessage_Update", new
        {
            m.TenantId, MessageId = m.Id, Status = (byte)m.Status, m.Attempts, m.LastError, m.ProviderMessageId, m.SentAtUtc, Channel = (byte)m.Channel,
            m.NextAttemptAtUtc
        }, ct);

    public async Task<OutboundMessage?> GetMessageByProviderIdAsync(string providerMessageId, CancellationToken ct) =>
        (await QueryAsync<OutboundMessage>("dbo.usp_OutboundMessage_GetByProviderId", new { ProviderMessageId = providerMessageId }, ct))
        .SingleOrDefault();

    public Task ApplyProviderStatusAsync(OutboundMessage m, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_OutboundMessage_ApplyProviderStatus", new
        {
            m.TenantId, MessageId = m.Id, Status = (byte)m.Status, Channel = (byte)m.Channel, m.Attempts, m.LastError, m.ProviderMessageId,
            m.SentAtUtc, m.DeliveredAtUtc, m.ReadAtUtc, m.NextAttemptAtUtc
        }, ct);

    private sealed class NewMessageRow
    {
        public int Ordinal { get; set; }
        public long Id { get; set; }
    }

    #endregion

    #region Campaigns

    public async Task<int> AddCampaignAsync(Campaign c, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_Campaign_Insert", Scoped(new
        {
            c.Name, Channel = (byte)c.Channel, c.Body, c.ConditionCode, c.InactiveDays, c.BranchId, c.TierName, Status = (byte)c.Status,
            c.CreatedBy, c.CreatedAtUtc
        }), ct);

        c.AssignId(id);
        return id;
    }

    public Task<Campaign?> GetCampaignAsync(int campaignId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<Campaign>("dbo.usp_Campaign_GetById", Scoped(new { CampaignId = campaignId }), ct);

    public Task UpdateCampaignAsync(Campaign c, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_Campaign_Update", Scoped(new
        {
            CampaignId = c.Id, Status = (byte)c.Status, c.MatchedCount, c.RecipientCount, c.SentAtUtc
        }), ct);

    public Task<IReadOnlyList<CampaignDto>> GetCampaignsAsync(CancellationToken ct) =>
        QueryAsync<CampaignDto>("dbo.usp_Campaign_GetList", Scoped(), ct);

    public async Task<IReadOnlyList<AudienceMember>> GetAudienceAsync(SegmentCriteria criteria, DateTime nowUtc, CancellationToken ct)
    {
        var rows = await QueryAsync<AudienceRow>("dbo.usp_Campaign_GetAudience", Scoped(new
        {
            ConditionCode = string.IsNullOrWhiteSpace(criteria.ConditionCode) ? null : criteria.ConditionCode.Trim().ToUpperInvariant(),
            criteria.InactiveDays, criteria.BranchId,
            TierName = string.IsNullOrWhiteSpace(criteria.TierName) ? null : criteria.TierName.Trim(), NowUtc = nowUtc
        }), ct);
        return rows.Select(a => new AudienceMember(a.PatientId, a.FullName, a.Mobile, a.HasMarketingConsent)).ToList();
    }

    private sealed class AudienceRow
    {
        public int PatientId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string? Mobile { get; set; }
        public bool HasMarketingConsent { get; set; }
    }

    #endregion
}

#endregion
