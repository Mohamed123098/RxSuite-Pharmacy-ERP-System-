/* Customers and loyalty procedures (BRD 8.11): profile, consents and conditions, purchase history,
   points programme and points ledger, credit accounts, refill reminders, the message queue,
   campaigns and data subject requests. Cairo dates use AT TIME ZONE 'Egypt Standard Time'.
   Procedures marked "every tenant" are called by background jobs and take the tenant from the row. */

-- ============================================================================================
-- Profile, consents, conditions (CRM-01, CRM-02)
-- ============================================================================================

-- #region usp_Customer_GetIdByMobile : CRM-01 who already has this mobile
CREATE OR ALTER PROCEDURE dbo.usp_Customer_GetIdByMobile
    @TenantId INT, @Mobile NVARCHAR(20)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id FROM dbo.Patients WHERE TenantId = @TenantId AND Mobile = @Mobile;
END
GO
-- #endregion

-- #region usp_Customer_UpdateProfile
CREATE OR ALTER PROCEDURE dbo.usp_Customer_UpdateProfile
    @TenantId INT, @PatientId INT, @FullName NVARCHAR(150), @Mobile NVARCHAR(20) = NULL, @Gender TINYINT,
    @BirthDate DATE = NULL, @NationalId NVARCHAR(14) = NULL, @Address NVARCHAR(300) = NULL, @Notes NVARCHAR(500) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.Patients
    SET FullName = @FullName, Mobile = @Mobile, Gender = @Gender, BirthDate = @BirthDate, NationalId = @NationalId,
        Address = @Address, Notes = @Notes
    WHERE TenantId = @TenantId AND Id = @PatientId AND IsAnonymised = 0;
END
GO
-- #endregion

-- #region usp_PatientConsent_Insert : CRM-02 one decision, appended to the history
CREATE OR ALTER PROCEDURE dbo.usp_PatientConsent_Insert
    @TenantId INT, @PatientId INT, @Type TINYINT, @Granted BIT, @Channel TINYINT, @RecordedAtUtc DATETIME2(0), @RecordedBy INT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.PatientConsents (TenantId, PatientId, Type, Granted, Channel, RecordedAtUtc, RecordedBy)
    SELECT @TenantId, p.Id, @Type, @Granted, @Channel, @RecordedAtUtc, @RecordedBy
    FROM dbo.Patients p
    WHERE p.TenantId = @TenantId AND p.Id = @PatientId;
END
GO
-- #endregion

-- #region usp_PatientConsent_GetHistory : every decision, newest first
CREATE OR ALTER PROCEDURE dbo.usp_PatientConsent_GetHistory
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Type, Granted, Channel, RecordedAtUtc, RecordedBy
    FROM dbo.PatientConsents
    WHERE TenantId = @TenantId AND PatientId = @PatientId
    ORDER BY Id DESC;
END
GO
-- #endregion

-- #region usp_PatientCondition_Save : replaces the customer's list of conditions
/* @ConditionsJson: [{ "ConditionCode", "Note" }] */
CREATE OR ALTER PROCEDURE dbo.usp_PatientCondition_Save
    @TenantId INT, @PatientId INT, @ConditionsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Patients WHERE TenantId = @TenantId AND Id = @PatientId)
        THROW 50050, 'The customer does not exist.', 1;

    DELETE FROM dbo.PatientConditions WHERE TenantId = @TenantId AND PatientId = @PatientId;

    INSERT INTO dbo.PatientConditions (PatientId, TenantId, ConditionCode, Note)
    SELECT @PatientId, @TenantId, j.ConditionCode, j.Note
    FROM OPENJSON(@ConditionsJson) WITH (ConditionCode NVARCHAR(50), Note NVARCHAR(200)) j;
END
GO
-- #endregion

-- #region usp_Customer_SetCreditLimit : CRM-06 opens, changes or closes (NULL) the account
CREATE OR ALTER PROCEDURE dbo.usp_Customer_SetCreditLimit
    @TenantId INT, @PatientId INT, @CreditLimit DECIMAL(18,2) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.Patients SET CreditLimit = @CreditLimit WHERE TenantId = @TenantId AND Id = @PatientId AND IsAnonymised = 0;
END
GO
-- #endregion

-- #region usp_Customer_Find : US-CRM-1 by mobile, name or national ID, with points and account balance
CREATE OR ALTER PROCEDURE dbo.usp_Customer_Find
    @TenantId INT, @Term NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (30) p.Id, p.FullName, p.Mobile, p.Gender, p.BirthDate,
           ISNULL((SELECT SUM(e.RemainingPoints) FROM dbo.LoyaltyEntries e
                   WHERE e.TenantId = @TenantId AND e.PatientId = p.Id AND e.RemainingPoints > 0), 0) AS PointsBalance,
           ISNULL((SELECT SUM(c.Amount) FROM dbo.CreditEntries c WHERE c.TenantId = @TenantId AND c.PatientId = p.Id), 0) AS CreditBalance,
           (SELECT MAX(s.SoldAtUtc) FROM dbo.Sales s WHERE s.TenantId = @TenantId AND s.PatientId = p.Id) AS LastVisitUtc
    FROM dbo.Patients p
    WHERE p.TenantId = @TenantId AND p.IsAnonymised = 0
      AND (p.Mobile LIKE N'%' + @Term + N'%' OR p.FullName LIKE N'%' + @Term + N'%' OR p.NationalId = @Term)
    ORDER BY CASE WHEN p.Mobile = @Term THEN 0 ELSE 1 END, p.FullName;
