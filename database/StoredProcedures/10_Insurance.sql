/* Insurance procedures (BRD 8.10): insurers, plans with their formulary, patient cards,
   pre-approvals, the insurer's side of each insured sale, monthly claim batches, insurer
   payments and the claim reports. Cairo dates use AT TIME ZONE 'Egypt Standard Time'. */

-- #region usp_Insurer_Insert : INS-01 a new insurer; returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_Insurer_Insert
    @TenantId INT, @Name NVARCHAR(150), @Code NVARCHAR(30), @IsActive BIT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.Insurers (TenantId, Name, Code, IsActive) VALUES (@TenantId, @Name, @Code, @IsActive);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_Insurer_GetById
CREATE OR ALTER PROCEDURE dbo.usp_Insurer_GetById
    @TenantId INT, @InsurerId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, Name, Code, IsActive FROM dbo.Insurers WHERE TenantId = @TenantId AND Id = @InsurerId;
END
GO
-- #endregion

-- #region usp_Insurer_GetList : every insurer with how many plans it has
CREATE OR ALTER PROCEDURE dbo.usp_Insurer_GetList
    @TenantId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id, i.Name, i.Code, i.IsActive,
           (SELECT COUNT(*) FROM dbo.InsurancePlans p WHERE p.TenantId = @TenantId AND p.InsurerId = i.Id) AS PlanCount
    FROM dbo.Insurers i
    WHERE i.TenantId = @TenantId
    ORDER BY i.Name;
END
GO
-- #endregion

-- #region usp_InsurancePlan_Insert : INS-01 a plan with its formulary and contract prices; returns the Id
/* @ItemsJson: [{ "ItemId", "Rule", "ContractPrice" }] */
CREATE OR ALTER PROCEDURE dbo.usp_InsurancePlan_Insert
    @TenantId INT, @InsurerId INT, @Name NVARCHAR(150), @ValidFrom DATE, @ValidTo DATE,
    @PrescriptionCoverage DECIMAL(5,2), @OverTheCounterCoverage DECIMAL(5,2), @ControlledCoverage DECIMAL(5,2),
    @FixedCoPayPerVisit DECIMAL(18,2), @PerVisitLimit DECIMAL(18,2) = NULL, @AnnualLimit DECIMAL(18,2) = NULL,
    @FormularyMode TINYINT, @ContractDiscountPercent DECIMAL(5,2), @ItemsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Insurers WHERE TenantId = @TenantId AND Id = @InsurerId)
        THROW 50040, 'The insurer does not exist.', 1;

    INSERT INTO dbo.InsurancePlans (TenantId, InsurerId, Name, ValidFrom, ValidTo, PrescriptionCoverage, OverTheCounterCoverage,
                                    ControlledCoverage, FixedCoPayPerVisit, PerVisitLimit, AnnualLimit, FormularyMode,
                                    ContractDiscountPercent)
    VALUES (@TenantId, @InsurerId, @Name, @ValidFrom, @ValidTo, @PrescriptionCoverage, @OverTheCounterCoverage,
            @ControlledCoverage, @FixedCoPayPerVisit, @PerVisitLimit, @AnnualLimit, @FormularyMode, @ContractDiscountPercent);

    DECLARE @PlanId INT = CAST(SCOPE_IDENTITY() AS INT);

    -- Only the tenant's own items can be put on the plan.
    INSERT INTO dbo.InsurancePlanItems (PlanId, ItemId, TenantId, [Rule], ContractPrice)
    SELECT @PlanId, i.Id, @TenantId, j.[Rule], j.ContractPrice
    FROM OPENJSON(@ItemsJson) WITH ([ItemId] INT, [Rule] TINYINT, [ContractPrice] DECIMAL(18,2)) j
    JOIN dbo.Items i ON i.Id = j.ItemId AND i.TenantId = @TenantId;

    SELECT @PlanId;
END
GO
-- #endregion

