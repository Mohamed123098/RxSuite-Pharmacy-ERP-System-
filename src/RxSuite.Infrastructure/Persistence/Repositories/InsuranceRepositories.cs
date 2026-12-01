using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Insurance;
using RxSuite.Infrastructure.Persistence.Connection;

namespace RxSuite.Infrastructure.Persistence.Repositories;

#region Insurers, plans, cards and pre-approvals

/// <summary>
/// REPOSITORY for the insurance set-up (BRD 8.10): insurers, plans with their formulary, patient
/// cards and pre-approvals. A plan and its items, or a pre-approval and its lines, travel in one call.
/// </summary>
internal sealed class InsuranceRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IInsuranceRepository
{
    #region Insurers

    public async Task<int> AddInsurerAsync(Insurer insurer, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_Insurer_Insert", Scoped(new { insurer.Name, insurer.Code, insurer.IsActive }), ct);
        insurer.AssignId(id);
        return id;
    }

    public Task<Insurer?> GetInsurerAsync(int insurerId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<Insurer>("dbo.usp_Insurer_GetById", Scoped(new { InsurerId = insurerId }), ct);

    public Task<IReadOnlyList<InsurerDto>> GetInsurersAsync(CancellationToken ct) =>
        QueryAsync<InsurerDto>("dbo.usp_Insurer_GetList", Scoped(), ct);

    #endregion

    #region Plans

    public async Task<int> AddPlanAsync(InsurancePlan p, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_InsurancePlan_Insert", Scoped(new
        {
            p.InsurerId, p.Name, p.ValidFrom, p.ValidTo, p.PrescriptionCoverage, p.OverTheCounterCoverage, p.ControlledCoverage,
            p.FixedCoPayPerVisit, p.PerVisitLimit, p.AnnualLimit, FormularyMode = (byte)p.FormularyMode, p.ContractDiscountPercent,
            ItemsJson = Json(p.Items.Select(i => new { i.ItemId, Rule = (byte)i.Rule, i.ContractPrice }))
        }), ct);

        p.AssignId(id);
        return id;
    }

    /// <summary>Result sets: 1 the plan, 2 its items.</summary>
    public Task<InsurancePlan?> GetPlanAsync(int planId, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_InsurancePlan_GetById", Scoped(new { PlanId = planId }), async grid =>
        {
            var plan = await grid.ReadSingleOrDefaultAsync<InsurancePlan>();
            var items = await grid.ReadAsync<PlanItemRow>();
            plan?.LoadItems(items.Select(i => new PlanItem(i.ItemId, (PlanItemRule)i.Rule, i.ContractPrice)));
            return plan;
        }, ct);

    private sealed class PlanItemRow
    {
        public int ItemId { get; set; }
        public byte Rule { get; set; }
        public decimal? ContractPrice { get; set; }
    }

    #endregion

    #region Cards

    public async Task<int> AddCardAsync(InsuranceCard c, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_InsuranceCard_Insert", Scoped(new
        {
            c.PatientId, c.PlanId, c.MemberId, c.ValidFrom, c.ValidTo, c.PrincipalMemberId, c.Relationship, c.IsActive
        }), ct);

        c.AssignId(id);
        return id;
    }

    public Task<InsuranceCard?> GetCardAsync(int cardId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<InsuranceCard>("dbo.usp_InsuranceCard_GetById", Scoped(new { CardId = cardId }), ct);

    public Task SetCardImageAsync(int cardId, string imageKey, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_InsuranceCard_SetImage", Scoped(new { CardId = cardId, ImageKey = imageKey }), ct);

    public Task<IReadOnlyList<InsuranceCardDto>> GetCardsByPatientAsync(int patientId, CancellationToken ct) =>
        QueryAsync<InsuranceCardDto>("dbo.usp_InsuranceCard_GetByPatient", Scoped(new { PatientId = patientId }), ct);

    #endregion

    #region Pre-approvals

    public async Task<int> AddPreApprovalAsync(PreApproval a, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_PreApproval_Insert", Scoped(new
        {
            a.CardId, a.PrescriptionId, Status = (byte)a.Status, a.RequestedAtUtc,
            LinesJson = Json(a.Lines.Select(l => new { l.ItemId, l.RequestedQuantity }))
        }), ct);

        a.AssignId(id);
        return id;
    }

    /// <summary>Result sets: 1 the request, 2 its items.</summary>
    public Task<PreApproval?> GetPreApprovalAsync(int preApprovalId, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_PreApproval_GetById", Scoped(new { PreApprovalId = preApprovalId }), async grid =>
        {
            var approval = await grid.ReadSingleOrDefaultAsync<PreApproval>();
            var lines = await grid.ReadAsync<PreApprovalLine>();
            approval?.LoadLines(lines);
            return approval;
        }, ct);

    public Task UpdatePreApprovalAsync(PreApproval a, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_PreApproval_Update", Scoped(new
        {
            PreApprovalId = a.Id, Status = (byte)a.Status, a.ApprovalNumber, a.Note, a.DocumentKey, a.DecidedAtUtc, a.UsedBySaleId,
            LinesJson = Json(a.Lines.Select(l => new { l.ItemId, l.ApprovedQuantity }))
        }), ct);

    public Task<IReadOnlyList<PreApprovalSummaryDto>> GetPreApprovalsAsync(PreApprovalStatus? status, CancellationToken ct) =>
        QueryAsync<PreApprovalSummaryDto>("dbo.usp_PreApproval_GetList", Scoped(new { Status = (byte?)status }), ct);

    public Task<decimal> GetInsurerShareSinceAsync(int cardId, DateTime sinceUtc, CancellationToken ct) =>
        ExecuteScalarAsync<decimal>("dbo.usp_InsuranceSale_InsurerShareSince", Scoped(new { CardId = cardId, SinceUtc = sinceUtc }), ct);

    #endregion
}