END
GO
-- #endregion

-- #region usp_Customer_GetPurchaseHistory : CRM-03 every branch, newest first, optional Cairo date range
CREATE OR ALTER PROCEDURE dbo.usp_Customer_GetPurchaseHistory
    @TenantId INT, @PatientId INT, @From DATE = NULL, @To DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1000) s.Id AS SaleId, s.SoldAtUtc, b.NameEn AS BranchName, l.ItemId, l.ItemName, l.UnitType, l.Quantity,
           l.ReturnedQuantity, l.LineTotal
    FROM dbo.Sales s
    JOIN dbo.SaleLines l ON l.SaleId = s.Id AND l.TenantId = @TenantId
    JOIN dbo.Branches b ON b.Id = s.BranchId AND b.TenantId = @TenantId
    WHERE s.TenantId = @TenantId AND s.PatientId = @PatientId
      AND (@From IS NULL OR CAST(s.SoldAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE) >= @From)
      AND (@To IS NULL OR CAST(s.SoldAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE) <= @To)
    ORDER BY s.SoldAtUtc DESC, l.LineNumber;
END
GO
-- #endregion

-- ============================================================================================
-- Data subject requests (CRM-08, BR-CRM-3)
-- ============================================================================================

-- #region usp_Customer_HasOpenInsuranceClaims : sales of the customer's cards the insurer has not settled
CREATE OR ALTER PROCEDURE dbo.usp_Customer_HasOpenInsuranceClaims
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(CASE WHEN EXISTS (
        SELECT 1 FROM dbo.InsuranceSales s
        JOIN dbo.InsuranceCards c ON c.Id = s.CardId AND c.TenantId = @TenantId
        WHERE s.TenantId = @TenantId AND c.PatientId = @PatientId
          AND ((s.Status = 1 AND s.ClaimAmount > 0) OR s.Status = 2)) THEN 1 ELSE 0 END AS BIT);
END
GO
-- #endregion

-- #region usp_Customer_GetDocumentKeys : stored documents that anonymisation deletes (insurance card images)
CREATE OR ALTER PROCEDURE dbo.usp_Customer_GetDocumentKeys
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ImageKey FROM dbo.InsuranceCards WHERE TenantId = @TenantId AND PatientId = @PatientId AND ImageKey IS NOT NULL;
END
GO
-- #endregion

-- #region usp_Customer_Anonymise : BR-CRM-3 personal and health data removed; sales, prescriptions and register stay
/* @ConsentsJson: [{ "Type", "Granted", "Channel", "RecordedBy" }] the withdrawals, recorded at @AnonymisedAtUtc */
CREATE OR ALTER PROCEDURE dbo.usp_Customer_Anonymise
    @TenantId INT, @PatientId INT, @FullName NVARCHAR(150), @AnonymisedAtUtc DATETIME2(0), @ConsentsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.Patients
    SET FullName = @FullName, NationalId = NULL, Mobile = NULL, BirthDate = NULL, Gender = 0, Address = NULL, Notes = NULL,
        CreditLimit = NULL, IsAnonymised = 1, AnonymisedAtUtc = @AnonymisedAtUtc
    WHERE TenantId = @TenantId AND Id = @PatientId AND IsAnonymised = 0;

    IF @@ROWCOUNT = 0 THROW 50051, 'The customer does not exist or is already anonymised.', 1;

    DELETE FROM dbo.PatientAllergies WHERE TenantId = @TenantId AND PatientId = @PatientId;
    DELETE FROM dbo.PatientConditions WHERE TenantId = @TenantId AND PatientId = @PatientId;

    INSERT INTO dbo.PatientConsents (TenantId, PatientId, Type, Granted, Channel, RecordedAtUtc, RecordedBy)
    SELECT @TenantId, @PatientId, j.Type, j.Granted, j.Channel, @AnonymisedAtUtc, j.RecordedBy
    FROM OPENJSON(@ConsentsJson) WITH (Type TINYINT, Granted BIT, Channel TINYINT, RecordedBy INT) j;

    -- Insurance cards: the member number and the image are personal; claims are settled (checked before).
    UPDATE dbo.InsuranceCards
    SET MemberId = N'ANON-' + CAST(Id AS NVARCHAR(20)), PrincipalMemberId = NULL, Relationship = NULL, ImageKey = NULL, IsActive = 0
    WHERE TenantId = @TenantId AND PatientId = @PatientId;

    -- Points are forfeited; reminders and queued messages are stopped.
    INSERT INTO dbo.LoyaltyEntries (TenantId, PatientId, Type, Points, Note, CreatedAtUtc)
    SELECT @TenantId, @PatientId, 5, -SUM(RemainingPoints), N'Anonymised on request', @AnonymisedAtUtc
    FROM dbo.LoyaltyEntries
    WHERE TenantId = @TenantId AND PatientId = @PatientId AND RemainingPoints > 0
    HAVING SUM(RemainingPoints) > 0;

    UPDATE dbo.LoyaltyEntries SET RemainingPoints = 0
    WHERE TenantId = @TenantId AND PatientId = @PatientId AND RemainingPoints > 0;

    UPDATE dbo.RefillReminders SET Status = 4, Note = N'Customer anonymised'
    WHERE TenantId = @TenantId AND PatientId = @PatientId AND Status = 1;

    UPDATE dbo.OutboundMessages SET Status = 4, Mobile = N'', Body = N''
    WHERE TenantId = @TenantId AND PatientId = @PatientId;
