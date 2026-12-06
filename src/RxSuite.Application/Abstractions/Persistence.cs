using RxSuite.Application.Common;
using RxSuite.Application.Features.Forecasting;
using RxSuite.Application.Features.Integrations;
using RxSuite.Domain.Integrations;
using RxSuite.Application.Features.Reports;
using RxSuite.Domain.Forecasting;
using RxSuite.Domain.Reports;
using RxSuite.Application.Features.Catalog;
using RxSuite.Application.Features.Clinical;
using RxSuite.Application.Features.Controlled;
using RxSuite.Application.Features.Identity;
using RxSuite.Application.Features.Inventory;
using RxSuite.Application.Features.Platform;
using RxSuite.Application.Features.Purchasing;
using RxSuite.Application.Features.Tax;
using RxSuite.Application.Features.Transfers;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Controlled;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Inventory;
using RxSuite.Domain.Platform;
using RxSuite.Domain.Purchasing;
using RxSuite.Domain.Sales;
using RxSuite.Domain.Tax;
using RxSuite.Domain.Transfers;
using RxSuite.Domain.Insurance;
using RxSuite.Application.Features.Customers;
using RxSuite.Domain.Customers;
using RxSuite.Application.Features.Online;
using RxSuite.Domain.Online;
using RxSuite.Application.Features.Hospital;
using RxSuite.Domain.Hospital;

namespace RxSuite.Application.Abstractions;

// REPOSITORY PATTERN + DEPENDENCY INVERSION. The Application layer owns these interfaces; the
// Infrastructure layer implements them with Dapper and stored procedures.
// Write side: methods take and return domain entities. Read side (CQRS): methods return DTOs
// shaped for the screen, straight from a stored procedure.
// TENANT ISOLATION (NFR-05): unless a method takes a tenantId, the repository adds the tenant of
// the logged-in user to every call by itself, so a use case cannot forget it.

#region Unit of Work

/// <summary>UNIT OF WORK. Groups the repository calls of one command into one transaction.</summary>
public interface IUnitOfWork
{
    Task BeginAsync(CancellationToken cancellationToken);
    Task CommitAsync(CancellationToken cancellationToken);
    Task RollbackAsync(CancellationToken cancellationToken);
}

#endregion

#region Platform (plans, tenants, subscriptions, branches)

/// <summary>Platform-level data. Methods take the tenant explicitly: several run before anyone is logged in.</summary>
public interface IPlatformRepository
{
    Task<IReadOnlyList<Plan>> GetPlansAsync(CancellationToken ct);
    Task<int> AddTenantAsync(Tenant tenant, CancellationToken ct);
    Task<TenantStatus?> GetTenantStatusAsync(int tenantId, CancellationToken ct);
    Task SetTenantStatusAsync(int tenantId, TenantStatus status, CancellationToken ct);
    Task<int> AddSubscriptionAsync(Subscription subscription, CancellationToken ct);
    Task<Subscription?> GetSubscriptionAsync(int tenantId, CancellationToken ct);
    Task UpdateSubscriptionAsync(Subscription subscription, CancellationToken ct);
    Task AddSubscriptionPaymentAsync(int tenantId, decimal amount, string method, string gatewayReference, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionState>> GetSubscriptionStatesAsync(CancellationToken ct);
    Task<int> AddBranchAsync(Branch branch, CancellationToken ct);
    Task<IReadOnlyList<Branch>> GetBranchesAsync(int tenantId, CancellationToken ct);
}

#endregion

#region Identity (users, roles, audit)

public interface IUserRepository
{
    Task<int> AddAsync(User user, IEnumerable<int> branchIds, CancellationToken ct);
    /// <summary>Finds a user by mobile or e-mail across all tenants (used only by login).</summary>
    Task<User?> GetByLoginAsync(string login, CancellationToken ct);
    Task<bool> LoginExistsAsync(string mobile, string email, CancellationToken ct);
    Task<User?> GetByIdAsync(int userId, CancellationToken ct);
    Task SaveLoginStateAsync(User user, CancellationToken ct);
    Task DisableAsync(int userId, CancellationToken ct);
    Task<int> CountActiveAsync(CancellationToken ct);
    Task<IReadOnlyList<int>> GetBranchIdsAsync(int tenantId, int userId, CancellationToken ct);
    Task<Role?> GetRoleAsync(int roleId, CancellationToken ct);
    Task<Role?> GetRoleByCodeAsync(string code, CancellationToken ct);
    Task<IReadOnlyList<UserDto>> GetAllAsync(CancellationToken ct);
}

public interface IAuditRepository
{
    Task AddAsync(AuditEntry entry, CancellationToken ct);
    Task<PagedResult<AuditEntryDto>> GetPagedAsync(GetAuditLogQuery filter, CancellationToken ct);
}

#endregion

#region Catalog and inventory

public interface IItemRepository
{
    Task<int> AddAsync(Item item, IEnumerable<string> barcodes, CancellationToken ct);
    Task<bool> CodeExistsAsync(string code, CancellationToken ct);
    Task<Item?> GetByIdAsync(int itemId, CancellationToken ct);
    Task<IReadOnlyList<Item>> GetByIdsAsync(IEnumerable<int> itemIds, CancellationToken ct);
    Task UpdatePriceAsync(Item item, CancellationToken ct);
    Task<IReadOnlyList<ItemSearchResult>> SearchAsync(int branchId, string term, DateOnly today, CancellationToken ct);
}

public interface IStockRepository
{
    Task<IReadOnlyList<Batch>> GetBatchesAsync(int branchId, IEnumerable<int> itemIds, CancellationToken ct);
    Task<Batch?> GetBatchAsync(int batchId, CancellationToken ct);

    /// <summary>
    /// Applies signed movements to existing batches and writes the stock card.
    /// Returns false, changing nothing, when any batch would go below zero.
    /// </summary>
    Task<bool> ApplyMovementsAsync(int branchId, IEnumerable<StockMovement> movements, CancellationToken ct);

