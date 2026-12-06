using System.Globalization;
using System.Text;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Insurance;
using RxSuite.Application.Features.Controlled;

namespace RxSuite.Application.Features.Insurance;

// USE CASES (BRD 8.10): the monthly claim batch per insurer (INS-07, BR-INS-3, US-INS-2), the
// insurer's payments and rejections with resubmission (INS-08, US-INS-3) and the reports (INS-09).

#region Read models

public sealed record ClaimBatchCreated(int BatchId, int SaleCount, decimal ClaimedTotal, IReadOnlyList<ClaimExclusion> Excluded);

public sealed record ClaimBatchDto(int Id, int InsurerId, int Year, int Month, ClaimBatchStatus Status, int SaleCount,
    decimal ClaimedTotal, decimal PaidTotal, decimal RejectedTotal, DateTime? SubmittedAtUtc,
    IReadOnlyList<ClaimedSaleDto> Sales);

public sealed record ClaimedSaleDto(long SaleId, decimal InsurerShare, decimal ClaimAmount, InsuranceSaleStatus Status, decimal PaidAmount,
    decimal RejectedAmount, string? RejectionReason, int ResubmissionCount);

/// <summary>One line of the claim file (INS-07).</summary>
public sealed class ClaimFileRow
{
    public long SaleId { get; set; }
    public DateTime SoldAtUtc { get; set; }
    public string BranchName { get; set; } = string.Empty;
    public string PatientName { get; set; } = string.Empty;
    public string MemberId { get; set; } = string.Empty;
    public string? PrescriptionNumber { get; set; }
    public string? PrescriberName { get; set; }
    public string? ApprovalNumber { get; set; }
    public string EligibilityReference { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string? EdaRegistrationNumber { get; set; }
    public decimal LineTotal { get; set; }
    public decimal CoveragePercent { get; set; }
    public decimal InsurerShare { get; set; }
    public decimal PatientShare { get; set; }

    /// <summary>What this claim asks for the whole sale (less than the shares when it is a resubmission).</summary>
    public decimal ClaimAmount { get; set; }
    public int ResubmissionCount { get; set; }
}

public sealed class ClaimStatusLine
{
    public int InsurerId { get; set; }
    public string InsurerName { get; set; } = string.Empty;
    public InsuranceSaleStatus Status { get; set; }
    public int SaleCount { get; set; }
    public decimal InsurerShare { get; set; }