END
GO
-- #endregion

-- ============================================================================================
-- Loyalty (CRM-04)
-- ============================================================================================

-- #region usp_LoyaltyProgram_Get : result sets 1 the programme (none = not set up), 2 tiers, 3 excluded items
CREATE OR ALTER PROCEDURE dbo.usp_LoyaltyProgram_Get
    @TenantId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TenantId, IsEnabled, PointsPerEgp, PrescriptionMultiplier, OverTheCounterMultiplier, ControlledMultiplier, PointValue,
           MinRedeemPoints, ExpiryMonths
    FROM dbo.LoyaltyPrograms WHERE TenantId = @TenantId;

    SELECT Name, MinPointsPerYear, EarnMultiplier FROM dbo.LoyaltyTiers WHERE TenantId = @TenantId ORDER BY MinPointsPerYear;

    SELECT ItemId FROM dbo.LoyaltyExcludedItems WHERE TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_LoyaltyProgram_Save : settings, tiers and excluded items in one go
/* @TiersJson: [{ "Name", "MinPointsPerYear", "EarnMultiplier" }]   @ExcludedItemsJson: [itemId, ...] */
CREATE OR ALTER PROCEDURE dbo.usp_LoyaltyProgram_Save
    @TenantId INT, @IsEnabled BIT, @PointsPerEgp DECIMAL(9,4), @PrescriptionMultiplier DECIMAL(5,2),
    @OverTheCounterMultiplier DECIMAL(5,2), @ControlledMultiplier DECIMAL(5,2), @PointValue DECIMAL(9,4), @MinRedeemPoints INT,
    @ExpiryMonths INT, @TiersJson NVARCHAR(MAX), @ExcludedItemsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    MERGE dbo.LoyaltyPrograms AS t
    USING (SELECT @TenantId AS TenantId) AS s ON t.TenantId = s.TenantId
    WHEN MATCHED THEN UPDATE SET IsEnabled = @IsEnabled, PointsPerEgp = @PointsPerEgp, PrescriptionMultiplier = @PrescriptionMultiplier,
        OverTheCounterMultiplier = @OverTheCounterMultiplier, ControlledMultiplier = @ControlledMultiplier, PointValue = @PointValue,
        MinRedeemPoints = @MinRedeemPoints, ExpiryMonths = @ExpiryMonths
    WHEN NOT MATCHED THEN INSERT (TenantId, IsEnabled, PointsPerEgp, PrescriptionMultiplier, OverTheCounterMultiplier, ControlledMultiplier,
                                  PointValue, MinRedeemPoints, ExpiryMonths)
        VALUES (@TenantId, @IsEnabled, @PointsPerEgp, @PrescriptionMultiplier, @OverTheCounterMultiplier, @ControlledMultiplier,
                @PointValue, @MinRedeemPoints, @ExpiryMonths);

    DELETE FROM dbo.LoyaltyTiers WHERE TenantId = @TenantId;
    INSERT INTO dbo.LoyaltyTiers (TenantId, Name, MinPointsPerYear, EarnMultiplier)
    SELECT @TenantId, j.Name, j.MinPointsPerYear, j.EarnMultiplier
    FROM OPENJSON(@TiersJson) WITH (Name NVARCHAR(50), MinPointsPerYear INT, EarnMultiplier DECIMAL(5,2)) j;

    DELETE FROM dbo.LoyaltyExcludedItems WHERE TenantId = @TenantId;
    INSERT INTO dbo.LoyaltyExcludedItems (TenantId, ItemId)
    SELECT DISTINCT @TenantId, i.Id
    FROM OPENJSON(@ExcludedItemsJson) j
    JOIN dbo.Items i ON i.Id = CAST(j.[value] AS INT) AND i.TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_LoyaltyAccount_Get : result sets 1 points earned since the date (tier), 2 the open lots