    /// <summary>Adds received stock to its batch (created when new) and returns the batch Id.</summary>
    Task<int> ReceiveBatchAsync(int branchId, int itemId, string batchNumber, DateOnly expiryDate, int quantity,
        decimal unitCost, int goodsReceiptId, CancellationToken ct);

    /// <summary>INT-10: opening stock from the import wizard, added to its batch like a receipt (movement type 11).</summary>
    Task<int> ReceiveOpeningStockAsync(int branchId, int itemId, string batchNumber, DateOnly expiryDate, int quantity, decimal unitCost, int importJobId,
        CancellationToken ct);

    /// <summary>BR-MBR-2: adds transferred stock to the same batch (number + expiry) at the destination; returns its Id.</summary>
    Task<int> ReceiveTransferBatchAsync(int branchId, int itemId, string batchNumber, DateOnly expiryDate, int quantity,
        decimal unitCost, int transferId, CancellationToken ct);

    Task<int> RecallBatchAsync(int itemId, string batchNumber, CancellationToken ct);
    /// <summary>INV-08: quarantines every expired batch of every tenant. Returns how many.</summary>
    Task<int> QuarantineExpiredAsync(DateOnly today, CancellationToken ct);
    Task<IReadOnlyList<StockCardLine>> GetStockCardAsync(int branchId, int itemId, CancellationToken ct);
    Task<IReadOnlyList<ExpiryAlert>> GetNearExpiryAsync(int branchId, DateOnly until, CancellationToken ct);
    Task<IReadOnlyList<LowStockAlert>> GetLowStockAsync(int branchId, DateOnly today, CancellationToken ct);
}

#endregion

#region Purchasing

public interface ISupplierRepository
{
    Task<int> AddAsync(Supplier supplier, CancellationToken ct);
    Task<Supplier?> GetByIdAsync(int supplierId, CancellationToken ct);
    Task<IReadOnlyList<SupplierDto>> GetAllAsync(CancellationToken ct);
    Task IncreaseBalanceAsync(int supplierId, decimal amount, CancellationToken ct);
}

public interface IPurchaseOrderRepository
{
    Task<int> AddAsync(PurchaseOrder order, CancellationToken ct);
    Task<PurchaseOrder?> GetByIdAsync(int orderId, CancellationToken ct);
    /// <summary>Saves the status, the approver and the received quantities.</summary>
    Task UpdateAsync(PurchaseOrder order, CancellationToken ct);
}

public interface IGoodsReceiptRepository
{
    Task<int> AddAsync(GoodsReceipt receipt, CancellationToken ct);
}

#endregion

#region Sales

public interface IShiftRepository
{
    Task<int> AddAsync(Shift shift, CancellationToken ct);
    Task<Shift?> GetOpenAsync(int branchId, int cashierId, CancellationToken ct);
    Task<Shift?> GetByIdAsync(int shiftId, CancellationToken ct);
    Task<ShiftCashTotals> GetCashTotalsAsync(int shiftId, CancellationToken ct);
    Task AddCashMovementAsync(int shiftId, CashMovementType type, decimal amount, string reason, CancellationToken ct);
    Task CloseAsync(Shift shift, CancellationToken ct);
}

public interface ISaleRepository
{
    Task<long?> GetIdByOfflineIdAsync(Guid offlineId, CancellationToken ct);
    Task<long> AddAsync(Sale sale, CancellationToken ct);
    Task<Sale?> GetByIdAsync(long saleId, CancellationToken ct);
    /// <summary>Saves the return and marks the returned quantities on the original receipt.</summary>
    Task<long> AddReturnAsync(SaleReturn saleReturn, CancellationToken ct);
}

#endregion

#region Tax (ETA)

public interface IEtaDocumentRepository
{
    Task<long> AddAsync(EtaDocument document, CancellationToken ct);
    Task<EtaDocument?> GetBySaleIdAsync(long saleId, CancellationToken ct);
    Task<EtaDocument?> GetByIdAsync(long documentId, CancellationToken ct);
    /// <summary>Saves the status fields. Uses the document's own tenant (called by the background job).</summary>
    Task UpdateAsync(EtaDocument document, CancellationToken ct);
    /// <summary>The oldest queued documents of all tenants (ACC-07).</summary>
    Task<IReadOnlyList<EtaDocument>> GetQueuedAsync(int max, CancellationToken ct);
    Task<PagedResult<EtaDocumentDto>> GetPagedAsync(EtaDocumentStatus? status, int pageNumber, int pageSize, CancellationToken ct);
}

#endregion

#region Drug database and clinical data (BRD 8.6)

/// <summary>
/// The central drug database (RX-01). It is shared by every tenant and updated centrally (RX-11),
/// so its procedures take no tenant; the tenant's items are matched to it through Item.DrugId.
/// </summary>
public interface IDrugRepository
{
    Task<DrugDto?> GetDrugAsync(int drugId, CancellationToken ct);
    Task<IReadOnlyList<DrugDto>> SearchDrugsAsync(string term, CancellationToken ct);

    /// <summary>The ingredients behind the tenant's items. Items not linked to a central drug are left out.</summary>
    Task<IReadOnlyList<ItemClinicalProfile>> GetClinicalProfilesAsync(IEnumerable<int> itemIds, CancellationToken ct);

    /// <summary>Every known interaction in which at least two of the given ingredients take part.</summary>
    Task<IReadOnlyList<DrugInteraction>> GetInteractionsAsync(IEnumerable<string> ingredientCodes, CancellationToken ct);
}

public interface IPatientRepository
{
    Task<int> AddAsync(Patient patient, CancellationToken ct);
    Task<Patient?> GetByIdAsync(int patientId, CancellationToken ct);
    Task<bool> NationalIdExistsAsync(string nationalId, CancellationToken ct);
    Task AddAllergyAsync(int patientId, PatientAllergy allergy, CancellationToken ct);
    Task<IReadOnlyList<PatientSummaryDto>> SearchAsync(string term, CancellationToken ct);