-- #region usp_InsurancePlan_GetById : result sets 1 the plan, 2 its items
CREATE OR ALTER PROCEDURE dbo.usp_InsurancePlan_GetById
    @TenantId INT, @PlanId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, InsurerId, Name, ValidFrom, ValidTo, PrescriptionCoverage, OverTheCounterCoverage, ControlledCoverage,
           FixedCoPayPerVisit, PerVisitLimit, AnnualLimit, FormularyMode, ContractDiscountPercent
    FROM dbo.InsurancePlans
    WHERE TenantId = @TenantId AND Id = @PlanId;

    SELECT ItemId, [Rule], ContractPrice
    FROM dbo.InsurancePlanItems
    WHERE TenantId = @TenantId AND PlanId = @PlanId;
END
GO
-- #endregion

-- #region usp_InsuranceCard_Insert : INS-02 a patient's card; returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceCard_Insert
    @TenantId INT, @PatientId INT, @PlanId INT, @MemberId NVARCHAR(50), @ValidFrom DATE, @ValidTo DATE,
    @PrincipalMemberId NVARCHAR(50) = NULL, @Relationship NVARCHAR(50) = NULL, @IsActive BIT
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Patients WHERE TenantId = @TenantId AND Id = @PatientId)
       OR NOT EXISTS (SELECT 1 FROM dbo.InsurancePlans WHERE TenantId = @TenantId AND Id = @PlanId)
        THROW 50041, 'The patient or the plan does not exist.', 1;

    INSERT INTO dbo.InsuranceCards (TenantId, PatientId, PlanId, MemberId, ValidFrom, ValidTo, PrincipalMemberId, Relationship, IsActive)
    VALUES (@TenantId, @PatientId, @PlanId, @MemberId, @ValidFrom, @ValidTo, @PrincipalMemberId, @Relationship, @IsActive);

    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_InsuranceCard_GetById
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceCard_GetById
    @TenantId INT, @CardId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, PatientId, PlanId, MemberId, ValidFrom, ValidTo, PrincipalMemberId, Relationship, ImageKey, IsActive
    FROM dbo.InsuranceCards
    WHERE TenantId = @TenantId AND Id = @CardId;
END
GO
-- #endregion

-- #region usp_InsuranceCard_SetImage : the encrypted image of the card (INS-02)
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceCard_SetImage
    @TenantId INT, @CardId INT, @ImageKey NVARCHAR(200)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.InsuranceCards SET ImageKey = @ImageKey WHERE TenantId = @TenantId AND Id = @CardId;
END
GO
-- #endregion

-- #region usp_InsuranceCard_GetByPatient : a patient's cards, newest first
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceCard_GetByPatient
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.Id, c.PlanId, p.Name AS PlanName, i.Name AS InsurerName, c.MemberId, c.ValidFrom, c.ValidTo,
           c.PrincipalMemberId, c.Relationship, CAST(CASE WHEN c.ImageKey IS NULL THEN 0 ELSE 1 END AS BIT) AS HasImage
    FROM dbo.InsuranceCards c
    JOIN dbo.InsurancePlans p ON p.Id = c.PlanId AND p.TenantId = @TenantId
    JOIN dbo.Insurers i ON i.Id = p.InsurerId AND i.TenantId = @TenantId
    WHERE c.TenantId = @TenantId AND c.PatientId = @PatientId AND c.IsActive = 1
    ORDER BY c.ValidTo DESC;
END
GO
-- #endregion

-- #region usp_PreApproval_Insert : INS-04 a request with its items; returns the Id
/* @LinesJson: [{ "ItemId", "RequestedQuantity" }] */
CREATE OR ALTER PROCEDURE dbo.usp_PreApproval_Insert
    @TenantId INT, @CardId INT, @PrescriptionId INT = NULL, @Status TINYINT, @RequestedAtUtc DATETIME2(0), @LinesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.InsuranceCards WHERE TenantId = @TenantId AND Id = @CardId)
        THROW 50042, 'The insurance card does not exist.', 1;

    INSERT INTO dbo.PreApprovals (TenantId, CardId, PrescriptionId, Status, RequestedAtUtc)
    VALUES (@TenantId, @CardId, @PrescriptionId, @Status, @RequestedAtUtc);

    DECLARE @PreApprovalId INT = CAST(SCOPE_IDENTITY() AS INT);

    INSERT INTO dbo.PreApprovalLines (PreApprovalId, ItemId, TenantId, RequestedQuantity)
    SELECT @PreApprovalId, i.Id, @TenantId, j.RequestedQuantity
    FROM OPENJSON(@LinesJson) WITH (ItemId INT, RequestedQuantity INT) j
    JOIN dbo.Items i ON i.Id = j.ItemId AND i.TenantId = @TenantId;

    SELECT @PreApprovalId;