CREATE OR ALTER PROCEDURE dbo.usp_LoyaltyAccount_Get
    @TenantId INT, @PatientId INT, @YearAgoUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(SUM(Points), 0)
    FROM dbo.LoyaltyEntries
    WHERE TenantId = @TenantId AND PatientId = @PatientId AND Type = 1 AND CreatedAtUtc >= @YearAgoUtc;

    SELECT Id AS EntryId, SaleId, RemainingPoints, ExpiresOn
    FROM dbo.LoyaltyEntries
    WHERE TenantId = @TenantId AND PatientId = @PatientId AND RemainingPoints > 0
    ORDER BY Id;
END
GO
-- #endregion

-- #region usp_LoyaltyEntry_Insert : one change of the balance; returns the Id (a positive entry is a new lot)
CREATE OR ALTER PROCEDURE dbo.usp_LoyaltyEntry_Insert
    @TenantId INT, @PatientId INT, @Type TINYINT, @Points INT, @SaleId BIGINT = NULL, @SaleReturnId BIGINT = NULL,
    @ExpiresOn DATE = NULL, @RemainingPoints INT = NULL, @Note NVARCHAR(300) = NULL, @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.LoyaltyEntries (TenantId, PatientId, Type, Points, SaleId, SaleReturnId, ExpiresOn, RemainingPoints, Note, CreatedAtUtc)
    VALUES (@TenantId, @PatientId, @Type, @Points, @SaleId, @SaleReturnId, @ExpiresOn, @RemainingPoints, @Note, @CreatedAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS BIGINT);
END
GO
-- #endregion

-- #region usp_LoyaltyLots_Update : what is left of lots that were used
/* @LotsJson: [{ "EntryId", "RemainingPoints" }] */
CREATE OR ALTER PROCEDURE dbo.usp_LoyaltyLots_Update
    @TenantId INT, @PatientId INT, @LotsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE e SET RemainingPoints = j.RemainingPoints
    FROM dbo.LoyaltyEntries e
    JOIN OPENJSON(@LotsJson) WITH (EntryId BIGINT, RemainingPoints INT) j ON j.EntryId = e.Id
    WHERE e.TenantId = @TenantId AND e.PatientId = @PatientId AND j.RemainingPoints <= e.RemainingPoints;
END
GO
-- #endregion

-- #region usp_LoyaltyEntry_GetByPatient : the points history, newest first
CREATE OR ALTER PROCEDURE dbo.usp_LoyaltyEntry_GetByPatient
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (500) Id, Type, Points, SaleId, SaleReturnId, ExpiresOn, RemainingPoints, Note, CreatedAtUtc
    FROM dbo.LoyaltyEntries
    WHERE TenantId = @TenantId AND PatientId = @PatientId
    ORDER BY Id DESC;
END
GO
-- #endregion

-- #region usp_LoyaltyEntry_GetSalePoints : points a sale earned and how many returns have not taken back
CREATE OR ALTER PROCEDURE dbo.usp_LoyaltyEntry_GetSalePoints
    @TenantId INT, @SaleId BIGINT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(SUM(CASE WHEN Type = 1 THEN Points ELSE 0 END), 0) AS Earned,
           ISNULL(SUM(CASE WHEN Type = 1 THEN Points WHEN Type = 4 THEN Points ELSE 0 END), 0) AS NotYetReversed
    FROM dbo.LoyaltyEntries
    WHERE TenantId = @TenantId AND SaleId = @SaleId;
END
GO
-- #endregion

-- #region usp_Loyalty_ExpirePoints : every tenant, nightly; one Expire entry per customer; returns the points expired
CREATE OR ALTER PROCEDURE dbo.usp_Loyalty_ExpirePoints
    @Today DATE, @NowUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, PatientId, RemainingPoints
    INTO #Expired
    FROM dbo.LoyaltyEntries WITH (UPDLOCK)
    WHERE RemainingPoints > 0 AND ExpiresOn < @Today;

    INSERT INTO dbo.LoyaltyEntries (TenantId, PatientId, Type, Points, Note, CreatedAtUtc)
    SELECT TenantId, PatientId, 3, -SUM(RemainingPoints), N'Expired', @NowUtc
    FROM #Expired
    GROUP BY TenantId, PatientId;

    UPDATE e SET RemainingPoints = 0
    FROM dbo.LoyaltyEntries e JOIN #Expired x ON x.Id = e.Id;

    SELECT ISNULL(SUM(RemainingPoints), 0) FROM #Expired;
END
GO
-- #endregion

-- ============================================================================================
-- Credit accounts (CRM-06)
-- ============================================================================================