    /// <summary>RX-02: items dispensed to the patient since the date, in any branch, except from one prescription.</summary>
    Task<IReadOnlyList<int>> GetCurrentMedicationItemIdsAsync(int patientId, DateTime sinceUtc, int? exceptPrescriptionId,
        CancellationToken ct);

    /// <summary>RX-08: everything dispensed to the patient, newest first, across all branches of the tenant.</summary>
    Task<IReadOnlyList<MedicationHistoryLine>> GetMedicationHistoryAsync(int patientId, CancellationToken ct);
}

public interface IPrescriberRepository
{
    Task<int> AddAsync(Prescriber prescriber, CancellationToken ct);
    Task<Prescriber?> GetByIdAsync(int prescriberId, CancellationToken ct);
    Task<IReadOnlyList<PrescriberDto>> SearchAsync(string term, CancellationToken ct);
}

public interface IPrescriptionRepository
{
    Task<int> AddAsync(Prescription prescription, CancellationToken ct);
    Task<Prescription?> GetByIdAsync(int prescriptionId, CancellationToken ct);

    /// <summary>Saves the status and the dispensed quantity of every line.</summary>
    Task UpdateAsync(Prescription prescription, CancellationToken ct);
    Task<int> AddImageAsync(int prescriptionId, string storageKey, string contentType, int sizeBytes, int uploadedBy,
        DateTime uploadedAtUtc, CancellationToken ct);
    Task<StoredPrescriptionImage?> GetImageAsync(int prescriptionId, int imageId, CancellationToken ct);

    /// <summary>Prescriptions with something left to dispense ("refills due" screen), optionally for one patient.</summary>
    Task<IReadOnlyList<OpenPrescriptionDto>> GetOpenAsync(int? patientId, CancellationToken ct);
}

public interface IDispenseRepository
{
    Task<long> AddAsync(Dispense dispense, CancellationToken ct);

    /// <summary>RX-07: what the labels of a sale's dispensed medicines need.</summary>
    Task<IReadOnlyList<DispenseLabelRow>> GetLabelRowsAsync(long saleId, CancellationToken ct);
}

#endregion

#region Controlled drugs register (BRD 8.7)

public interface IControlledRegisterRepository
{
    /// <summary>
    /// Appends entries. The procedure works out each running balance under a lock; it returns
    /// false, writing nothing, when a balance would go below zero.
    /// </summary>
    Task<bool> AddEntriesAsync(IReadOnlyList<ControlledRegisterEntry> entries, CancellationToken ct);
    Task<ControlledRegisterEntry?> GetEntryAsync(long entryId, CancellationToken ct);
    Task<int> GetBalanceAsync(int branchId, int itemId, CancellationToken ct);

    /// <summary>Physical stock of the item in the branch, every batch status included.</summary>
    Task<int> GetStockQuantityAsync(int branchId, int itemId, CancellationToken ct);

    /// <summary>CTL-08: smallest units of the item dispensed to the patient since the date, net of corrections.</summary>
    Task<int> GetDispensedToPatientAsync(int patientId, int itemId, DateTime sinceUtc, CancellationToken ct);

    /// <summary>The register of one item between two Cairo dates, oldest first (CTL-04, CTL-07).</summary>
    Task<IReadOnlyList<RegisterLineDto>> GetEntriesAsync(int branchId, int itemId, DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>CTL-07: opening, in, out and closing per item for one month.</summary>
    Task<IReadOnlyList<RegisterMonthLineDto>> GetMonthlySummaryAsync(int branchId, int year, int month, CancellationToken ct);
    Task<int> AddBalanceCheckAsync(ControlledBalanceCheck check, CancellationToken ct);

    /// <summary>US-CTL-3: register balance, stock and last check of every controlled item in the branch.</summary>
    Task<IReadOnlyList<ControlledItemStatusDto>> GetStatusAsync(int branchId, CancellationToken ct);
}

#endregion

#region Multi-branch (BRD 8.8)

public interface ITransferRepository
{
    Task<int> AddAsync(Transfer transfer, CancellationToken ct);
    Task<Transfer?> GetByIdAsync(int transferId, CancellationToken ct);

    /// <summary>Saves the status, who did what and when, and the shipped batches with what was received.</summary>
    Task UpdateAsync(Transfer transfer, CancellationToken ct);
    Task<IReadOnlyList<TransferSummaryDto>> GetListAsync(int? branchId, TransferStatus? status, CancellationToken ct);
}

/// <summary>MBR-02: the per-branch price, min/max and visibility of items.</summary>
public interface IBranchItemSettingRepository
{
    /// <summary>Creates or replaces the setting of one item in one branch.</summary>
    Task SaveAsync(BranchItemSetting setting, CancellationToken ct);
    Task<IReadOnlyList<BranchItemSetting>> GetAsync(int branchId, IEnumerable<int> itemIds, CancellationToken ct);
}

/// <summary>Cross-branch read models for HQ (MBR-05, MBR-06, MBR-08).</summary>
public interface IBranchReportRepository
{
    /// <summary>Every batch of the matching items in every branch, plus what is in transit.</summary>
    Task<(IReadOnlyList<StockMatrixRow> Batches, IReadOnlyList<InTransitRow> InTransit)> GetStockMatrixAsync(string term,
        CancellationToken ct);

    Task<IReadOnlyList<RebalancingSuggestionDto>> GetRebalancingSuggestionsAsync(DateOnly today, DateOnly nearExpiryUntil,
        int salesWindowDays, CancellationToken ct);