END
GO
-- #endregion

-- #region usp_PreApproval_GetById : result sets 1 the request, 2 its items
CREATE OR ALTER PROCEDURE dbo.usp_PreApproval_GetById
    @TenantId INT, @PreApprovalId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, CardId, PrescriptionId, Status, ApprovalNumber, Note, DocumentKey, RequestedAtUtc, DecidedAtUtc, UsedBySaleId
    FROM dbo.PreApprovals
    WHERE TenantId = @TenantId AND Id = @PreApprovalId;

    SELECT ItemId, RequestedQuantity, ApprovedQuantity
    FROM dbo.PreApprovalLines
    WHERE TenantId = @TenantId AND PreApprovalId = @PreApprovalId;
END
GO
-- #endregion

-- #region usp_PreApproval_Update : the decision, granted quantities, document and the sale that used it
/* @LinesJson: [{ "ItemId", "ApprovedQuantity" }] */
CREATE OR ALTER PROCEDURE dbo.usp_PreApproval_Update
    @TenantId INT, @PreApprovalId INT, @Status TINYINT, @ApprovalNumber NVARCHAR(50) = NULL, @Note NVARCHAR(300) = NULL,
    @DocumentKey NVARCHAR(200) = NULL, @DecidedAtUtc DATETIME2(0) = NULL, @UsedBySaleId BIGINT = NULL, @LinesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.PreApprovals
    SET Status = @Status, ApprovalNumber = @ApprovalNumber, Note = @Note, DocumentKey = @DocumentKey,
        DecidedAtUtc = @DecidedAtUtc, UsedBySaleId = @UsedBySaleId
    WHERE TenantId = @TenantId AND Id = @PreApprovalId
      AND (UsedBySaleId IS NULL OR UsedBySaleId = @UsedBySaleId);  -- used once, never re-used

    IF @@ROWCOUNT = 0 THROW 50043, 'The pre-approval does not exist or was already used.', 1;

    UPDATE l SET ApprovedQuantity = j.ApprovedQuantity
    FROM dbo.PreApprovalLines l
    JOIN OPENJSON(@LinesJson) WITH (ItemId INT, ApprovedQuantity INT) j ON j.ItemId = l.ItemId
    WHERE l.TenantId = @TenantId AND l.PreApprovalId = @PreApprovalId;
END
GO
-- #endregion

-- #region usp_PreApproval_GetList : the requests, optionally of one status, newest first
CREATE OR ALTER PROCEDURE dbo.usp_PreApproval_GetList
    @TenantId INT, @Status TINYINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (500) a.Id, a.CardId, pt.FullName AS PatientName, i.Name AS InsurerName, a.Status, a.ApprovalNumber,
           a.RequestedAtUtc, a.DecidedAtUtc, a.UsedBySaleId
    FROM dbo.PreApprovals a
    JOIN dbo.InsuranceCards c ON c.Id = a.CardId AND c.TenantId = @TenantId
    JOIN dbo.Patients pt ON pt.Id = c.PatientId AND pt.TenantId = @TenantId
    JOIN dbo.InsurancePlans p ON p.Id = c.PlanId AND p.TenantId = @TenantId
    JOIN dbo.Insurers i ON i.Id = p.InsurerId AND i.TenantId = @TenantId
    WHERE a.TenantId = @TenantId AND (@Status IS NULL OR a.Status = @Status)
    ORDER BY a.RequestedAtUtc DESC;
END
GO
-- #endregion