-- #region usp_CreditEntry_GetBalance : what the customer owes (negative: credit in their favour)
CREATE OR ALTER PROCEDURE dbo.usp_CreditEntry_GetBalance
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(SUM(Amount), 0) FROM dbo.CreditEntries WITH (UPDLOCK) WHERE TenantId = @TenantId AND PatientId = @PatientId;
END
GO
-- #endregion

-- #region usp_CreditEntry_Insert : one statement line
CREATE OR ALTER PROCEDURE dbo.usp_CreditEntry_Insert
    @TenantId INT, @UserId INT, @PatientId INT, @BranchId INT = NULL, @Type TINYINT, @Amount DECIMAL(18,2), @SaleId BIGINT = NULL,
    @SaleReturnId BIGINT = NULL, @Method TINYINT = NULL, @Reference NVARCHAR(100) = NULL, @Note NVARCHAR(300) = NULL,
    @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Patients WHERE TenantId = @TenantId AND Id = @PatientId)
        THROW 50052, 'The customer does not exist.', 1;

    INSERT INTO dbo.CreditEntries (TenantId, PatientId, BranchId, Type, Amount, SaleId, SaleReturnId, Method, Reference, Note, CreatedBy,
                                   CreatedAtUtc)
    VALUES (@TenantId, @PatientId, @BranchId, @Type, @Amount, @SaleId, @SaleReturnId, @Method, @Reference, @Note, @UserId, @CreatedAtUtc);
END
GO
-- #endregion

-- #region usp_CreditEntry_GetStatement : result sets 1 the balance before @From, 2 the lines of the period (Cairo dates)
CREATE OR ALTER PROCEDURE dbo.usp_CreditEntry_GetStatement
    @TenantId INT, @PatientId INT, @From DATE, @To DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(SUM(Amount), 0)
    FROM dbo.CreditEntries
    WHERE TenantId = @TenantId AND PatientId = @PatientId
      AND CAST(CreatedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE) < @From;

    SELECT c.Id, c.CreatedAtUtc, c.Type, c.Amount, c.SaleId, c.SaleReturnId, c.Method, c.Reference, c.Note,
           ISNULL(b.NameEn, N'') AS BranchName
    FROM dbo.CreditEntries c
    LEFT JOIN dbo.Branches b ON b.Id = c.BranchId AND b.TenantId = @TenantId
    WHERE c.TenantId = @TenantId AND c.PatientId = @PatientId
      AND CAST(c.CreatedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE) BETWEEN @From AND @To
    ORDER BY c.Id;
END
GO
-- #endregion

-- #region usp_CreditEntry_GetBalances : customers with a balance, largest first
CREATE OR ALTER PROCEDURE dbo.usp_CreditEntry_GetBalances
    @TenantId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT p.Id AS PatientId, p.FullName, p.Mobile, p.CreditLimit, x.Balance, x.LastPaymentUtc
    FROM (
        SELECT PatientId, SUM(Amount) AS Balance, MAX(CASE WHEN Type = 2 THEN CreatedAtUtc END) AS LastPaymentUtc
        FROM dbo.CreditEntries
        WHERE TenantId = @TenantId
        GROUP BY PatientId
        HAVING SUM(Amount) <> 0
    ) x
    JOIN dbo.Patients p ON p.Id = x.PatientId AND p.TenantId = @TenantId
    ORDER BY x.Balance DESC;
END
GO
-- #endregion

-- ============================================================================================
-- Refill reminders (CRM-05)
-- ============================================================================================

-- #region usp_RefillReminder_Insert : returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_RefillReminder_Insert
    @TenantId INT, @PatientId INT, @ItemId INT, @BranchId INT, @SaleId BIGINT = NULL, @DispensedOn DATE, @DaysOfSupply INT,
    @RunsOutOn DATE, @DueOn DATE, @Status TINYINT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.RefillReminders (TenantId, PatientId, ItemId, BranchId, SaleId, DispensedOn, DaysOfSupply, RunsOutOn, DueOn, Status)
    SELECT @TenantId, p.Id, @ItemId, @BranchId, @SaleId, @DispensedOn, @DaysOfSupply, @RunsOutOn, @DueOn, @Status
    FROM dbo.Patients p WHERE p.TenantId = @TenantId AND p.Id = @PatientId;

    SELECT CAST(SCOPE_IDENTITY() AS BIGINT);
END
GO
-- #endregion

-- #region usp_RefillReminder_UpdateMany : status, message and note (the tenant comes from each row; used by the job)
/* @RemindersJson: [{ "Id", "TenantId", "Status", "MessageId", "Note" }] */
CREATE OR ALTER PROCEDURE dbo.usp_RefillReminder_UpdateMany
    @RemindersJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE r SET Status = j.Status, MessageId = j.MessageId, Note = j.Note
    FROM dbo.RefillReminders r
    JOIN OPENJSON(@RemindersJson) WITH (Id BIGINT, TenantId INT, Status TINYINT, MessageId BIGINT, Note NVARCHAR(200)) j
      ON j.Id = r.Id AND j.TenantId = r.TenantId;