    Task<IReadOnlyList<BranchPerformanceDto>> GetBranchPerformanceAsync(DateOnly from, DateOnly to, CancellationToken ct);
}

#endregion

#region Insurance (BRD 8.10)

/// <summary>Insurers, plans, cards and pre-approvals (INS-01 to INS-04).</summary>
public interface IInsuranceRepository
{
    Task<int> AddInsurerAsync(Insurer insurer, CancellationToken ct);
    Task<Insurer?> GetInsurerAsync(int insurerId, CancellationToken ct);
    Task<IReadOnlyList<InsurerDto>> GetInsurersAsync(CancellationToken ct);

    /// <summary>Saves the plan with its formulary and contract prices.</summary>
    Task<int> AddPlanAsync(InsurancePlan plan, CancellationToken ct);
    Task<InsurancePlan?> GetPlanAsync(int planId, CancellationToken ct);

    Task<int> AddCardAsync(InsuranceCard card, CancellationToken ct);
    Task<InsuranceCard?> GetCardAsync(int cardId, CancellationToken ct);
    Task SetCardImageAsync(int cardId, string imageKey, CancellationToken ct);
    Task<IReadOnlyList<InsuranceCardDto>> GetCardsByPatientAsync(int patientId, CancellationToken ct);

    Task<int> AddPreApprovalAsync(PreApproval approval, CancellationToken ct);
    Task<PreApproval?> GetPreApprovalAsync(int preApprovalId, CancellationToken ct);

    /// <summary>Saves the decision, the granted quantities, the document and the sale that used it.</summary>
    Task UpdatePreApprovalAsync(PreApproval approval, CancellationToken ct);
    Task<IReadOnlyList<PreApprovalSummaryDto>> GetPreApprovalsAsync(PreApprovalStatus? status, CancellationToken ct);

    /// <summary>What the insurer has taken on for this card since a date, rejections excluded (annual limit).</summary>
    Task<decimal> GetInsurerShareSinceAsync(int cardId, DateTime sinceUtc, CancellationToken ct);
}

/// <summary>Insured sales, claim batches and insurer payments (INS-05, INS-07, INS-08, INS-09).</summary>
public interface IClaimRepository
{
    Task<long> AddInsuranceSaleAsync(InsuranceSale sale, CancellationToken ct);
    Task<InsuranceSale?> GetBySaleIdAsync(long saleId, CancellationToken ct);
    Task<IReadOnlyList<InsuranceSale>> GetBySaleIdsAsync(IEnumerable<long> saleIds, CancellationToken ct);

    /// <summary>Saves status, paid and rejected amounts, reason, batch and resubmission count.</summary>
    Task UpdateInsuranceSalesAsync(IEnumerable<InsuranceSale> sales, CancellationToken ct);

    /// <summary>
    /// Unclaimed insured sales of an insurer sold in a Cairo calendar month, or earlier (resubmissions),
    /// and the Ids of those whose prescription has an image (BR-INS-3).
    /// </summary>
    Task<(IReadOnlyList<InsuranceSale> Sales, IReadOnlySet<long> WithPrescriptionImage)> GetClaimCandidatesAsync(int insurerId,
        int year, int month, CancellationToken ct);

    Task<int> AddBatchAsync(ClaimBatch batch, CancellationToken ct);
    Task<ClaimBatch?> GetBatchAsync(int batchId, CancellationToken ct);
    Task UpdateBatchAsync(ClaimBatch batch, CancellationToken ct);
    Task<IReadOnlyList<InsuranceSale>> GetBatchSalesAsync(int batchId, CancellationToken ct);
    Task<long> AddPaymentAsync(int batchId, decimal amount, string reference, DateOnly receivedOn, int recordedBy,
        DateTime recordedAtUtc, CancellationToken ct);

    /// <summary>INS-07: one row per claimed line, with patient, member, prescription and approval details.</summary>
    Task<IReadOnlyList<ClaimFileRow>> GetClaimFileRowsAsync(int batchId, CancellationToken ct);

    /// <summary>INS-09: claimed, paid, rejected and outstanding per insurer and status between two Cairo dates.</summary>
    Task<IReadOnlyList<ClaimStatusLine>> GetClaimsReportAsync(DateOnly from, DateOnly to, CancellationToken ct);
    Task<IReadOnlyList<RejectionReasonLine>> GetRejectionReasonsAsync(DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>INS-09: outstanding claimed amounts per insurer by age since submission.</summary>
    Task<IReadOnlyList<AgeingLine>> GetAgeingAsync(DateOnly today, CancellationToken ct);
}

#endregion

#region Customers and loyalty (BRD 8.11)

/// <summary>The customer side of a patient record (CRM-01/02/03/06/08). The record itself is loaded by IPatientRepository.</summary>
public interface ICustomerRepository
{
    /// <summary>The customer who already has this mobile, if any (mobiles are unique, CRM-01).</summary>
    Task<int?> GetIdByMobileAsync(string mobile, CancellationToken ct);
    Task UpdateProfileAsync(Patient patient, CancellationToken ct);
    Task AddConsentAsync(int patientId, PatientConsent consent, CancellationToken ct);
    Task SaveConditionsAsync(int patientId, IReadOnlyList<PatientCondition> conditions, CancellationToken ct);
    Task SetCreditLimitAsync(int patientId, decimal? limit, CancellationToken ct);

    /// <summary>US-CRM-1: by mobile (any part), name or national ID; anonymised customers are not listed.</summary>
    Task<IReadOnlyList<CustomerSummaryDto>> FindAsync(string term, CancellationToken ct);
    Task<IReadOnlyList<PurchaseHistoryLine>> GetPurchaseHistoryAsync(int patientId, DateOnly? from, DateOnly? to, CancellationToken ct);
    Task<IReadOnlyList<PatientConsent>> GetConsentHistoryAsync(int patientId, CancellationToken ct);

    /// <summary>CRM-08: insured sales of the customer still unclaimed or waiting for the insurer.</summary>
    Task<bool> HasOpenInsuranceClaimsAsync(int patientId, CancellationToken ct);

