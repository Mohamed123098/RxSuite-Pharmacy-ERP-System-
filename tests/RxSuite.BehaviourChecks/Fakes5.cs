using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Customers;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Customers;
using RxSuite.Domain.Sales;

// In-memory stand-ins for the BRD 8.11 repositories and the message gateway.
partial class Db : ICustomerRepository, ILoyaltyRepository, ICreditRepository, IMessagingRepository, IMessageGateway
{
    public List<(int Patient, PatientConsent Consent)> ConsentLog = new();
    public LoyaltyProgram? Program; public List<(long Id, int Patient, LoyaltyEntry Entry, LoyaltyLot? Lot, DateTime At)> Points = new();
    public List<(int Patient, int? Branch, CreditEntry Entry, DateTime At)> Credit = new();
    public List<RefillReminder> Reminders = new(); public List<OutboundMessage> Messages = new(); public List<Campaign> Campaigns = new();
    public MessageOutcome MessageOutcome = MessageOutcome.NotConfigured; public List<string> SentBodies = new();

    public List<(MessageChannel Channel, string Template, string Body, IReadOnlyList<string> Values)> SentLog = new(); public bool WhatsAppDown;
    /// <summary>Pharmacies with no provider at all, and pharmacies with SMS only (no WhatsApp).</summary>
    public HashSet<int> NoProviderTenants = new(), SmsOnlyTenants = new();
    Task<MessageSendResult> IMessageGateway.SendAsync(OutboundMessage msg, CancellationToken ct)
    {
        if (NoProviderTenants.Contains(msg.TenantId) || (SmsOnlyTenants.Contains(msg.TenantId) && msg.Channel == MessageChannel.WhatsApp))
            return Task.FromResult(new MessageSendResult(MessageOutcome.NotConfigured));
        if (MessageOutcome == MessageOutcome.Sent && WhatsAppDown && msg.Channel == MessageChannel.WhatsApp)
            return Task.FromResult(new MessageSendResult(MessageOutcome.Failed, null, "131026 not a WhatsApp number"));
        if (MessageOutcome == MessageOutcome.Sent) { SentBodies.Add(msg.Body); SentLog.Add((msg.Channel, msg.Template, msg.Body, msg.TemplateParameters)); }
        return Task.FromResult(new MessageSendResult(MessageOutcome, "wamid-" + msg.Id));
    }
    Task<bool> IMessageGateway.IsConfiguredAsync(int tenantId, MessageChannel channel, CancellationToken ct) =>
        Task.FromResult(MessageOutcome != MessageOutcome.NotConfigured && !NoProviderTenants.Contains(tenantId)
                        && !(channel == MessageChannel.WhatsApp && SmsOnlyTenants.Contains(tenantId)));

