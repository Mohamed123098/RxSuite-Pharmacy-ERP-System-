using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Insurance;
using RxSuite.Domain.Insurance;

// In-memory stand-ins for the BRD 8.10 repositories and the eligibility gateway.
partial class Db : IInsuranceRepository, IClaimRepository, IInsuranceEligibilityGateway
{
    public List<Insurer> Insurers = new(); public List<InsurancePlan> InsPlans = new(); public List<InsuranceCard> Cards = new();
    public List<PreApproval> PreApprovals = new(); public List<InsuranceSale> InsuranceSales = new(); public List<ClaimBatch> Batches2 = new();
    public List<(int Batch, decimal Amount, string Reference)> InsurerPayments = new();
    public EligibilityResult Eligibility = new(false, false, null, null);

    Task<EligibilityResult> IInsuranceEligibilityGateway.CheckAsync(string code, string member, CancellationToken ct) => Task.FromResult(Eligibility);

    Task<int> IInsuranceRepository.AddInsurerAsync(Insurer i, CancellationToken ct) { i.AssignId(Insurers.Count + 1); Insurers.Add(i); return Task.FromResult(i.Id); }
    Task<Insurer?> IInsuranceRepository.GetInsurerAsync(int id, CancellationToken ct) => Task.FromResult(Insurers.FirstOrDefault(i => i.Id == id && i.TenantId == Me.TenantId));
    Task<IReadOnlyList<InsurerDto>> IInsuranceRepository.GetInsurersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<InsurerDto>>(Insurers.Where(i => i.TenantId == Me.TenantId).Select(i => new InsurerDto { Id = i.Id, Name = i.Name, Code = i.Code, IsActive = i.IsActive, PlanCount = InsPlans.Count(p => p.InsurerId == i.Id) }).ToList());
    Task<int> IInsuranceRepository.AddPlanAsync(InsurancePlan p, CancellationToken ct) { p.AssignId(InsPlans.Count + 1); InsPlans.Add(p); return Task.FromResult(p.Id); }
    Task<InsurancePlan?> IInsuranceRepository.GetPlanAsync(int id, CancellationToken ct) => Task.FromResult(InsPlans.FirstOrDefault(p => p.Id == id && p.TenantId == Me.TenantId));
    Task<int> IInsuranceRepository.AddCardAsync(InsuranceCard c, CancellationToken ct) { c.AssignId(Cards.Count + 1); Cards.Add(c); return Task.FromResult(c.Id); }
    Task<InsuranceCard?> IInsuranceRepository.GetCardAsync(int id, CancellationToken ct) => Task.FromResult(Cards.FirstOrDefault(c => c.Id == id && c.TenantId == Me.TenantId));
    Task IInsuranceRepository.SetCardImageAsync(int id, string key, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<InsuranceCardDto>> IInsuranceRepository.GetCardsByPatientAsync(int pid, CancellationToken ct) => Task.FromResult<IReadOnlyList<InsuranceCardDto>>(Cards.Where(c => c.PatientId == pid).Select(c => new InsuranceCardDto { Id = c.Id, PlanId = c.PlanId, MemberId = c.MemberId, HasImage = c.ImageKey is not null }).ToList());
    Task<int> IInsuranceRepository.AddPreApprovalAsync(PreApproval a, CancellationToken ct) { a.AssignId(PreApprovals.Count + 1); PreApprovals.Add(a); return Task.FromResult(a.Id); }
    Task<PreApproval?> IInsuranceRepository.GetPreApprovalAsync(int id, CancellationToken ct) => Task.FromResult(PreApprovals.FirstOrDefault(a => a.Id == id && a.TenantId == Me.TenantId));
    Task IInsuranceRepository.UpdatePreApprovalAsync(PreApproval a, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<PreApprovalSummaryDto>> IInsuranceRepository.GetPreApprovalsAsync(PreApprovalStatus? s, CancellationToken ct) => Task.FromResult<IReadOnlyList<PreApprovalSummaryDto>>(PreApprovals.Where(a => s is null || a.Status == s).Select(a => new PreApprovalSummaryDto { Id = a.Id, CardId = a.CardId, Status = a.Status, ApprovalNumber = a.ApprovalNumber, UsedBySaleId = a.UsedBySaleId }).ToList());
    Task<decimal> IInsuranceRepository.GetInsurerShareSinceAsync(int card, DateTime since, CancellationToken ct) => Task.FromResult(InsuranceSales.Where(s => s.CardId == card && s.SoldAtUtc >= since).Sum(s => s.InsurerShare - s.RejectedAmount));

    Task<long> IClaimRepository.AddInsuranceSaleAsync(InsuranceSale s, CancellationToken ct) { s.AssignId(InsuranceSales.Count + 1); InsuranceSales.Add(s); return Task.FromResult(s.Id); }
    Task<InsuranceSale?> IClaimRepository.GetBySaleIdAsync(long id, CancellationToken ct) => Task.FromResult(InsuranceSales.FirstOrDefault(s => s.SaleId == id && s.TenantId == Me.TenantId));
    Task<IReadOnlyList<InsuranceSale>> IClaimRepository.GetBySaleIdsAsync(IEnumerable<long> ids, CancellationToken ct) => Task.FromResult<IReadOnlyList<InsuranceSale>>(InsuranceSales.Where(s => ids.Contains(s.SaleId) && s.TenantId == Me.TenantId).ToList());
    Task IClaimRepository.UpdateInsuranceSalesAsync(IEnumerable<InsuranceSale> s, CancellationToken ct) => Task.CompletedTask;
    Task<(IReadOnlyList<InsuranceSale> Sales, IReadOnlySet<long> WithPrescriptionImage)> IClaimRepository.GetClaimCandidatesAsync(int ins, int y, int m, CancellationToken ct)
    {
        var end = new DateTime(y, m, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1).AddHours(-2);
        IReadOnlyList<InsuranceSale> sales = InsuranceSales.Where(s => s.InsurerId == ins && s.Status == InsuranceSaleStatus.Unclaimed && s.ClaimAmount > 0 && s.SoldAtUtc < end).ToList();
        IReadOnlySet<long> withImage = sales.Where(s => s.PrescriptionId is { } rx && Images.Any(i => i.Rx == rx)).Select(s => s.SaleId).ToHashSet();
        return Task.FromResult((sales, withImage));
    }
    Task<int> IClaimRepository.AddBatchAsync(ClaimBatch b, CancellationToken ct) { b.AssignId(Batches2.Count + 1); Batches2.Add(b); return Task.FromResult(b.Id); }
    Task<ClaimBatch?> IClaimRepository.GetBatchAsync(int id, CancellationToken ct) => Task.FromResult(Batches2.FirstOrDefault(b => b.Id == id && b.TenantId == Me.TenantId));
    Task IClaimRepository.UpdateBatchAsync(ClaimBatch b, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<InsuranceSale>> IClaimRepository.GetBatchSalesAsync(int id, CancellationToken ct) => Task.FromResult<IReadOnlyList<InsuranceSale>>(InsuranceSales.Where(s => s.ClaimBatchId == id).ToList());
    Task<long> IClaimRepository.AddPaymentAsync(int b, decimal a, string r, DateOnly on, int by, DateTime at, CancellationToken ct) { InsurerPayments.Add((b, a, r)); return Task.FromResult((long)InsurerPayments.Count); }
    Task<IReadOnlyList<ClaimFileRow>> IClaimRepository.GetClaimFileRowsAsync(int id, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimFileRow>>(InsuranceSales.Where(s => s.ClaimBatchId == id).SelectMany(s => s.Lines.Select(l => new ClaimFileRow
        { SaleId = s.SaleId, SoldAtUtc = s.SoldAtUtc, PatientName = "Mona", MemberId = Cards.First(c => c.Id == s.CardId).MemberId, ItemName = Items.First(i => i.Id == l.ItemId).NameEn, EligibilityReference = s.EligibilityReference, LineTotal = l.LineTotal, CoveragePercent = l.CoveragePercent, InsurerShare = l.InsurerShare, PatientShare = l.PatientShare, ClaimAmount = s.ClaimAmount, ResubmissionCount = s.ResubmissionCount })).ToList());
    Task<IReadOnlyList<ClaimStatusLine>> IClaimRepository.GetClaimsReportAsync(DateOnly f, DateOnly t, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClaimStatusLine>>(InsuranceSales.GroupBy(s => (s.InsurerId, s.Status)).Select(g => new ClaimStatusLine
        { InsurerId = g.Key.InsurerId, InsurerName = Insurers.First(i => i.Id == g.Key.InsurerId).Name, Status = g.Key.Status, SaleCount = g.Count(), InsurerShare = g.Sum(s => s.InsurerShare), PaidAmount = g.Sum(s => s.PaidAmount), RejectedAmount = g.Sum(s => s.RejectedAmount), Outstanding = g.Sum(s => s.Outstanding) }).ToList());
    Task<IReadOnlyList<RejectionReasonLine>> IClaimRepository.GetRejectionReasonsAsync(DateOnly f, DateOnly t, CancellationToken ct) => Task.FromResult<IReadOnlyList<RejectionReasonLine>>(InsuranceSales.Where(s => s.RejectedAmount > 0).GroupBy(s => (s.InsurerId, s.RejectionReason!)).Select(g => new RejectionReasonLine
        { InsurerId = g.Key.InsurerId, Reason = g.Key.Item2, SaleCount = g.Count(), RejectedAmount = g.Sum(s => s.RejectedAmount) }).ToList());
    Task<IReadOnlyList<AgeingLine>> IClaimRepository.GetAgeingAsync(DateOnly today, CancellationToken ct) => Task.FromResult<IReadOnlyList<AgeingLine>>(InsuranceSales.Where(s => s.Status == InsuranceSaleStatus.Claimed && Batches2.First(b => b.Id == s.ClaimBatchId).SubmittedAtUtc is not null).GroupBy(s => s.InsurerId).Select(g => new AgeingLine
        { InsurerId = g.Key, Days0To30 = g.Sum(s => s.ClaimAmount) }).ToList());
}