    /// <summary>CRM-08: keys of the customer's stored documents (insurance card images) that anonymisation deletes.</summary>
    Task<IReadOnlyList<string>> GetDocumentKeysAsync(int patientId, CancellationToken ct);

    /// <summary>BR-CRM-3: removes personal fields and health data everywhere; sales, prescriptions and the register stay.</summary>
    Task AnonymiseAsync(Patient patient, IReadOnlyList<PatientConsent> withdrawn, CancellationToken ct);
}

public interface ILoyaltyRepository
{
    /// <summary>The tenant's programme, or a disabled one when the owner has not set it up.</summary>
    Task<LoyaltyProgram> GetProgramAsync(CancellationToken ct);
    Task SaveProgramAsync(LoyaltyProgram program, CancellationToken ct);

    /// <summary>The open lots and the points earned since the date (for the tier).</summary>
    Task<LoyaltyAccount> GetAccountAsync(int patientId, DateTime yearAgoUtc, CancellationToken ct);

    /// <summary>Inserts the new entries and saves the lots they changed.</summary>
    Task SaveAccountAsync(LoyaltyAccount account, DateTime nowUtc, CancellationToken ct);
    Task<IReadOnlyList<LoyaltyEntryDto>> GetEntriesAsync(int patientId, CancellationToken ct);

    /// <summary>The points a sale earned, and how many of them returns have not taken back yet.</summary>
    Task<(int Earned, int NotYetReversed)> GetSalePointsAsync(long saleId, CancellationToken ct);

    /// <summary>Nightly, every tenant: points past their expiry date are written off. Returns the points expired.</summary>
    Task<int> ExpirePointsAsync(DateOnly today, DateTime nowUtc, CancellationToken ct);
}

public interface ICreditRepository
{
    Task<decimal> GetBalanceAsync(int patientId, CancellationToken ct);
    Task AddEntryAsync(int patientId, int? branchId, CreditEntry entry, DateTime nowUtc, CancellationToken ct);

    /// <summary>The balance before the start date and the lines of the period (Cairo dates), oldest first.</summary>
    Task<(decimal Opening, IReadOnlyList<CreditStatementLine> Lines)> GetStatementAsync(int patientId, DateOnly from, DateOnly to,
        CancellationToken ct);
    Task<IReadOnlyList<CreditBalanceLine>> GetBalancesAsync(CancellationToken ct);
}

public interface IMessagingRepository
{
    Task AddRemindersAsync(IReadOnlyList<RefillReminder> reminders, CancellationToken ct);
    Task UpdateRemindersAsync(IEnumerable<RefillReminder> reminders, CancellationToken ct);

    /// <summary>Scheduled reminders of the customer for these items (a refill replaces them).</summary>
    Task<IReadOnlyList<RefillReminder>> GetScheduledRemindersAsync(int patientId, IEnumerable<int> itemIds, CancellationToken ct);
    Task<IReadOnlyList<RefillReminderDto>> GetRemindersAsync(DateOnly from, DateOnly to, RefillReminderStatus? status, CancellationToken ct);

    /// <summary>The job, every tenant: scheduled reminders due by today.</summary>
    Task<IReadOnlyList<DueReminder>> GetDueRemindersAsync(DateOnly today, int max, CancellationToken ct);

    /// <summary>Queues the messages and gives each its Id.</summary>
    Task AddMessagesAsync(IReadOnlyList<OutboundMessage> messages, CancellationToken ct);

    /// <summary>The job, every tenant: the oldest queued messages.</summary>
    /// <param name="staffOnly">Only messages to staff, reports and alerts (outside the hours customers may be messaged).</param>
    /// <param name="nowUtc">Messages waiting for a later time are left out.</param>
    Task<IReadOnlyList<OutboundMessage>> GetQueuedMessagesAsync(int max, bool staffOnly, DateTime nowUtc, CancellationToken ct);
    Task UpdateMessageAsync(OutboundMessage message, CancellationToken ct);

    /// <summary>Every tenant: the message a provider's status callback names by its own id (BR-INT-1).</summary>
    Task<OutboundMessage?> GetMessageByProviderIdAsync(string providerMessageId, CancellationToken ct);

    /// <summary>Saves a provider's later report (delivered, read, or failed and queued again as SMS).</summary>
    Task ApplyProviderStatusAsync(OutboundMessage message, CancellationToken ct);

    Task<int> AddCampaignAsync(Campaign campaign, CancellationToken ct);
    Task<Campaign?> GetCampaignAsync(int campaignId, CancellationToken ct);
    Task UpdateCampaignAsync(Campaign campaign, CancellationToken ct);
    Task<IReadOnlyList<CampaignDto>> GetCampaignsAsync(CancellationToken ct);

    /// <summary>CRM-07: the customers a segment matches (never anonymised ones), with their marketing consent.</summary>
    Task<IReadOnlyList<AudienceMember>> GetAudienceAsync(SegmentCriteria criteria, DateTime nowUtc, CancellationToken ct);
}

#endregion

#region Online orders (BRD 8.12)

public interface IDeliveryZoneRepository
{
    Task<int> AddAsync(DeliveryZone zone, CancellationToken ct);
    Task<DeliveryZone?> GetByIdAsync(int zoneId, CancellationToken ct);
    Task UpdateAsync(DeliveryZone zone, CancellationToken ct);
    Task<IReadOnlyList<DeliveryZone>> GetAllAsync(int? branchId, CancellationToken ct);
}

public interface IOnlineOrderRepository
{
    #region With a logged-in user (staff and drivers)

    Task<OnlineOrder?> GetByIdAsync(long orderId, CancellationToken ct);

    /// <summary>ONL-04: the branch's orders (or every branch the user may see), open ones first.</summary>
    Task<IReadOnlyList<OrderInboxRow>> GetInboxAsync(int? branchId, OrderStatus? status, bool unassignedToo, CancellationToken ct);
    Task<IReadOnlyList<DriverOrderRow>> GetDriverOrdersAsync(int driverId, CancellationToken ct);