    /// <summary>The amount waiting for the insurer's answer (claimed sales only).</summary>
    public decimal Outstanding { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal RejectedAmount { get; set; }
}

public sealed class RejectionReasonLine
{
    public int InsurerId { get; set; }
    public string InsurerName { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public int SaleCount { get; set; }
    public decimal RejectedAmount { get; set; }
}

/// <summary>INS-09 ageing: outstanding claimed amounts by days since the batch was submitted.</summary>
public sealed class AgeingLine
{
    public int InsurerId { get; set; }
    public string InsurerName { get; set; } = string.Empty;
    public decimal Days0To30 { get; set; }
    public decimal Days31To60 { get; set; }
    public decimal Days61To90 { get; set; }
    public decimal Over90 { get; set; }
    public decimal Total => Days0To30 + Days31To60 + Days61To90 + Over90;
}

/// <summary>INS-09: per insurer, the insurer's share of insured sales, what came back paid or rejected and the rejection rate.</summary>
public sealed record InsurerClaimSummary(int InsurerId, string InsurerName, int SaleCount, decimal Claimed, decimal Paid,
    decimal Rejected, decimal Outstanding, decimal? RejectionRatePercent);

public sealed record InsuranceReportDto(IReadOnlyList<InsurerClaimSummary> Insurers, IReadOnlyList<ClaimStatusLine> ByStatus,
    IReadOnlyList<RejectionReasonLine> TopRejectionReasons);

/// <summary>INS-08: the insurer's answer for one claimed sale.</summary>
public sealed record ClaimSettlementLine(long SaleId, decimal PaidAmount, decimal RejectedAmount, string? RejectionReason);

internal static class ClaimMappings
{
    public static ClaimBatchDto ToDto(this ClaimBatch b, IEnumerable<InsuranceSale> sales) => new(b.Id, b.InsurerId, b.Year, b.Month,
        b.Status, b.SaleCount, b.ClaimedTotal, b.PaidTotal, b.RejectedTotal, b.SubmittedAtUtc,
        sales.Select(s => new ClaimedSaleDto(s.SaleId, s.InsurerShare, s.ClaimAmount, s.Status, s.PaidAmount, s.RejectedAmount, s.RejectionReason,
            s.ResubmissionCount)).ToList());
}

#endregion

#region Command: build the month's batch (INS-07, BR-INS-3)

[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record GenerateClaimBatchCommand(int InsurerId, int Year, int Month) : ICommand<ClaimBatchCreated>;

internal sealed class GenerateClaimBatchHandler(IClaimRepository claims, IInsuranceRepository insurance, ICurrentUser currentUser,
    IClock clock, IAuditTrail audit) : IRequestHandler<GenerateClaimBatchCommand, ClaimBatchCreated>
{
    public async Task<Result<ClaimBatchCreated>> HandleAsync(GenerateClaimBatchCommand c, CancellationToken ct)
    {
        if (await insurance.GetInsurerAsync(c.InsurerId, ct) is null) return Errors.NotFound("Insurer", c.InsurerId);
        if (new DateOnly(c.Year, Math.Clamp(c.Month, 1, 12), 1) > clock.Today)
            return Error.Validation("Claim.Month", "A claim cannot be made for a month that has not started.");

        var (candidates, withImage) = await claims.GetClaimCandidatesAsync(c.InsurerId, c.Year, c.Month, ct);
        var (batch, excluded) = ClaimBatch.Create(currentUser.TenantId, c.InsurerId, c.Year, c.Month, candidates,
            s => withImage.Contains(s.SaleId), clock.UtcNow);

        await claims.AddBatchAsync(batch, ct);
        var included = candidates.Where(s => withImage.Contains(s.SaleId)).ToList();
        batch.Claim(included);
        await claims.UpdateInsuranceSalesAsync(included, ct);

        await audit.RecordAsync("Insurance", "ClaimBatchCreated", batch.Id,
            newValue: $"{batch.SaleCount} sale(s), {batch.ClaimedTotal:0.00} EGP", ct: ct);
        return new ClaimBatchCreated(batch.Id, batch.SaleCount, batch.ClaimedTotal, excluded);
    }
}

#endregion

#region Commands: submit, record a payment, resubmit (INS-07, INS-08)

[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record SubmitClaimBatchCommand(int BatchId) : ICommand<Unit>;

internal sealed class SubmitClaimBatchHandler(IClaimRepository claims, IClock clock, IAuditTrail audit)
    : IRequestHandler<SubmitClaimBatchCommand, Unit>
{
    public async Task<Result<Unit>> HandleAsync(SubmitClaimBatchCommand c, CancellationToken ct)
    {
        var batch = await claims.GetBatchAsync(c.BatchId, ct);
        if (batch is null) return Errors.NotFound("ClaimBatch", c.BatchId);

        batch.Submit(clock.UtcNow);
        await claims.UpdateBatchAsync(batch, ct);
        await audit.RecordAsync("Insurance", "ClaimBatchSubmitted", batch.Id, ct: ct);
        return Unit.Value;
    }
}

/// <summary>
/// INS-08: one transfer from the insurer, with the paid and rejected amount of each claimed sale.
/// The paid amounts must add up to the transfer.
/// </summary>
[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record RecordInsurerPaymentCommand(int BatchId, decimal Amount, string Reference, DateOnly ReceivedOn,
    IReadOnlyList<ClaimSettlementLine> Lines) : ICommand<ClaimBatchDto>;

internal sealed class RecordInsurerPaymentHandler(IClaimRepository claims, ICurrentUser currentUser, IClock clock, IAuditTrail audit)
    : IRequestHandler<RecordInsurerPaymentCommand, ClaimBatchDto>
{
    public async Task<Result<ClaimBatchDto>> HandleAsync(RecordInsurerPaymentCommand c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.Reference)) return Error.Validation("Payment.Reference", "The payment reference is required.");
        if (c.Lines is null || c.Lines.Count == 0) return Error.Validation("Payment.Lines", "Enter the result of at least one claimed sale.");
        if (c.Lines.Sum(l => l.PaidAmount) != c.Amount)
            return Error.Validation("Payment.Mismatch", $"The paid amounts add up to {c.Lines.Sum(l => l.PaidAmount):0.00}, not {c.Amount:0.00} EGP.");

        var batch = await claims.GetBatchAsync(c.BatchId, ct);
        if (batch is null) return Errors.NotFound("ClaimBatch", c.BatchId);
        if (batch.Status == ClaimBatchStatus.Draft)
            return Error.Conflict("Claim.NotSubmitted", "Submit the batch to the insurer before recording its payments.");

        var sales = (await claims.GetBatchSalesAsync(batch.Id, ct)).ToDictionary(s => s.SaleId);
        foreach (var line in c.Lines)
        {
            if (!sales.TryGetValue(line.SaleId, out var sale))
                return Error.Validation("Payment.UnknownSale", $"Sale {line.SaleId} is not in this batch.");
            sale.Settle(line.PaidAmount, line.RejectedAmount, line.RejectionReason);
        }

        batch.RecordResults(c.Amount, c.Lines.Sum(l => l.RejectedAmount),
            allSalesAnswered: sales.Values.All(s => s.Status != InsuranceSaleStatus.Claimed));

        await claims.AddPaymentAsync(batch.Id, c.Amount, c.Reference.Trim(), c.ReceivedOn, currentUser.UserId, clock.UtcNow, ct);
        await claims.UpdateInsuranceSalesAsync(sales.Values.Where(s => c.Lines.Any(l => l.SaleId == s.SaleId)), ct);
        await claims.UpdateBatchAsync(batch, ct);

        if (c.Lines.Any(l => l.RejectedAmount > 0))
            await audit.RecordAsync("Insurance", "ClaimRejected", batch.Id,
                newValue: $"{c.Lines.Sum(l => l.RejectedAmount):0.00} EGP rejected",
                reason: string.Join(" | ", c.Lines.Where(l => l.RejectedAmount > 0).Select(l => $"{l.SaleId}: {l.RejectionReason}")), ct: ct);

        return batch.ToDto(sales.Values);
    }
}

/// <summary>INS-08: rejected amounts go back to "unclaimed" and join the next batch of their insurer.</summary>
[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record ResubmitRejectedClaimsCommand(IReadOnlyList<long> SaleIds, string Note) : ICommand<int>;

internal sealed class ResubmitRejectedClaimsHandler(IClaimRepository claims, IAuditTrail audit)
    : IRequestHandler<ResubmitRejectedClaimsCommand, int>
{
    public async Task<Result<int>> HandleAsync(ResubmitRejectedClaimsCommand c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.Note)) return Error.Validation("Resubmit.Note", "Say what was corrected before resubmitting.");

        var sales = await claims.GetBySaleIdsAsync(c.SaleIds ?? [], ct);
        if (sales.Count != (c.SaleIds?.Distinct().Count() ?? 0)) return Errors.NotFound("InsuranceSale", c.SaleIds?.FirstOrDefault() ?? 0);

        foreach (var sale in sales) sale.Resubmit();
        await claims.UpdateInsuranceSalesAsync(sales, ct);
        await audit.RecordAsync("Insurance", "ClaimsResubmitted", sales[0].SaleId,
            newValue: string.Join(", ", sales.Select(s => s.SaleId)), reason: c.Note.Trim(), ct: ct);
        return sales.Count;
    }
}

#endregion

#region Queries: the batch, its file, the reports (INS-07, INS-09)

[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record GetClaimBatchQuery(int BatchId) : IQuery<ClaimBatchDto>;

internal sealed class GetClaimBatchHandler(IClaimRepository claims) : IRequestHandler<GetClaimBatchQuery, ClaimBatchDto>
{
    public async Task<Result<ClaimBatchDto>> HandleAsync(GetClaimBatchQuery q, CancellationToken ct) =>
        await claims.GetBatchAsync(q.BatchId, ct) is { } batch
            ? batch.ToDto(await claims.GetBatchSalesAsync(batch.Id, ct))
            : Errors.NotFound("ClaimBatch", q.BatchId);
}

/// <summary>
/// US-INS-2: the batch as a CSV file with one row per claimed item. Insurers' own Excel templates
/// differ; this generic layout carries every field they ask for and can be mapped to each template.
/// </summary>
[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record ExportClaimBatchQuery(int BatchId) : IQuery<ExportedFile>;

internal sealed class ExportClaimBatchHandler(IClaimRepository claims, IAuditTrail audit) : IRequestHandler<ExportClaimBatchQuery, ExportedFile>
{
    private static readonly TimeZoneInfo Cairo = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");

    public async Task<Result<ExportedFile>> HandleAsync(ExportClaimBatchQuery q, CancellationToken ct)
    {
        var batch = await claims.GetBatchAsync(q.BatchId, ct);
        if (batch is null) return Errors.NotFound("ClaimBatch", q.BatchId);

        var rows = await claims.GetClaimFileRowsAsync(batch.Id, ct);
        var csv = new StringBuilder();
        csv.AppendLine(Csv.Row("Sale", "Date / التاريخ", "Branch / الفرع", "Patient / المريض", "Member ID / رقم العضوية",
            "Rx no. / رقم الروشتة", "Prescriber / الطبيب", "Approval / رقم الموافقة", "Eligibility ref. / مرجع الأهلية",
            "Item / الصنف", "EDA reg. / تسجيل الهيئة", "Amount / القيمة", "Coverage % / نسبة التغطية",
            "Insurer / حصة الشركة", "Patient / حصة المريض", "Claimed now / المطالب به", "Resubmission / إعادة"));
        foreach (var r in rows)
            csv.AppendLine(Csv.Row(r.SaleId.ToString(CultureInfo.InvariantCulture),
                TimeZoneInfo.ConvertTimeFromUtc(r.SoldAtUtc, Cairo).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                r.BranchName, r.PatientName, r.MemberId, r.PrescriptionNumber, r.PrescriberName, r.ApprovalNumber,
                r.EligibilityReference, r.ItemName, r.EdaRegistrationNumber, Csv.Money(r.LineTotal), Csv.Money(r.CoveragePercent),
                Csv.Money(r.InsurerShare), Csv.Money(r.PatientShare), Csv.Money(r.ClaimAmount),
                r.ResubmissionCount.ToString(CultureInfo.InvariantCulture)));

        // The file holds patient data, so the download is logged.
        await audit.RecordAsync("Insurance", "ClaimBatchExported", batch.Id, ct: ct);
        return new ExportedFile($"claim-{batch.InsurerId}-{batch.Year}-{batch.Month:00}-{batch.Id}.csv", "text/csv",
            [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv.ToString())]);
    }
}

/// <summary>INS-09 / US-INS-3: claimed, paid, rejected and outstanding per insurer, with the rejection rate and reasons.</summary>
[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record GetInsuranceReportQuery(DateOnly From, DateOnly To) : IQuery<InsuranceReportDto>;

internal sealed class GetInsuranceReportHandler(IClaimRepository claims) : IRequestHandler<GetInsuranceReportQuery, InsuranceReportDto>
{
    public async Task<Result<InsuranceReportDto>> HandleAsync(GetInsuranceReportQuery q, CancellationToken ct)
    {
        if (q.To < q.From) return Error.Validation("Report.Dates", "The end date is before the start date.");

        var byStatus = await claims.GetClaimsReportAsync(q.From, q.To, ct);
        var insurers = byStatus.GroupBy(l => (l.InsurerId, l.InsurerName)).Select(g =>
        {
            var share = g.Sum(l => l.InsurerShare);
            var paid = g.Sum(l => l.PaidAmount);
            var rejected = g.Sum(l => l.RejectedAmount);
            var answered = paid + rejected;
            return new InsurerClaimSummary(g.Key.InsurerId, g.Key.InsurerName, g.Sum(l => l.SaleCount), share, paid, rejected,
                g.Sum(l => l.Outstanding), answered > 0 ? Math.Round(100 * rejected / answered, 1) : null);
        }).OrderByDescending(i => i.Claimed).ToList();

        var reasons = (await claims.GetRejectionReasonsAsync(q.From, q.To, ct)).OrderByDescending(r => r.RejectedAmount).Take(10).ToList();
        return new InsuranceReportDto(insurers, byStatus, reasons);
    }
}

[RequiresPermission(Permissions.InsuranceClaims)]
public sealed record GetInsuranceAgeingQuery : IQuery<IReadOnlyList<AgeingLine>>;

internal sealed class GetInsuranceAgeingHandler(IClaimRepository claims, IClock clock)
    : IRequestHandler<GetInsuranceAgeingQuery, IReadOnlyList<AgeingLine>>
{
    public async Task<Result<IReadOnlyList<AgeingLine>>> HandleAsync(GetInsuranceAgeingQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<AgeingLine>>.Success(await claims.GetAgeingAsync(clock.Today, ct));
}

#endregion

#region CSV helper

internal static class Csv
{
    /// <summary>Every value quoted; one that starts like a spreadsheet formula is neutralised.</summary>
    public static string Row(params string?[] values) => string.Join(",", values.Select(v =>
    {
        var text = v ?? string.Empty;
        if (text.Length > 0 && "=+-@".Contains(text[0]) && !decimal.TryParse(text, CultureInfo.InvariantCulture, out _))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }));

    public static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}

#endregion