END
GO
-- #endregion

-- #region usp_RefillReminder_GetScheduled : the customer's waiting reminders for some items
CREATE OR ALTER PROCEDURE dbo.usp_RefillReminder_GetScheduled
    @TenantId INT, @PatientId INT, @ItemIdsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, PatientId, ItemId, BranchId, SaleId, DispensedOn, DaysOfSupply, RunsOutOn, DueOn, Status, MessageId, Note
    FROM dbo.RefillReminders
    WHERE TenantId = @TenantId AND PatientId = @PatientId AND Status = 1
      AND ItemId IN (SELECT CAST(j.[value] AS INT) FROM OPENJSON(@ItemIdsJson) j);
END
GO
-- #endregion

-- #region usp_RefillReminder_GetList : the reminders screen, by due date
CREATE OR ALTER PROCEDURE dbo.usp_RefillReminder_GetList
    @TenantId INT, @From DATE, @To DATE, @Status TINYINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1000) r.Id, r.PatientId, p.FullName AS PatientName, i.NameEn AS ItemName, b.NameEn AS BranchName, r.DispensedOn,
           r.DaysOfSupply, r.RunsOutOn, r.DueOn, r.Status, r.Note
    FROM dbo.RefillReminders r
    JOIN dbo.Patients p ON p.Id = r.PatientId AND p.TenantId = @TenantId
    JOIN dbo.Items i ON i.Id = r.ItemId AND i.TenantId = @TenantId
    JOIN dbo.Branches b ON b.Id = r.BranchId AND b.TenantId = @TenantId
    WHERE r.TenantId = @TenantId AND r.DueOn BETWEEN @From AND @To AND (@Status IS NULL OR r.Status = @Status)
    ORDER BY r.DueOn, p.FullName;
END
GO
-- #endregion

-- #region usp_RefillReminder_GetDue : every tenant; result sets 1 due reminders, 2 the customer details of each
CREATE OR ALTER PROCEDURE dbo.usp_RefillReminder_GetDue
    @Today DATE, @Max INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) r.Id, r.TenantId, r.PatientId, r.ItemId, r.BranchId, r.SaleId, r.DispensedOn, r.DaysOfSupply, r.RunsOutOn,
           r.DueOn, r.Status, r.MessageId, r.Note
    INTO #Due
    FROM dbo.RefillReminders r WITH (UPDLOCK, READPAST)
    WHERE r.Status = 1 AND r.DueOn <= @Today
    ORDER BY r.DueOn, r.Id;

    SELECT * FROM #Due ORDER BY DueOn, Id;

    SELECT d.Id AS ReminderId, p.FullName AS PatientName, p.Mobile, p.IsAnonymised, ISNULL(NULLIF(i.NameAr, N''), i.NameEn) AS ItemName,
           CAST(ISNULL((SELECT TOP (1) c.Granted FROM dbo.PatientConsents c
                        WHERE c.TenantId = d.TenantId AND c.PatientId = d.PatientId AND c.Type = 3
                        ORDER BY c.Id DESC), 0) AS BIT) AS HasConsent
    FROM #Due d
    JOIN dbo.Patients p ON p.Id = d.PatientId AND p.TenantId = d.TenantId
    JOIN dbo.Items i ON i.Id = d.ItemId AND i.TenantId = d.TenantId;
END
GO
-- #endregion

-- ============================================================================================
-- The message queue
-- ============================================================================================

-- #region usp_OutboundMessage_InsertMany : queues messages; returns each message's Id with its position in the list
/* @MessagesJson: [{ "Ordinal", "TenantId", "PatientId", "Channel", "Mobile", "Body", "Purpose", "ReferenceId", "TemplateParametersJson" }] */
CREATE OR ALTER PROCEDURE dbo.usp_OutboundMessage_InsertMany
    @MessagesJson NVARCHAR(MAX), @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    -- MERGE (never matching) is the T-SQL way to OUTPUT a column of the source next to the new Id.
    MERGE dbo.OutboundMessages AS t
    USING (SELECT * FROM OPENJSON(@MessagesJson)
           WITH (Ordinal INT, TenantId INT, PatientId INT, Channel TINYINT, Mobile NVARCHAR(20), Body NVARCHAR(1000), Purpose TINYINT,
                 ReferenceId BIGINT, TemplateParametersJson NVARCHAR(2000))) AS s
    ON 1 = 0
    WHEN NOT MATCHED THEN
        INSERT (TenantId, PatientId, Channel, Mobile, Body, Purpose, ReferenceId, Status, CreatedAtUtc, TemplateParametersJson)
        VALUES (s.TenantId, s.PatientId, s.Channel, s.Mobile, s.Body, s.Purpose, s.ReferenceId, 1, @CreatedAtUtc, s.TemplateParametersJson)
    OUTPUT s.Ordinal, inserted.Id;