    /// <summary>ONL-08: the orders a driver delivered during one run (shift).</summary>
    Task<IReadOnlyList<DeliveredOrderRow>> GetRunDeliveriesAsync(int shiftId, CancellationToken ct);
    Task<int> CountOutWithDriverAsync(int driverId, CancellationToken ct);

    #endregion

    #region Without a logged-in user: the tenant comes from the request or the order

    Task<long> AddAsync(OnlineOrder order, CancellationToken ct);

    /// <summary>Saves the header, lines, images and reservations, and appends the new history entries.</summary>
    Task UpdateAsync(OnlineOrder order, int historyCountWhenLoaded, CancellationToken ct);
    Task<OnlineOrder?> GetForTenantAsync(int tenantId, long orderId, CancellationToken ct);
    Task<OnlineOrder?> GetByTrackingTokenAsync(string token, CancellationToken ct);

    /// <summary>ONL-03: the customer's order still being priced on WhatsApp, if any.</summary>
    Task<OnlineOrder?> GetOpenWhatsAppOrderAsync(int tenantId, int patientId, CancellationToken ct);

    /// <summary>The customer with this mobile, created (name only) when the number is new.</summary>
    Task<int> GetOrCreateCustomerAsync(int tenantId, string mobile, string? name, CancellationToken ct);
    Task<CustomerContact?> GetCustomerContactAsync(int tenantId, int patientId, CancellationToken ct);
    Task<int> AddCustomerAddressAsync(int tenantId, int patientId, string area, string address, CancellationToken ct);

    /// <summary>ONL-01 / ONL-11: active, over-the-counter items only, with the branch's price and whether it has stock.</summary>
    Task<IReadOnlyList<CatalogueItem>> GetCatalogueAsync(int tenantId, string? term, int? branchId, CancellationToken ct);
    Task<IReadOnlyList<DeliveryZone>> GetActiveZonesAsync(int tenantId, CancellationToken ct);
    Task<IReadOnlyList<RxSuite.Domain.Catalog.Item>> GetItemsAsync(int tenantId, IEnumerable<int> itemIds, CancellationToken ct);
    Task<IReadOnlyList<RxSuite.Domain.Catalog.BranchItemSetting>> GetBranchSettingsAsync(int tenantId, int branchId, IEnumerable<int> itemIds,
        CancellationToken ct);
    Task<IReadOnlyList<RxSuite.Domain.Inventory.Batch>> GetBatchesAsync(int tenantId, int branchId, IEnumerable<int> itemIds, CancellationToken ct);

    /// <summary>BR-ONL-3: reserves or releases stock (signed movements). False, changing nothing, when a batch would go below zero.</summary>
    Task<bool> ApplyStockMovementsAsync(int tenantId, int userId, int branchId, IEnumerable<RxSuite.Domain.Inventory.StockMovement> movements,
        CancellationToken ct);

    #endregion
}

#endregion

#region Hospital inpatient pharmacy (BRD 8.13)

public interface IHospitalRepository
{
    #region Wards and admissions (HSP-01)

    Task<int> AddWardAsync(Ward ward, CancellationToken ct);
    Task<Ward?> GetWardAsync(int wardId, CancellationToken ct);

    /// <summary>Saves the ward's new beds (those without an Id) and gives them their Ids.</summary>
    Task AddBedsAsync(Ward ward, IReadOnlyList<Bed> beds, CancellationToken ct);
    Task<IReadOnlyList<Ward>> GetWardsAsync(int branchId, CancellationToken ct);

    /// <summary>HSP-01 ward/bed board: every bed of the ward and who is in it.</summary>
    Task<IReadOnlyList<BedBoardRow>> GetWardBoardAsync(int wardId, CancellationToken ct);

    Task<int> AddAdmissionAsync(Admission admission, CancellationToken ct);
    Task<Admission?> GetAdmissionAsync(int admissionId, CancellationToken ct);
    Task UpdateAdmissionAsync(Admission admission, CancellationToken ct);
    Task<int?> GetAdmissionIdByExternalIdAsync(int branchId, string externalId, CancellationToken ct);

    /// <summary>The patient's current stay in any hospital of the tenant, if any.</summary>
    Task<int?> GetOpenAdmissionIdAsync(int patientId, CancellationToken ct);
    Task<bool> IsBedTakenAsync(int bedId, int? exceptAdmissionId, CancellationToken ct);

    #endregion

    #region Orders (HSP-02, HSP-03)

    Task<int> AddOrderAsync(MedicationOrder order, CancellationToken ct);
    Task<MedicationOrder?> GetOrderAsync(int orderId, CancellationToken ct);
    Task UpdateOrderAsync(MedicationOrder order, CancellationToken ct);
    Task<IReadOnlyList<MedicationOrder>> GetOrdersAsync(int admissionId, CancellationToken ct);

    /// <summary>Orders waiting for a pharmacist in a hospital branch, oldest first.</summary>
    Task<IReadOnlyList<MedicationOrder>> GetPendingOrdersAsync(int branchId, CancellationToken ct);

    /// <summary>Verified scheduled orders of the patients now in the ward.</summary>
    Task<IReadOnlyList<MedicationOrder>> GetWardOrdersAsync(int wardId, CancellationToken ct);

    #endregion

    #region Doses (HSP-04, HSP-06, HSP-07)

    Task AddDosesAsync(IReadOnlyList<Dose> doses, CancellationToken ct);
    Task<IReadOnlyList<Dose>> GetDosesAsync(IEnumerable<long> doseIds, CancellationToken ct);
    Task UpdateDosesAsync(IEnumerable<Dose> doses, CancellationToken ct);
    Task<int> CountDosesAsync(int orderId, CancellationToken ct);