-- #region usp_InsuranceSale_InsurerShareSince : the annual limit, what the insurer has taken on (rejections excluded)
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceSale_InsurerShareSince
    @TenantId INT, @CardId INT, @SinceUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(SUM(InsurerShare - RejectedAmount), 0)
    FROM dbo.InsuranceSales
    WHERE TenantId = @TenantId AND CardId = @CardId AND SoldAtUtc >= @SinceUtc;
END
GO
-- #endregion

-- #region usp_InsuranceSale_Insert : INS-05 the insurer's side of a receipt with its lines; returns the Id
/* @LinesJson: [{ "SaleLineNumber", "ItemId", "LineTotal", "CoveragePercent", "InsurerShare", "PatientShare", "Note" }] */
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceSale_Insert
    @TenantId INT, @SaleId BIGINT, @BranchId INT, @CardId INT, @PlanId INT, @InsurerId INT, @PrescriptionId INT = NULL,
    @PreApprovalId INT = NULL, @EligibilityReference NVARCHAR(100), @InsurerShare DECIMAL(18,2), @PatientShare DECIMAL(18,2),
    @ClaimAmount DECIMAL(18,2), @Status TINYINT, @SoldAtUtc DATETIME2(0), @LinesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.InsuranceSales (TenantId, SaleId, BranchId, CardId, PlanId, InsurerId, PrescriptionId, PreApprovalId,
                                    EligibilityReference, InsurerShare, PatientShare, ClaimAmount, Status, SoldAtUtc)
    VALUES (@TenantId, @SaleId, @BranchId, @CardId, @PlanId, @InsurerId, @PrescriptionId, @PreApprovalId,
            @EligibilityReference, @InsurerShare, @PatientShare, @ClaimAmount, @Status, @SoldAtUtc);

    DECLARE @InsuranceSaleId BIGINT = CAST(SCOPE_IDENTITY() AS BIGINT);

    INSERT INTO dbo.InsuranceSaleLines (InsuranceSaleId, SaleLineNumber, TenantId, ItemId, LineTotal, CoveragePercent,
                                        InsurerShare, PatientShare, Note)
    SELECT @InsuranceSaleId, j.SaleLineNumber, @TenantId, j.ItemId, j.LineTotal, j.CoveragePercent, j.InsurerShare,
           j.PatientShare, j.Note
    FROM OPENJSON(@LinesJson) WITH (SaleLineNumber INT, ItemId INT, LineTotal DECIMAL(18,2), CoveragePercent DECIMAL(5,2),
                                    InsurerShare DECIMAL(18,2), PatientShare DECIMAL(18,2), Note NVARCHAR(200)) j;

    SELECT @InsuranceSaleId;
END
GO
-- #endregion

-- #region usp_InsuranceSale_GetBySaleIds : result sets 1 the insured sales, 2 their lines (JSON array of sale Ids)
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceSale_GetBySaleIds
    @TenantId INT, @SaleIdsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id, s.TenantId, s.SaleId, s.BranchId, s.CardId, s.PlanId, s.InsurerId, s.PrescriptionId, s.PreApprovalId,
           s.EligibilityReference, s.InsurerShare, s.PatientShare, s.ClaimAmount, s.Status, s.ClaimBatchId, s.PaidAmount,
           s.RejectedAmount, s.RejectionReason, s.ResubmissionCount, s.SoldAtUtc
    INTO #Sales
    FROM dbo.InsuranceSales s
    WHERE s.TenantId = @TenantId AND s.SaleId IN (SELECT CAST(j.[value] AS BIGINT) FROM OPENJSON(@SaleIdsJson) j);

    SELECT * FROM #Sales;

    SELECT l.InsuranceSaleId, l.SaleLineNumber, l.ItemId, l.LineTotal, l.CoveragePercent, l.InsurerShare, l.PatientShare, l.Note
    FROM dbo.InsuranceSaleLines l
    JOIN #Sales s ON s.Id = l.InsuranceSaleId
    WHERE l.TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_InsuranceSale_UpdateMany : status, amounts, reason, batch and resubmissions of several sales