END
GO
-- #endregion

-- #region usp_OutboundMessage_GetQueued : every tenant; the oldest queued messages that are due (only to staff when @StaffOnly = 1)
CREATE OR ALTER PROCEDURE dbo.usp_OutboundMessage_GetQueued
    @Max INT, @StaffOnly BIT = 0, @NowUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) Id, TenantId, PatientId, Channel, Mobile, Body, Purpose, ReferenceId, Status, Attempts, LastError,
           ProviderMessageId, CreatedAtUtc, SentAtUtc, DeliveredAtUtc, ReadAtUtc, NextAttemptAtUtc, TemplateParametersJson
    FROM dbo.OutboundMessages WITH (UPDLOCK, READPAST)
    WHERE Status = 1 AND (@StaffOnly = 0 OR Purpose IN (4, 5)) AND (NextAttemptAtUtc IS NULL OR NextAttemptAtUtc <= @NowUtc)
    ORDER BY Id;
END
GO
-- #endregion

-- #region usp_OutboundMessage_Update : the result of one sending attempt (the channel changes on an SMS fallback, INT-03)
CREATE OR ALTER PROCEDURE dbo.usp_OutboundMessage_Update
    @TenantId INT, @MessageId BIGINT, @Status TINYINT, @Attempts INT, @LastError NVARCHAR(300) = NULL,
    @ProviderMessageId NVARCHAR(100) = NULL, @SentAtUtc DATETIME2(0) = NULL, @Channel TINYINT, @NextAttemptAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.OutboundMessages
    SET Status = @Status, Attempts = @Attempts, LastError = @LastError, ProviderMessageId = @ProviderMessageId, SentAtUtc = @SentAtUtc,
        Channel = @Channel, NextAttemptAtUtc = @NextAttemptAtUtc
    WHERE TenantId = @TenantId AND Id = @MessageId AND Status = 1;   -- a message cancelled meanwhile stays cancelled
END
GO
-- #endregion

-- #region usp_OutboundMessage_GetByProviderId : every tenant; the message a provider's status callback names (BR-INT-1)
CREATE OR ALTER PROCEDURE dbo.usp_OutboundMessage_GetByProviderId
    @ProviderMessageId NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1) Id, TenantId, PatientId, Channel, Mobile, Body, Purpose, ReferenceId, Status, Attempts, LastError,
           ProviderMessageId, CreatedAtUtc, SentAtUtc, DeliveredAtUtc, ReadAtUtc, NextAttemptAtUtc, TemplateParametersJson
    FROM dbo.OutboundMessages WITH (UPDLOCK)
    WHERE ProviderMessageId = @ProviderMessageId;
END
GO
-- #endregion

-- #region usp_OutboundMessage_ApplyProviderStatus : delivered / read, or failed (back to the queue as SMS, INT-03)
CREATE OR ALTER PROCEDURE dbo.usp_OutboundMessage_ApplyProviderStatus
    @TenantId INT, @MessageId BIGINT, @Status TINYINT, @Channel TINYINT, @Attempts INT, @LastError NVARCHAR(300) = NULL,
    @ProviderMessageId NVARCHAR(100) = NULL, @SentAtUtc DATETIME2(0) = NULL, @DeliveredAtUtc DATETIME2(0) = NULL,
    @ReadAtUtc DATETIME2(0) = NULL, @NextAttemptAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.OutboundMessages
    SET Status = @Status, Channel = @Channel, Attempts = @Attempts, LastError = @LastError, ProviderMessageId = @ProviderMessageId,
        SentAtUtc = @SentAtUtc, DeliveredAtUtc = @DeliveredAtUtc, ReadAtUtc = @ReadAtUtc, NextAttemptAtUtc = @NextAttemptAtUtc
    WHERE TenantId = @TenantId AND Id = @MessageId AND Status IN (2, 5, 6);   -- only what the provider had accepted
END
GO
-- #endregion

-- ============================================================================================
-- Campaigns (CRM-07, BR-CRM-1)
-- ============================================================================================