    /// <summary>Dose times already issued for these orders in the window (so a cart is never prepared twice).</summary>
    Task<IReadOnlyList<(int OrderId, DateTime ScheduledAtUtc)>> GetIssuedTimesAsync(IEnumerable<int> orderIds, DateTime fromUtc, DateTime toUtc,
        CancellationToken ct);

    /// <summary>HSP-06: the ward's doses scheduled in the window, with patient and bed.</summary>
    Task<IReadOnlyList<MarRow>> GetMarAsync(int wardId, DateTime fromUtc, DateTime toUtc, CancellationToken ct);

    /// <summary>HSP-08 / BR-HSP-2: per item, doses issued and returned, and the amount charged.</summary>
    Task<IReadOnlyList<BillLine>> GetBillAsync(int admissionId, CancellationToken ct);

    #endregion
}

#endregion

#region Reports (BRD 8.14)

/// <summary>
/// REPOSITORY for the dashboard, the report library and the scheduled summary (14_Reports.sql).
/// Every figure is limited to the branch ids passed in (BR-REP-1).
/// </summary>
public interface IReportRepository
{
    /// <summary>Runs a library procedure (named only by <see cref="ReportCatalogue"/>); each row maps column name to value.</summary>
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> RunAsync(string procedure, ReportArguments arguments, CancellationToken ct);

    Task<DashboardData> GetDashboardAsync(IReadOnlyList<int> branchIds, DashboardWindow window, CancellationToken ct);

    /// <summary>For a scheduled run, with no user: the tenant is explicit; no branch ids = every branch.</summary>
    Task<SummaryData> GetSummaryAsync(int tenantId, IReadOnlyList<int>? branchIds, ReportPeriod period, DateOnly today, DateOnly nearExpiryUntil,
        CancellationToken ct);
}

/// <summary>REPOSITORY for report schedules (REP-08).</summary>
public interface IReportScheduleRepository
{
    Task<int> AddAsync(ReportSchedule schedule, CancellationToken ct);
    Task<ReportSchedule?> GetAsync(int scheduleId, CancellationToken ct);
    Task<IReadOnlyList<ReportSchedule>> GetAllAsync(CancellationToken ct);

    /// <summary>Every tenant's active schedules due by now (background job, no user).</summary>
    Task<IReadOnlyList<ReportSchedule>> GetDueAsync(DateTime nowUtc, int max, CancellationToken ct);

    /// <summary>Saves the state; the tenant is the schedule's own (it runs with or without a user).</summary>
    Task UpdateAsync(ReportSchedule schedule, CancellationToken ct);
}

/// <summary>PORT. Writes a report as a spreadsheet or a CSV file (REP-07).</summary>
public interface IReportFileWriter
{
    ExportedFile Write(ReportTable table, ReportFormat format, bool arabic);
}

#endregion

#region Demand forecasting (BRD 8.15)

/// <summary>
/// REPOSITORY for forecasts and reorder suggestions (15_Forecasting.sql). A run happens at night with no
/// user, so the methods it uses take the tenant explicitly; the screens use the current user's tenant.
/// </summary>
public interface IForecastRepository
{
    #region A run (explicit tenant)

    Task<IReadOnlyList<WeeklySales>> GetWeeklySalesAsync(int tenantId, int branchId, DateOnly fromWeek, DateOnly toWeekExclusive, int? itemId,
        CancellationToken ct);
    Task<IReadOnlyList<ForecastItemContext>> GetItemContextAsync(int tenantId, int branchId, DateOnly today, CancellationToken ct);
    Task<IReadOnlyList<SuggestionDecisionRow>> GetDecisionsAsync(int tenantId, int branchId, DateTime sinceUtc, CancellationToken ct);

    /// <summary>Replaces the branch's forecasts and analysis, expires undecided suggestions and adds the new ones; returns the run id.</summary>
    Task<int> SaveRunAsync(ForecastRun run, IReadOnlyList<ItemForecast> forecasts, IReadOnlyList<ItemStats> stats,
        IReadOnlyList<ReorderSuggestion> suggestions, CancellationToken ct);

    /// <summary>Every tenant's dispensing branches with no run since the given time (the nightly job).</summary>
    Task<IReadOnlyList<(int TenantId, int BranchId)>> GetBranchesDueAsync(DateTime noRunSinceUtc, int max, CancellationToken ct);

    #endregion

    #region Screens (current tenant)

    Task<ForecastRunRow?> GetLastRunAsync(int branchId, CancellationToken ct);
    Task<IReadOnlyList<ForecastWeekRow>> GetForecastAsync(int branchId, int itemId, CancellationToken ct);
    Task<IReadOnlyList<ItemStats>> GetStatsAsync(int branchId, int? itemId, CancellationToken ct);
    Task<IReadOnlyList<ReorderSuggestion>> GetSuggestionsAsync(int branchId, bool openOnly, CancellationToken ct);
    Task<IReadOnlyList<ReorderSuggestion>> GetSuggestionsByIdsAsync(IEnumerable<int> ids, CancellationToken ct);
    Task UpdateSuggestionsAsync(IEnumerable<ReorderSuggestion> suggestions, CancellationToken ct);

    /// <summary>AI-03: a supplier's lead time and minimum order for an item, and whether it is the preferred source.</summary>
    Task SetSupplierTermsAsync(int supplierId, int itemId, int leadTimeDays, int minOrderBoxes, bool isPreferred, CancellationToken ct);

    #endregion
}

#endregion

#region Notifications and integrations (BRD 8.16)

/// <summary>REPOSITORY for the notification centre (16_Integrations.sql). Alerts are raised with or without a user, so the tenant is explicit there.</summary>
public interface INotificationRepository
{
    /// <summary>Active users of the tenant who hold the permission (if any) and may see the branch (if any), with their channels for the type.</summary>
    Task<IReadOnlyList<NotificationRecipient>> GetRecipientsAsync(int tenantId, NotificationType type, string? permission, int? branchId, int? onlyUserId,
        CancellationToken ct);
    Task<bool> ExistsAsync(int tenantId, NotificationType type, string dedupKey, CancellationToken ct);