/* @SalesJson: [{ "Id", "Status", "ClaimAmount", "ClaimBatchId", "PaidAmount", "RejectedAmount", "RejectionReason", "ResubmissionCount" }] */
CREATE OR ALTER PROCEDURE dbo.usp_InsuranceSale_UpdateMany
    @TenantId INT, @SalesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE s
    SET Status = j.Status, ClaimAmount = j.ClaimAmount, ClaimBatchId = j.ClaimBatchId, PaidAmount = j.PaidAmount,
        RejectedAmount = j.RejectedAmount, RejectionReason = j.RejectionReason, ResubmissionCount = j.ResubmissionCount
    FROM dbo.InsuranceSales s
    JOIN OPENJSON(@SalesJson) WITH (Id BIGINT, Status TINYINT, ClaimAmount DECIMAL(18,2), ClaimBatchId INT,
                                    PaidAmount DECIMAL(18,2), RejectedAmount DECIMAL(18,2), RejectionReason NVARCHAR(300),
                                    ResubmissionCount INT) j ON j.Id = s.Id
    WHERE s.TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_Claim_GetCandidates : INS-07 unclaimed sales of an insurer up to the end of a Cairo month
/* Result sets: 1 the sales, 2 their lines, 3 the sale Ids whose prescription has an image (BR-INS-3).
   Earlier months are included so resubmitted claims join the next batch. */
CREATE OR ALTER PROCEDURE dbo.usp_Claim_GetCandidates
    @TenantId INT, @InsurerId INT, @Year INT, @Month INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @MonthEndUtc DATETIME2(0) =
        CAST(CAST(DATEADD(MONTH, 1, DATEFROMPARTS(@Year, @Month, 1)) AS DATETIME2(0)) AT TIME ZONE 'Egypt Standard Time'
             AT TIME ZONE 'UTC' AS DATETIME2(0));

    SELECT s.Id, s.TenantId, s.SaleId, s.BranchId, s.CardId, s.PlanId, s.InsurerId, s.PrescriptionId, s.PreApprovalId,
           s.EligibilityReference, s.InsurerShare, s.PatientShare, s.ClaimAmount, s.Status, s.ClaimBatchId, s.PaidAmount,
           s.RejectedAmount, s.RejectionReason, s.ResubmissionCount, s.SoldAtUtc
    INTO #Sales
    FROM dbo.InsuranceSales s WITH (UPDLOCK)
    WHERE s.TenantId = @TenantId AND s.InsurerId = @InsurerId AND s.Status = 1 AND s.ClaimAmount > 0
      AND s.SoldAtUtc < @MonthEndUtc;

    SELECT * FROM #Sales;

    SELECT l.InsuranceSaleId, l.SaleLineNumber, l.ItemId, l.LineTotal, l.CoveragePercent, l.InsurerShare, l.PatientShare, l.Note
    FROM dbo.InsuranceSaleLines l
    JOIN #Sales s ON s.Id = l.InsuranceSaleId
    WHERE l.TenantId = @TenantId;

    SELECT s.SaleId
    FROM #Sales s
    WHERE EXISTS (SELECT 1 FROM dbo.PrescriptionImages pi WHERE pi.TenantId = @TenantId AND pi.PrescriptionId = s.PrescriptionId);
END
GO
-- #endregion