    // customers
    Task<int?> ICustomerRepository.GetIdByMobileAsync(string m, CancellationToken ct) => Task.FromResult(Patients.FirstOrDefault(p => p.Mobile == m && p.TenantId == Me.TenantId)?.Id);
    Task ICustomerRepository.UpdateProfileAsync(Patient p, CancellationToken ct) => Task.CompletedTask;
    Task ICustomerRepository.AddConsentAsync(int id, PatientConsent c, CancellationToken ct) { ConsentLog.Add((id, c)); return Task.CompletedTask; }
    Task ICustomerRepository.SaveConditionsAsync(int id, IReadOnlyList<PatientCondition> c, CancellationToken ct) => Task.CompletedTask;
    Task ICustomerRepository.SetCreditLimitAsync(int id, decimal? l, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<CustomerSummaryDto>> ICustomerRepository.FindAsync(string t, CancellationToken ct) => Task.FromResult<IReadOnlyList<CustomerSummaryDto>>(Patients.Where(p => p.TenantId == Me.TenantId && !p.IsAnonymised && ((p.Mobile ?? "").Contains(t) || p.FullName.Contains(t))).Select(p => new CustomerSummaryDto { Id = p.Id, FullName = p.FullName, Mobile = p.Mobile }).ToList());
    Task<IReadOnlyList<PurchaseHistoryLine>> ICustomerRepository.GetPurchaseHistoryAsync(int id, DateOnly? f, DateOnly? t, CancellationToken ct) => Task.FromResult<IReadOnlyList<PurchaseHistoryLine>>(Sales.Where(s => s.PatientId == id).SelectMany(s => s.Lines.Select(l => new PurchaseHistoryLine { SaleId = s.Id, SoldAtUtc = s.SoldAtUtc, ItemId = l.ItemId, ItemName = l.ItemName, Quantity = l.Quantity, LineTotal = l.LineTotal })).ToList());
    Task<IReadOnlyList<PatientConsent>> ICustomerRepository.GetConsentHistoryAsync(int id, CancellationToken ct) => Task.FromResult<IReadOnlyList<PatientConsent>>(ConsentLog.Where(c => c.Patient == id).Select(c => c.Consent).Reverse().ToList());
    Task<bool> ICustomerRepository.HasOpenInsuranceClaimsAsync(int id, CancellationToken ct) => Task.FromResult(InsuranceSales.Any(s => Cards.First(c => c.Id == s.CardId).PatientId == id && ((s.Status == RxSuite.Domain.Insurance.InsuranceSaleStatus.Unclaimed && s.ClaimAmount > 0) || s.Status == RxSuite.Domain.Insurance.InsuranceSaleStatus.Claimed)));
    Task<IReadOnlyList<string>> ICustomerRepository.GetDocumentKeysAsync(int id, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(Cards.Where(c => c.PatientId == id && c.ImageKey != null).Select(c => c.ImageKey!).ToList());
    Task ICustomerRepository.AnonymiseAsync(Patient p, IReadOnlyList<PatientConsent> w, CancellationToken ct)
    {
        foreach (var c in w) ConsentLog.Add((p.Id, c));
        foreach (var lot in Points.Where(x => x.Patient == p.Id && x.Lot is { RemainingPoints: > 0 }).ToList()) lot.Lot!.GetType().GetProperty("RemainingPoints")!.SetValue(lot.Lot, 0);
        foreach (var r in Reminders.Where(r => r.PatientId == p.Id)) r.Cancel("Customer anonymised");
        foreach (var m in Messages.Where(m => m.PatientId == p.Id)) m.Cancel();
        return Task.CompletedTask;
    }

    // loyalty
    Task<LoyaltyProgram> ILoyaltyRepository.GetProgramAsync(CancellationToken ct) => Task.FromResult(Program ?? LoyaltyProgram.Disabled(Me.TenantId));
    Task ILoyaltyRepository.SaveProgramAsync(LoyaltyProgram p, CancellationToken ct) { Program = p; return Task.CompletedTask; }
    Task<LoyaltyAccount> ILoyaltyRepository.GetAccountAsync(int id, DateTime since, CancellationToken ct) =>
        Task.FromResult(LoyaltyAccount.Load(id, Points.Where(x => x.Patient == id && x.Entry.Type == LoyaltyEntryType.Earn && x.At >= since).Sum(x => x.Entry.Points),
            Points.Where(x => x.Patient == id && x.Lot is { RemainingPoints: > 0 }).Select(x => x.Lot!)));
    Task ILoyaltyRepository.SaveAccountAsync(LoyaltyAccount a, DateTime now, CancellationToken ct)
    { foreach (var e in a.NewEntries) { var id = Points.Count + 1; e.Lot?.MarkSaved(id); Points.Add((id, a.PatientId, e, e.Lot, now)); } return Task.CompletedTask; }
    Task<IReadOnlyList<LoyaltyEntryDto>> ILoyaltyRepository.GetEntriesAsync(int id, CancellationToken ct) => Task.FromResult<IReadOnlyList<LoyaltyEntryDto>>(Points.Where(x => x.Patient == id).Select(x => new LoyaltyEntryDto { Id = x.Id, Type = x.Entry.Type, Points = x.Entry.Points, SaleId = x.Entry.SaleId, RemainingPoints = x.Lot?.RemainingPoints }).Reverse().ToList());
    Task<(int Earned, int NotYetReversed)> ILoyaltyRepository.GetSalePointsAsync(long sale, CancellationToken ct)
    { var rows = Points.Where(x => x.Entry.SaleId == sale).ToList(); var earned = rows.Where(x => x.Entry.Type == LoyaltyEntryType.Earn).Sum(x => x.Entry.Points); return Task.FromResult((earned, earned + rows.Where(x => x.Entry.Type == LoyaltyEntryType.ReturnReversal).Sum(x => x.Entry.Points))); }
    Task<int> ILoyaltyRepository.ExpirePointsAsync(DateOnly today, DateTime now, CancellationToken ct) => Task.FromResult(0);
    public int PointsOf(int patient) => Points.Where(x => x.Patient == patient && x.Lot != null).Sum(x => x.Lot!.RemainingPoints);

    // credit
    Task<decimal> ICreditRepository.GetBalanceAsync(int id, CancellationToken ct) => Task.FromResult(Credit.Where(c => c.Patient == id).Sum(c => c.Entry.Amount));
    Task ICreditRepository.AddEntryAsync(int id, int? b, CreditEntry e, DateTime now, CancellationToken ct) { Credit.Add((id, b, e, now)); return Task.CompletedTask; }
    Task<(decimal Opening, IReadOnlyList<CreditStatementLine> Lines)> ICreditRepository.GetStatementAsync(int id, DateOnly f, DateOnly t, CancellationToken ct) =>
        Task.FromResult<(decimal, IReadOnlyList<CreditStatementLine>)>((0m, Credit.Where(c => c.Patient == id).Select((c, i) => new CreditStatementLine { Id = i + 1, Type = c.Entry.Type, Amount = c.Entry.Amount, SaleId = c.Entry.SaleId, Method = c.Entry.Method }).ToList()));
    Task<IReadOnlyList<CreditBalanceLine>> ICreditRepository.GetBalancesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CreditBalanceLine>>(Credit.GroupBy(c => c.Patient).Where(g => g.Sum(c => c.Entry.Amount) != 0).Select(g => new CreditBalanceLine { PatientId = g.Key, Balance = g.Sum(c => c.Entry.Amount) }).ToList());

    // reminders, messages, campaigns
    Task IMessagingRepository.AddRemindersAsync(IReadOnlyList<RefillReminder> r, CancellationToken ct) { foreach (var x in r) { x.AssignId(Reminders.Count + 1); Reminders.Add(x); } return Task.CompletedTask; }
    Task IMessagingRepository.UpdateRemindersAsync(IEnumerable<RefillReminder> r, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<RefillReminder>> IMessagingRepository.GetScheduledRemindersAsync(int p, IEnumerable<int> items, CancellationToken ct) => Task.FromResult<IReadOnlyList<RefillReminder>>(Reminders.Where(r => r.PatientId == p && items.Contains(r.ItemId) && r.Status == RefillReminderStatus.Scheduled).ToList());
    Task<IReadOnlyList<RefillReminderDto>> IMessagingRepository.GetRemindersAsync(DateOnly f, DateOnly t, RefillReminderStatus? s, CancellationToken ct) => Task.FromResult<IReadOnlyList<RefillReminderDto>>(Reminders.Where(r => r.DueOn >= f && r.DueOn <= t && (s == null || r.Status == s)).Select(r => new RefillReminderDto { Id = r.Id, PatientId = r.PatientId, DueOn = r.DueOn, Status = r.Status }).ToList());
    Task<IReadOnlyList<DueReminder>> IMessagingRepository.GetDueRemindersAsync(DateOnly today, int max, CancellationToken ct) => Task.FromResult<IReadOnlyList<DueReminder>>(Reminders.Where(r => r.IsDue(today)).Take(max).Select(r =>
        { var p = Patients.First(x => x.Id == r.PatientId); return new DueReminder(r, p.FullName, p.Mobile, p.HasConsent(ConsentType.RefillReminders), p.IsAnonymised, Items.First(i => i.Id == r.ItemId).NameEn); }).ToList());
    Task IMessagingRepository.AddMessagesAsync(IReadOnlyList<OutboundMessage> m, CancellationToken ct) { foreach (var x in m) { x.AssignId(Messages.Count + 1); Messages.Add(x); } return Task.CompletedTask; }
    Task<IReadOnlyList<OutboundMessage>> IMessagingRepository.GetQueuedMessagesAsync(int max, bool staffOnly, DateTime now, CancellationToken ct) => Task.FromResult<IReadOnlyList<OutboundMessage>>(Messages.Where(m => m.Status == MessageStatus.Queued
        && (!staffOnly || m.Purpose is MessagePurpose.Report or MessagePurpose.Alert) && (m.NextAttemptAtUtc is null || m.NextAttemptAtUtc <= now)).Take(max).ToList());
    Task<OutboundMessage?> IMessagingRepository.GetMessageByProviderIdAsync(string id, CancellationToken ct) => Task.FromResult(Messages.FirstOrDefault(m => m.ProviderMessageId == id));
    public int ProviderStatusSaves;
    Task IMessagingRepository.ApplyProviderStatusAsync(OutboundMessage m, CancellationToken ct) { ProviderStatusSaves++; return Task.CompletedTask; }
    Task IMessagingRepository.UpdateMessageAsync(OutboundMessage m, CancellationToken ct) => Task.CompletedTask;
    Task<int> IMessagingRepository.AddCampaignAsync(Campaign c, CancellationToken ct) { c.AssignId(Campaigns.Count + 1); Campaigns.Add(c); return Task.FromResult(c.Id); }
    Task<Campaign?> IMessagingRepository.GetCampaignAsync(int id, CancellationToken ct) => Task.FromResult(Campaigns.FirstOrDefault(c => c.Id == id && c.TenantId == Me.TenantId));
    Task IMessagingRepository.UpdateCampaignAsync(Campaign c, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<CampaignDto>> IMessagingRepository.GetCampaignsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CampaignDto>>(Campaigns.Select(c => new CampaignDto { Id = c.Id, Name = c.Name, Status = c.Status, RecipientCount = c.RecipientCount }).ToList());
    Task<IReadOnlyList<AudienceMember>> IMessagingRepository.GetAudienceAsync(SegmentCriteria k, DateTime now, CancellationToken ct) => Task.FromResult<IReadOnlyList<AudienceMember>>(Patients
        .Where(p => p.TenantId == Me.TenantId && !p.IsAnonymised)
        .Where(p => k.ConditionCode == null || p.Conditions.Any(c => c.ConditionCode == k.ConditionCode.Trim().ToUpperInvariant()))
        .Where(p => k.InactiveDays == null || (Sales.Any(s => s.PatientId == p.Id) && !Sales.Any(s => s.PatientId == p.Id && s.SoldAtUtc >= now.AddDays(-k.InactiveDays.Value))))
        .Select(p => new AudienceMember(p.Id, p.FullName, p.Mobile, p.HasConsent(ConsentType.Marketing))).ToList());
}