    /// <summary>Saves the notifications with their deliveries and gives them their ids.</summary>
    Task AddAsync(IReadOnlyList<Notification> notifications, CancellationToken ct);

    Task<IReadOnlyList<Notification>> GetForUserAsync(bool unreadOnly, int max, CancellationToken ct);
    Task<int> CountUnreadAsync(CancellationToken ct);
    Task MarkReadAsync(IReadOnlyList<long>? ids, DateTime nowUtc, CancellationToken ct);
    Task<IReadOnlyList<(NotificationType Type, NotificationChannels Channels)>> GetPreferencesAsync(CancellationToken ct);
    Task SetPreferencesAsync(IReadOnlyList<(NotificationType Type, NotificationChannels Channels)> preferences, CancellationToken ct);
    Task<IReadOnlyList<NotificationLogRow>> GetLogAsync(DateTime fromUtc, DateTime toUtc, NotificationType? type, CancellationToken ct);

    /// <summary>Every tenant's branches with items at their reorder level or batches near expiry (the nightly digest).</summary>
    Task<IReadOnlyList<StockAlertCounts>> GetStockAlertCountsAsync(DateOnly today, DateOnly nearExpiryUntil, CancellationToken ct);
}

/// <summary>REPOSITORY for connected providers and their health (INT-11).</summary>
public interface IIntegrationRepository
{
    Task<Integration?> GetAsync(int tenantId, IntegrationType type, CancellationToken ct);
    Task<IReadOnlyList<Integration>> GetAllForTenantAsync(int tenantId, CancellationToken ct);

    /// <summary>Inserts or updates (one row per tenant and type).</summary>
    Task SaveAsync(Integration integration, CancellationToken ct);
    Task<IReadOnlyList<QueueHealthRow>> GetQueuesAsync(DateTime nowUtc, CancellationToken ct);

    /// <summary>Every tenant: the integration, enabled or not, whose provider account id a callback names (a WhatsApp phone number id).</summary>
    Task<Integration?> GetByExternalIdAsync(IntegrationType type, string externalId, CancellationToken ct);
}

/// <summary>REPOSITORY for API clients (INT-09). The token endpoint finds a client by its public id, before any tenant is known.</summary>
public interface IApiClientRepository
{
    Task<int> AddAsync(ApiClient client, CancellationToken ct);
    Task<ApiClient?> GetByClientIdAsync(string clientId, CancellationToken ct);
    Task<ApiClient?> GetAsync(int id, CancellationToken ct);
    Task<IReadOnlyList<ApiClient>> GetAllAsync(CancellationToken ct);
    Task UpdateAsync(ApiClient client, CancellationToken ct);
}

/// <summary>REPOSITORY for webhook subscriptions and their delivery queue (INT-09, INT-11).</summary>
public interface IWebhookRepository
{
    Task<int> AddSubscriptionAsync(WebhookSubscription subscription, CancellationToken ct);
    Task<IReadOnlyList<WebhookSubscription>> GetSubscriptionsAsync(int tenantId, CancellationToken ct);
    Task<WebhookSubscription?> GetSubscriptionAsync(int tenantId, int subscriptionId, CancellationToken ct);
    Task UpdateSubscriptionAsync(WebhookSubscription subscription, CancellationToken ct);
    Task AddDeliveriesAsync(IReadOnlyList<WebhookDelivery> deliveries, CancellationToken ct);

    /// <summary>Every tenant's pending deliveries whose time has come (background job).</summary>
    Task<IReadOnlyList<WebhookDelivery>> GetDueDeliveriesAsync(DateTime nowUtc, int max, CancellationToken ct);
    Task<WebhookDelivery?> GetDeliveryAsync(long deliveryId, CancellationToken ct);
    Task<IReadOnlyList<WebhookDelivery>> GetDeliveriesAsync(int? subscriptionId, WebhookDeliveryStatus? status, int max, CancellationToken ct);
    Task UpdateDeliveryAsync(WebhookDelivery delivery, CancellationToken ct);
}

/// <summary>REPOSITORY for the public API's read models (INT-09): lean, paged, the current tenant only.</summary>
public interface IPublicApiRepository
{
    Task<IReadOnlyList<ApiItem>> GetItemsAsync(DateTime? changedSinceUtc, int skip, int take, CancellationToken ct);
    Task<IReadOnlyList<ApiStock>> GetStockAsync(int? branchId, DateOnly today, int skip, int take, CancellationToken ct);
    Task<IReadOnlyList<ApiSale>> GetSalesAsync(DateTime fromUtc, DateTime toUtc, int? branchId, int skip, int take, CancellationToken ct);
    Task<IReadOnlyList<ApiCustomer>> GetCustomersAsync(DateTime? createdSinceUtc, int skip, int take, CancellationToken ct);
    Task<IReadOnlyList<ApiOrder>> GetOrdersAsync(DateTime fromUtc, DateTime toUtc, int skip, int take, CancellationToken ct);
}

/// <summary>REPOSITORY for the import wizard (INT-10).</summary>
public interface IImportRepository
{
    Task<IReadOnlyList<ItemCodeRow>> GetItemsByCodeAsync(IEnumerable<string> codes, CancellationToken ct);
    Task<IReadOnlyList<string>> GetExistingBarcodesAsync(IEnumerable<string> barcodes, CancellationToken ct);
    Task<int> AddJobAsync(ImportKind kind, string fileName, int? branchId, bool dryRun, int total, int valid, int invalid, int imported,
        byte[]? errorFile, DateTime nowUtc, CancellationToken ct);
    Task<IReadOnlyList<ImportJobRow>> GetJobsAsync(int max, CancellationToken ct);
    Task<(string FileName, byte[] Content)?> GetErrorFileAsync(int jobId, CancellationToken ct);
}

#endregion