-- #region usp_Campaign_Insert : returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_Campaign_Insert
    @TenantId INT, @Name NVARCHAR(150), @Channel TINYINT, @Body NVARCHAR(1000), @ConditionCode NVARCHAR(50) = NULL,
    @InactiveDays INT = NULL, @BranchId INT = NULL, @TierName NVARCHAR(50) = NULL, @Status TINYINT, @CreatedBy INT,
    @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.Campaigns (TenantId, Name, Channel, Body, ConditionCode, InactiveDays, BranchId, TierName, Status, CreatedBy, CreatedAtUtc)
    VALUES (@TenantId, @Name, @Channel, @Body, @ConditionCode, @InactiveDays, @BranchId, @TierName, @Status, @CreatedBy, @CreatedAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_Campaign_GetById
CREATE OR ALTER PROCEDURE dbo.usp_Campaign_GetById
    @TenantId INT, @CampaignId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, Name, Channel, Body, ConditionCode, InactiveDays, BranchId, TierName, Status, MatchedCount, RecipientCount,
           CreatedBy, CreatedAtUtc, SentAtUtc
    FROM dbo.Campaigns WHERE TenantId = @TenantId AND Id = @CampaignId;
END
GO
-- #endregion

-- #region usp_Campaign_Update : sent, with its counts
CREATE OR ALTER PROCEDURE dbo.usp_Campaign_Update
    @TenantId INT, @CampaignId INT, @Status TINYINT, @MatchedCount INT, @RecipientCount INT, @SentAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.Campaigns SET Status = @Status, MatchedCount = @MatchedCount, RecipientCount = @RecipientCount, SentAtUtc = @SentAtUtc
    WHERE TenantId = @TenantId AND Id = @CampaignId AND Status = 1;
    IF @@ROWCOUNT = 0 THROW 50053, 'The campaign does not exist or was already sent.', 1;
END
GO
-- #endregion

-- #region usp_Campaign_GetList : newest first, with how many messages actually left
CREATE OR ALTER PROCEDURE dbo.usp_Campaign_GetList
    @TenantId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (200) c.Id, c.Name, c.Channel, c.Status, c.ConditionCode, c.InactiveDays, c.BranchId, c.TierName, c.MatchedCount,
           c.RecipientCount, c.CreatedAtUtc, c.SentAtUtc,
           (SELECT COUNT(*) FROM dbo.OutboundMessages m
            WHERE m.TenantId = @TenantId AND m.Purpose = 2 AND m.ReferenceId = c.Id AND m.Status IN (2, 5, 6)) AS MessagesSent
    FROM dbo.Campaigns c
    WHERE c.TenantId = @TenantId
    ORDER BY c.Id DESC;
END
GO
-- #endregion

-- #region usp_Campaign_GetAudience : CRM-07 customers a segment matches, with their marketing consent (never anonymised)
CREATE OR ALTER PROCEDURE dbo.usp_Campaign_GetAudience
    @TenantId INT, @ConditionCode NVARCHAR(50) = NULL, @InactiveDays INT = NULL, @BranchId INT = NULL, @TierName NVARCHAR(50) = NULL,
    @NowUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    -- A tier is a band of yearly points: from its threshold up to the next tier's.
    DECLARE @TierMin INT = NULL, @TierMax INT = NULL;
    IF @TierName IS NOT NULL
    BEGIN
        SELECT @TierMin = MinPointsPerYear FROM dbo.LoyaltyTiers WHERE TenantId = @TenantId AND Name = @TierName;
        IF @TierMin IS NULL THROW 50054, 'The tier does not exist.', 1;
        SELECT @TierMax = MIN(MinPointsPerYear) FROM dbo.LoyaltyTiers WHERE TenantId = @TenantId AND MinPointsPerYear > @TierMin;
    END

    SELECT p.Id AS PatientId, p.FullName, p.Mobile,
           CAST(ISNULL((SELECT TOP (1) c.Granted FROM dbo.PatientConsents c
                        WHERE c.TenantId = @TenantId AND c.PatientId = p.Id AND c.Type = 2
                        ORDER BY c.Id DESC), 0) AS BIT) AS HasMarketingConsent
    FROM dbo.Patients p
    WHERE p.TenantId = @TenantId AND p.IsAnonymised = 0
      AND (@ConditionCode IS NULL OR EXISTS (SELECT 1 FROM dbo.PatientConditions pc
                                             WHERE pc.TenantId = @TenantId AND pc.PatientId = p.Id AND pc.ConditionCode = @ConditionCode))
      AND (@BranchId IS NULL OR EXISTS (SELECT 1 FROM dbo.Sales s WHERE s.TenantId = @TenantId AND s.PatientId = p.Id AND s.BranchId = @BranchId))
      -- Inactive: bought before, but nothing in the last N days.
      AND (@InactiveDays IS NULL OR (EXISTS (SELECT 1 FROM dbo.Sales s WHERE s.TenantId = @TenantId AND s.PatientId = p.Id)
                                     AND NOT EXISTS (SELECT 1 FROM dbo.Sales s WHERE s.TenantId = @TenantId AND s.PatientId = p.Id
                                                     AND s.SoldAtUtc >= DATEADD(DAY, -@InactiveDays, @NowUtc))))
      AND (@TierName IS NULL OR (SELECT ISNULL(SUM(e.Points), 0) FROM dbo.LoyaltyEntries e
                                 WHERE e.TenantId = @TenantId AND e.PatientId = p.Id AND e.Type = 1
                                   AND e.CreatedAtUtc >= DATEADD(YEAR, -1, @NowUtc))
                                BETWEEN @TierMin AND ISNULL(@TierMax - 1, 2147483647))
    ORDER BY p.Id;
END
GO
-- #endregion