-- #region usp_ClaimBatch_Insert : returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_ClaimBatch_Insert
    @TenantId INT, @InsurerId INT, @Year INT, @Month INT, @Status TINYINT, @SaleCount INT, @ClaimedTotal DECIMAL(18,2),
    @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.ClaimBatches (TenantId, InsurerId, [Year], [Month], Status, SaleCount, ClaimedTotal, CreatedAtUtc)
    VALUES (@TenantId, @InsurerId, @Year, @Month, @Status, @SaleCount, @ClaimedTotal, @CreatedAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_ClaimBatch_GetById
CREATE OR ALTER PROCEDURE dbo.usp_ClaimBatch_GetById
    @TenantId INT, @BatchId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, InsurerId, [Year], [Month], Status, SaleCount, ClaimedTotal, PaidTotal, RejectedTotal, CreatedAtUtc,
           SubmittedAtUtc
    FROM dbo.ClaimBatches
    WHERE TenantId = @TenantId AND Id = @BatchId;
END
GO
-- #endregion

-- #region usp_ClaimBatch_Update : status, submission time and the paid and rejected totals
CREATE OR ALTER PROCEDURE dbo.usp_ClaimBatch_Update
    @TenantId INT, @BatchId INT, @Status TINYINT, @PaidTotal DECIMAL(18,2), @RejectedTotal DECIMAL(18,2),
    @SubmittedAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.ClaimBatches
    SET Status = @Status, PaidTotal = @PaidTotal, RejectedTotal = @RejectedTotal, SubmittedAtUtc = @SubmittedAtUtc
    WHERE TenantId = @TenantId AND Id = @BatchId;
END
GO
-- #endregion

-- #region usp_ClaimBatch_GetSales : result sets 1 the sales of a batch, 2 their lines
CREATE OR ALTER PROCEDURE dbo.usp_ClaimBatch_GetSales
    @TenantId INT, @BatchId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id, s.TenantId, s.SaleId, s.BranchId, s.CardId, s.PlanId, s.InsurerId, s.PrescriptionId, s.PreApprovalId,
           s.EligibilityReference, s.InsurerShare, s.PatientShare, s.ClaimAmount, s.Status, s.ClaimBatchId, s.PaidAmount,
           s.RejectedAmount, s.RejectionReason, s.ResubmissionCount, s.SoldAtUtc
    INTO #Sales
    FROM dbo.InsuranceSales s
    WHERE s.TenantId = @TenantId AND s.ClaimBatchId = @BatchId;

    SELECT * FROM #Sales ORDER BY SoldAtUtc;

    SELECT l.InsuranceSaleId, l.SaleLineNumber, l.ItemId, l.LineTotal, l.CoveragePercent, l.InsurerShare, l.PatientShare, l.Note
    FROM dbo.InsuranceSaleLines l
    JOIN #Sales s ON s.Id = l.InsuranceSaleId
    WHERE l.TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_InsurerPayment_Insert : INS-08 money received against a batch; returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_InsurerPayment_Insert
    @TenantId INT, @BatchId INT, @Amount DECIMAL(18,2), @Reference NVARCHAR(100), @ReceivedOn DATE, @RecordedBy INT,
    @RecordedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.ClaimBatches WHERE TenantId = @TenantId AND Id = @BatchId)
        THROW 50044, 'The claim batch does not exist.', 1;

    INSERT INTO dbo.InsurerPayments (TenantId, ClaimBatchId, Amount, Reference, ReceivedOn, RecordedBy, RecordedAtUtc)
    VALUES (@TenantId, @BatchId, @Amount, @Reference, @ReceivedOn, @RecordedBy, @RecordedAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS BIGINT);
END
GO
-- #endregion

-- #region usp_Claim_FileRows : INS-07 one row per claimed line, with patient, member, prescription and approval
CREATE OR ALTER PROCEDURE dbo.usp_Claim_FileRows
    @TenantId INT, @BatchId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.SaleId, s.SoldAtUtc, b.NameEn AS BranchName, pt.FullName AS PatientName, c.MemberId,
           rx.PrescriptionNumber, pr.FullName AS PrescriberName, pa.ApprovalNumber, s.EligibilityReference,
           it.NameEn AS ItemName, d.EdaRegistrationNumber, l.LineTotal, l.CoveragePercent, l.InsurerShare, l.PatientShare,
           s.ClaimAmount, s.ResubmissionCount
    FROM dbo.InsuranceSales s
    JOIN dbo.InsuranceSaleLines l ON l.InsuranceSaleId = s.Id AND l.TenantId = @TenantId
    JOIN dbo.Branches b ON b.Id = s.BranchId AND b.TenantId = @TenantId
    JOIN dbo.InsuranceCards c ON c.Id = s.CardId AND c.TenantId = @TenantId
    JOIN dbo.Patients pt ON pt.Id = c.PatientId AND pt.TenantId = @TenantId
    JOIN dbo.Items it ON it.Id = l.ItemId AND it.TenantId = @TenantId
    LEFT JOIN dbo.Drugs d ON d.Id = it.DrugId
    LEFT JOIN dbo.Prescriptions rx ON rx.Id = s.PrescriptionId AND rx.TenantId = @TenantId
    LEFT JOIN dbo.Prescribers pr ON pr.Id = rx.PrescriberId AND pr.TenantId = @TenantId
    LEFT JOIN dbo.PreApprovals pa ON pa.Id = s.PreApprovalId AND pa.TenantId = @TenantId
    WHERE s.TenantId = @TenantId AND s.ClaimBatchId = @BatchId
    ORDER BY s.SoldAtUtc, s.SaleId, l.SaleLineNumber;