#endregion

#region Insured sales, claim batches and reports

/// <summary>
/// REPOSITORY for the insurer's side of sales and the monthly claims (INS-05..INS-09). Every read of
/// insured sales returns two result sets, the sales and their lines, joined here in one place.
/// </summary>
internal sealed class ClaimRepository(IDbSession session, ICurrentUser currentUser)
    : StoredProcedureRepository(session, currentUser), IClaimRepository
{
    #region Insured sales

    public async Task<long> AddInsuranceSaleAsync(InsuranceSale s, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<long>("dbo.usp_InsuranceSale_Insert", Scoped(new
        {
            s.SaleId, s.BranchId, s.CardId, s.PlanId, s.InsurerId, s.PrescriptionId, s.PreApprovalId, s.EligibilityReference,
            s.InsurerShare, s.PatientShare, s.ClaimAmount, Status = (byte)s.Status, s.SoldAtUtc,
            LinesJson = Json(s.Lines.Select(l => new
            {
                l.SaleLineNumber, l.ItemId, l.LineTotal, l.CoveragePercent, l.InsurerShare, l.PatientShare, l.Note
            }))
        }), ct);

        s.AssignId(id);
        return id;
    }

    public async Task<InsuranceSale?> GetBySaleIdAsync(long saleId, CancellationToken ct) =>
        (await GetBySaleIdsAsync([saleId], ct)).FirstOrDefault();

    public Task<IReadOnlyList<InsuranceSale>> GetBySaleIdsAsync(IEnumerable<long> saleIds, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_InsuranceSale_GetBySaleIds", Scoped(new { SaleIdsJson = Json(saleIds.Distinct()) }),
            async grid => WithLines((await grid.ReadAsync<InsuranceSale>()).ToList(), await grid.ReadAsync<InsuredLineRow>()), ct);

    public Task UpdateInsuranceSalesAsync(IEnumerable<InsuranceSale> sales, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_InsuranceSale_UpdateMany", Scoped(new
        {
            SalesJson = Json(sales.Select(s => new
            {
                s.Id, Status = (byte)s.Status, s.ClaimAmount, s.ClaimBatchId, s.PaidAmount, s.RejectedAmount, s.RejectionReason,
                s.ResubmissionCount
            }))
        }), ct);

    /// <summary>Result sets: 1 the sales, 2 their lines, 3 the sale Ids with a prescription image.</summary>
    public Task<(IReadOnlyList<InsuranceSale> Sales, IReadOnlySet<long> WithPrescriptionImage)> GetClaimCandidatesAsync(int insurerId,
        int year, int month, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_Claim_GetCandidates", Scoped(new { InsurerId = insurerId, Year = year, Month = month }),
            async grid =>
            {
                var sales = WithLines((await grid.ReadAsync<InsuranceSale>()).ToList(), await grid.ReadAsync<InsuredLineRow>());
                IReadOnlySet<long> withImage = (await grid.ReadAsync<long>()).ToHashSet();
                return (sales, withImage);
            }, ct);

    #endregion

    #region Batches and payments

    public async Task<int> AddBatchAsync(ClaimBatch b, CancellationToken ct)
    {
        var id = await ExecuteScalarAsync<int>("dbo.usp_ClaimBatch_Insert", Scoped(new
        {
            b.InsurerId, b.Year, b.Month, Status = (byte)b.Status, b.SaleCount, b.ClaimedTotal, b.CreatedAtUtc
        }), ct);

        b.AssignId(id);
        return id;
    }

    public Task<ClaimBatch?> GetBatchAsync(int batchId, CancellationToken ct) =>
        QuerySingleOrDefaultAsync<ClaimBatch>("dbo.usp_ClaimBatch_GetById", Scoped(new { BatchId = batchId }), ct);

    public Task UpdateBatchAsync(ClaimBatch b, CancellationToken ct) =>
        ExecuteAsync("dbo.usp_ClaimBatch_Update", Scoped(new
        {
            BatchId = b.Id, Status = (byte)b.Status, b.PaidTotal, b.RejectedTotal, b.SubmittedAtUtc
        }), ct);

    public Task<IReadOnlyList<InsuranceSale>> GetBatchSalesAsync(int batchId, CancellationToken ct) =>
        QueryMultipleAsync("dbo.usp_ClaimBatch_GetSales", Scoped(new { BatchId = batchId }),
            async grid => WithLines((await grid.ReadAsync<InsuranceSale>()).ToList(), await grid.ReadAsync<InsuredLineRow>()), ct);

    public Task<long> AddPaymentAsync(int batchId, decimal amount, string reference, DateOnly receivedOn, int recordedBy,
        DateTime recordedAtUtc, CancellationToken ct) =>
        ExecuteScalarAsync<long>("dbo.usp_InsurerPayment_Insert", Scoped(new
        {
            BatchId = batchId, Amount = amount, Reference = reference, ReceivedOn = receivedOn, RecordedBy = recordedBy,
            RecordedAtUtc = recordedAtUtc
        }), ct);

    #endregion

    #region Claim file and reports

    public Task<IReadOnlyList<ClaimFileRow>> GetClaimFileRowsAsync(int batchId, CancellationToken ct) =>
        QueryAsync<ClaimFileRow>("dbo.usp_Claim_FileRows", Scoped(new { BatchId = batchId }), ct);

    public Task<IReadOnlyList<ClaimStatusLine>> GetClaimsReportAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        QueryAsync<ClaimStatusLine>("dbo.usp_Report_InsuranceClaims", Scoped(new { From = from, To = to }), ct);

    public Task<IReadOnlyList<RejectionReasonLine>> GetRejectionReasonsAsync(DateOnly from, DateOnly to, CancellationToken ct) =>
        QueryAsync<RejectionReasonLine>("dbo.usp_Report_InsuranceRejections", Scoped(new { From = from, To = to }), ct);

    public Task<IReadOnlyList<AgeingLine>> GetAgeingAsync(DateOnly today, CancellationToken ct) =>
        QueryAsync<AgeingLine>("dbo.usp_Report_InsuranceAgeing", Scoped(new { Today = today }), ct);

    #endregion

    #region Mapping

    /// <summary>The line row as the procedures return it; InsuranceSaleId says which sale it belongs to.</summary>
    private sealed class InsuredLineRow
    {
        public long InsuranceSaleId { get; set; }
        public int SaleLineNumber { get; set; }
        public int ItemId { get; set; }
        public decimal LineTotal { get; set; }
        public decimal CoveragePercent { get; set; }
        public decimal InsurerShare { get; set; }
        public decimal PatientShare { get; set; }
        public string? Note { get; set; }
    }

    private static IReadOnlyList<InsuranceSale> WithLines(List<InsuranceSale> sales, IEnumerable<InsuredLineRow> lines)
    {
        var bySale = lines.ToLookup(l => l.InsuranceSaleId);
        foreach (var sale in sales)
            sale.LoadLines(bySale[sale.Id].OrderBy(l => l.SaleLineNumber).Select(l =>
                new InsuredLineShare(l.SaleLineNumber, l.ItemId, l.LineTotal, l.CoveragePercent, l.InsurerShare, l.PatientShare, l.Note)));
        return sales;
    }

    #endregion
}

#endregion