END
GO
-- #endregion

-- #region usp_Report_InsuranceClaims : INS-09 per insurer and status, sales between two Cairo dates
CREATE OR ALTER PROCEDURE dbo.usp_Report_InsuranceClaims
    @TenantId INT, @From DATE, @To DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.InsurerId, i.Name AS InsurerName, s.Status, COUNT(*) AS SaleCount, SUM(s.InsurerShare) AS InsurerShare,
           SUM(s.PaidAmount) AS PaidAmount, SUM(s.RejectedAmount) AS RejectedAmount,
           SUM(CASE WHEN s.Status = 2 THEN s.ClaimAmount ELSE 0 END) AS Outstanding
    FROM dbo.InsuranceSales s
    JOIN dbo.Insurers i ON i.Id = s.InsurerId AND i.TenantId = @TenantId
    WHERE s.TenantId = @TenantId
      AND CAST(s.SoldAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE) BETWEEN @From AND @To
    GROUP BY s.InsurerId, i.Name, s.Status
    ORDER BY i.Name, s.Status;
END
GO
-- #endregion

-- #region usp_Report_InsuranceRejections : INS-09 rejected amounts by insurer and reason
CREATE OR ALTER PROCEDURE dbo.usp_Report_InsuranceRejections
    @TenantId INT, @From DATE, @To DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.InsurerId, i.Name AS InsurerName, s.RejectionReason AS Reason, COUNT(*) AS SaleCount,
           SUM(s.RejectedAmount) AS RejectedAmount
    FROM dbo.InsuranceSales s
    JOIN dbo.Insurers i ON i.Id = s.InsurerId AND i.TenantId = @TenantId
    WHERE s.TenantId = @TenantId AND s.RejectedAmount > 0 AND s.RejectionReason IS NOT NULL
      AND CAST(s.SoldAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE) BETWEEN @From AND @To
    GROUP BY s.InsurerId, i.Name, s.RejectionReason;
END
GO
-- #endregion

-- #region usp_Report_InsuranceAgeing : INS-09 claimed amounts still unanswered, by days since the batch was submitted
CREATE OR ALTER PROCEDURE dbo.usp_Report_InsuranceAgeing
    @TenantId INT, @Today DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT x.InsurerId, x.InsurerName,
           SUM(CASE WHEN x.Age <= 30 THEN x.Amount ELSE 0 END) AS Days0To30,
           SUM(CASE WHEN x.Age BETWEEN 31 AND 60 THEN x.Amount ELSE 0 END) AS Days31To60,
           SUM(CASE WHEN x.Age BETWEEN 61 AND 90 THEN x.Amount ELSE 0 END) AS Days61To90,
           SUM(CASE WHEN x.Age > 90 THEN x.Amount ELSE 0 END) AS Over90
    FROM (
        SELECT s.InsurerId, i.Name AS InsurerName, s.ClaimAmount AS Amount,
               DATEDIFF(DAY, CAST(b.SubmittedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE), @Today) AS Age
        FROM dbo.InsuranceSales s
        JOIN dbo.ClaimBatches b ON b.Id = s.ClaimBatchId AND b.TenantId = @TenantId
        JOIN dbo.Insurers i ON i.Id = s.InsurerId AND i.TenantId = @TenantId
        WHERE s.TenantId = @TenantId AND s.Status = 2 AND b.SubmittedAtUtc IS NOT NULL
    ) x
    GROUP BY x.InsurerId, x.InsurerName
    ORDER BY x.InsurerName;
END
GO
-- #endregion
