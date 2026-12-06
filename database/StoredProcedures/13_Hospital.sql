/* Hospital inpatient pharmacy procedures (BRD 8.13): wards and beds, admissions, medication orders with
   the pharmacist's overrides, unit doses with their batches, the MAR and the patient's medicine bill.
   Times inside JSON are sent as 'yyyy-MM-ddTHH:mm:ss' text (UTC) and converted with style 126. */

-- ============================================================================================
-- Wards and beds (HSP-01)
-- ============================================================================================

-- #region usp_Ward_Insert : returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_Ward_Insert
    @TenantId INT, @BranchId INT, @Code NVARCHAR(20), @Name NVARCHAR(100), @IsActive BIT
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Branches WHERE TenantId = @TenantId AND Id = @BranchId AND Type = 3)
        THROW 50070, 'The branch is not a hospital pharmacy.', 1;

    INSERT INTO dbo.Wards (TenantId, BranchId, Code, Name, IsActive) VALUES (@TenantId, @BranchId, @Code, @Name, @IsActive);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_WardBed_InsertMany : returns (Code, Id) of the new beds
/* @BedsJson: [{ "Room", "Code" }] */
CREATE OR ALTER PROCEDURE dbo.usp_WardBed_InsertMany
    @TenantId INT, @WardId INT, @BedsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Wards WHERE TenantId = @TenantId AND Id = @WardId)
        THROW 50071, 'The ward does not exist.', 1;

    INSERT INTO dbo.WardBeds (TenantId, WardId, Room, Code)
    OUTPUT inserted.Code, inserted.Id
    SELECT @TenantId, @WardId, j.Room, j.Code FROM OPENJSON(@BedsJson) WITH (Room NVARCHAR(20), Code NVARCHAR(20)) j;
END
GO
-- #endregion

-- #region usp_Ward_GetAll : result sets 1 wards (one ward, or all of a branch), 2 their beds
CREATE OR ALTER PROCEDURE dbo.usp_Ward_GetAll
    @TenantId INT, @BranchId INT = NULL, @WardId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, BranchId, Code, Name, IsActive
    INTO #Wards
    FROM dbo.Wards
    WHERE TenantId = @TenantId AND (@BranchId IS NULL OR BranchId = @BranchId) AND (@WardId IS NULL OR Id = @WardId);

    SELECT * FROM #Wards ORDER BY Code;

    SELECT b.WardId, b.Id, b.Room, b.Code FROM dbo.WardBeds b JOIN #Wards w ON w.Id = b.WardId WHERE b.TenantId = @TenantId ORDER BY b.Room, b.Code;
END
GO
-- #endregion

-- #region usp_Ward_GetBoard : every bed of the ward, the patient in it and the patient's orders
CREATE OR ALTER PROCEDURE dbo.usp_Ward_GetBoard
    @TenantId INT, @WardId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.Id AS BedId, b.Room, b.Code AS BedCode, a.Id AS AdmissionId, a.PatientId, p.FullName AS PatientName, a.Mrn, a.AdmittedAtUtc,
           ISNULL(o.PendingOrders, 0) AS PendingOrders, ISNULL(o.ActiveOrders, 0) AS ActiveOrders
    FROM dbo.WardBeds b
    LEFT JOIN dbo.Admissions a ON a.TenantId = @TenantId AND a.BedId = b.Id AND a.Status = 1
    LEFT JOIN dbo.Patients p ON p.Id = a.PatientId
    OUTER APPLY (SELECT SUM(CASE WHEN m.Status = 1 THEN 1 ELSE 0 END) AS PendingOrders,
                        SUM(CASE WHEN m.Status = 2 THEN 1 ELSE 0 END) AS ActiveOrders
                 FROM dbo.MedicationOrders m WHERE m.TenantId = @TenantId AND m.AdmissionId = a.Id) o
    WHERE b.TenantId = @TenantId AND b.WardId = @WardId
    ORDER BY b.Room, b.Code;
END
GO
-- #endregion

-- ============================================================================================
-- Admissions (HSP-01; HL7 A01 / A02 / A03)
-- ============================================================================================

-- #region usp_Admission_Insert : returns the Id; the filtered unique index keeps one patient per bed
CREATE OR ALTER PROCEDURE dbo.usp_Admission_Insert
    @TenantId INT, @PatientId INT, @BranchId INT, @Mrn NVARCHAR(30), @WardId INT, @BedId INT, @AdmittedAtUtc DATETIME2(0),
    @Status TINYINT, @Payer TINYINT, @InsuranceCardId INT = NULL, @PayerReference NVARCHAR(100) = NULL, @ExternalId NVARCHAR(50) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.WardBeds b JOIN dbo.Wards w ON w.Id = b.WardId
                   WHERE b.TenantId = @TenantId AND b.Id = @BedId AND w.Id = @WardId AND w.BranchId = @BranchId)
        THROW 50072, 'The bed is not in this ward.', 1;

    INSERT INTO dbo.Admissions (TenantId, PatientId, BranchId, Mrn, WardId, BedId, AdmittedAtUtc, Status, Payer, InsuranceCardId, PayerReference, ExternalId)
    VALUES (@TenantId, @PatientId, @BranchId, @Mrn, @WardId, @BedId, @AdmittedAtUtc, @Status, @Payer, @InsuranceCardId, @PayerReference, @ExternalId);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_Admission_GetById
CREATE OR ALTER PROCEDURE dbo.usp_Admission_GetById
    @TenantId INT, @AdmissionId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, PatientId, BranchId, Mrn, WardId, BedId, AdmittedAtUtc, DischargedAtUtc, Status, Payer, InsuranceCardId, PayerReference, ExternalId
    FROM dbo.Admissions WHERE TenantId = @TenantId AND Id = @AdmissionId;
END
GO
-- #endregion

-- #region usp_Admission_Update : transfer (ward, bed) and discharge
CREATE OR ALTER PROCEDURE dbo.usp_Admission_Update
    @TenantId INT, @AdmissionId INT, @WardId INT, @BedId INT, @Status TINYINT, @DischargedAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.Admissions SET WardId = @WardId, BedId = @BedId, Status = @Status, DischargedAtUtc = @DischargedAtUtc
    WHERE TenantId = @TenantId AND Id = @AdmissionId;
    IF @@ROWCOUNT = 0 THROW 50073, 'The admission does not exist.', 1;
END
GO
-- #endregion

-- #region usp_Admission_GetIdByExternal : the admission of a HIS visit number
CREATE OR ALTER PROCEDURE dbo.usp_Admission_GetIdByExternal
    @TenantId INT, @BranchId INT, @ExternalId NVARCHAR(50)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id FROM dbo.Admissions WHERE TenantId = @TenantId AND BranchId = @BranchId AND ExternalId = @ExternalId;
END
GO
-- #endregion

-- #region usp_Admission_GetOpenByPatient : the patient's current stay, if any
CREATE OR ALTER PROCEDURE dbo.usp_Admission_GetOpenByPatient
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id FROM dbo.Admissions WHERE TenantId = @TenantId AND PatientId = @PatientId AND Status = 1;
END
GO
-- #endregion

-- #region usp_Admission_IsBedTaken : 1 when another admitted patient is in the bed
CREATE OR ALTER PROCEDURE dbo.usp_Admission_IsBedTaken
    @TenantId INT, @BedId INT, @ExceptAdmissionId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.Admissions WHERE TenantId = @TenantId AND BedId = @BedId AND Status = 1
                                  AND (@ExceptAdmissionId IS NULL OR Id <> @ExceptAdmissionId)) THEN 1 ELSE 0 END AS BIT);
END
GO
-- #endregion

-- ============================================================================================
-- Medication orders (HSP-02, HSP-03)
-- ============================================================================================

-- #region usp_MedicationOrder_Insert : returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_MedicationOrder_Insert
    @TenantId INT, @AdmissionId INT, @BranchId INT, @PatientId INT, @ItemId INT, @ItemName NVARCHAR(200), @DoseUnits DECIMAL(9,3), @Route TINYINT,
    @FrequencyHours INT = NULL, @IsStat BIT, @IsPrn BIT, @IsDischargeMedication BIT, @StartAtUtc DATETIME2(0), @StopAtUtc DATETIME2(0) = NULL,
    @PrescriberId INT = NULL, @PrescriberName NVARCHAR(150), @Instructions NVARCHAR(300) = NULL, @Status TINYINT, @EnteredBy INT,
    @EnteredAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Admissions WHERE TenantId = @TenantId AND Id = @AdmissionId AND Status = 1)
        THROW 50074, 'The patient is not admitted.', 1;

    INSERT INTO dbo.MedicationOrders (TenantId, AdmissionId, BranchId, PatientId, ItemId, ItemName, DoseUnits, Route, FrequencyHours, IsStat, IsPrn,
        IsDischargeMedication, StartAtUtc, StopAtUtc, PrescriberId, PrescriberName, Instructions, Status, EnteredBy, EnteredAtUtc)
    VALUES (@TenantId, @AdmissionId, @BranchId, @PatientId, @ItemId, @ItemName, @DoseUnits, @Route, @FrequencyHours, @IsStat, @IsPrn,
        @IsDischargeMedication, @StartAtUtc, @StopAtUtc, @PrescriberId, @PrescriberName, @Instructions, @Status, @EnteredBy, @EnteredAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_MedicationOrder_Update : verification, rejection or stop, with the override reasons
/* @OverridesJson: [{ "AlertCode", "Reason" }] — the full list, replaced */
CREATE OR ALTER PROCEDURE dbo.usp_MedicationOrder_Update
    @TenantId INT, @OrderId INT, @Status TINYINT, @StopAtUtc DATETIME2(0) = NULL, @VerifiedBy INT = NULL, @VerifiedAtUtc DATETIME2(0) = NULL,
    @RejectionReason NVARCHAR(300) = NULL, @OverridesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.MedicationOrders
    SET Status = @Status, StopAtUtc = @StopAtUtc, VerifiedBy = @VerifiedBy, VerifiedAtUtc = @VerifiedAtUtc, RejectionReason = @RejectionReason
    WHERE TenantId = @TenantId AND Id = @OrderId;
    IF @@ROWCOUNT = 0 THROW 50075, 'The medication order does not exist.', 1;

    DELETE FROM dbo.MedicationOrderOverrides WHERE TenantId = @TenantId AND OrderId = @OrderId;
    INSERT INTO dbo.MedicationOrderOverrides (OrderId, TenantId, AlertCode, Reason)
    SELECT @OrderId, @TenantId, j.AlertCode, j.Reason FROM OPENJSON(@OverridesJson) WITH (AlertCode NVARCHAR(100), Reason NVARCHAR(300)) j;
END
GO
-- #endregion

-- #region usp_MedicationOrder_GetMany : result sets 1 orders, 2 their overrides
/* One filter is given:
   @OrderId          one order
   @AdmissionId      every order of a stay
   @PendingBranchId  the verification queue of a hospital (oldest first)
   @WardId           verified scheduled orders of the patients now in the ward (the cart) */
CREATE OR ALTER PROCEDURE dbo.usp_MedicationOrder_GetMany
    @TenantId INT, @OrderId INT = NULL, @AdmissionId INT = NULL, @PendingBranchId INT = NULL, @WardId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT m.Id, m.TenantId, m.AdmissionId, m.BranchId, m.PatientId, m.ItemId, m.ItemName, m.DoseUnits, m.Route, m.FrequencyHours, m.IsStat, m.IsPrn,
           m.IsDischargeMedication, m.StartAtUtc, m.StopAtUtc, m.PrescriberId, m.PrescriberName, m.Instructions, m.Status, m.EnteredBy,
           m.EnteredAtUtc, m.VerifiedBy, m.VerifiedAtUtc, m.RejectionReason
    INTO #Orders
    FROM dbo.MedicationOrders m
    WHERE m.TenantId = @TenantId
      AND (@OrderId IS NULL OR m.Id = @OrderId)
      AND (@AdmissionId IS NULL OR m.AdmissionId = @AdmissionId)
      AND (@PendingBranchId IS NULL OR (m.BranchId = @PendingBranchId AND m.Status = 1))
      AND (@WardId IS NULL OR (m.Status = 2 AND m.IsStat = 0 AND m.IsPrn = 0 AND m.IsDischargeMedication = 0
                               AND EXISTS (SELECT 1 FROM dbo.Admissions a WHERE a.TenantId = @TenantId AND a.Id = m.AdmissionId
                                           AND a.WardId = @WardId AND a.Status = 1)));

    SELECT * FROM #Orders ORDER BY EnteredAtUtc, Id;

    SELECT o.OrderId, o.AlertCode, o.Reason FROM dbo.MedicationOrderOverrides o JOIN #Orders x ON x.Id = o.OrderId WHERE o.TenantId = @TenantId;
END
GO
-- #endregion

-- ============================================================================================
-- Doses (HSP-04, HSP-06, HSP-07)
-- ============================================================================================

-- #region usp_Dose_InsertMany : the doses and their batches; returns (Ordinal, Id)
/* @DosesJson: [{ "Ordinal", "OrderId", "AdmissionId", "BranchId", "ItemId", "ScheduledAt", "Quantity", "UnitPrice", "Status" }]
   @AllocationsJson: [{ "Ordinal", "BatchId", "Quantity", "UnitCost" }]
   UQ_Doses_Time refuses a dose time issued twice (two pharmacists preparing the same cart). */
CREATE OR ALTER PROCEDURE dbo.usp_Dose_InsertMany
    @TenantId INT, @IssuedBy INT, @IssuedAtUtc DATETIME2(0), @DosesJson NVARCHAR(MAX), @AllocationsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Ordinal INT PRIMARY KEY, Id BIGINT NOT NULL);

    -- MERGE (never matching) is the T-SQL way to OUTPUT a column of the source next to the new Id.
    MERGE dbo.Doses AS t
    USING (SELECT * FROM OPENJSON(@DosesJson)
           WITH (Ordinal INT, OrderId INT, AdmissionId INT, BranchId INT, ItemId INT, ScheduledAt NVARCHAR(19), Quantity INT,
                 UnitPrice DECIMAL(18,4), Status TINYINT)) AS s
    ON 1 = 0
    WHEN NOT MATCHED THEN
        INSERT (TenantId, OrderId, AdmissionId, BranchId, ItemId, ScheduledAtUtc, Quantity, UnitPrice, Status, IssuedBy, IssuedAtUtc)
        VALUES (@TenantId, s.OrderId, s.AdmissionId, s.BranchId, s.ItemId, CONVERT(DATETIME2(0), s.ScheduledAt, 126), s.Quantity, s.UnitPrice,
                s.Status, @IssuedBy, @IssuedAtUtc)
    OUTPUT s.Ordinal, inserted.Id INTO @Ids (Ordinal, Id);

    INSERT INTO dbo.DoseAllocations (DoseId, BatchId, TenantId, Quantity, UnitCost)
    SELECT i.Id, j.BatchId, @TenantId, j.Quantity, j.UnitCost
    FROM OPENJSON(@AllocationsJson) WITH (Ordinal INT, BatchId INT, Quantity INT, UnitCost DECIMAL(18,6)) j
    JOIN @Ids i ON i.Ordinal = j.Ordinal;

    SELECT Ordinal, Id FROM @Ids ORDER BY Ordinal;
END
GO
-- #endregion

-- #region usp_Dose_GetByIds : result sets 1 doses, 2 their batches
/* @DoseIdsJson: [1, 2, ...] */
CREATE OR ALTER PROCEDURE dbo.usp_Dose_GetByIds
    @TenantId INT, @DoseIdsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT d.Id, d.TenantId, d.OrderId, d.AdmissionId, d.BranchId, d.ItemId, d.ScheduledAtUtc, d.Quantity, d.UnitPrice, d.Status, d.IssuedBy,
           d.IssuedAtUtc, d.RecordedBy, d.AdministeredAtUtc, d.Reason, d.ReturnedAtUtc
    INTO #Doses
    FROM dbo.Doses d JOIN OPENJSON(@DoseIdsJson) WITH (Id BIGINT '$') j ON j.Id = d.Id
    WHERE d.TenantId = @TenantId;

    SELECT * FROM #Doses ORDER BY Id;

    SELECT a.DoseId, a.BatchId, a.Quantity, a.UnitCost FROM dbo.DoseAllocations a JOIN #Doses d ON d.Id = a.DoseId WHERE a.TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_Dose_UpdateMany : MAR entries and returns
/* @DosesJson: [{ "Id", "Status", "RecordedBy", "Reason", "AdministeredAt", "ReturnedAt" }] (times as text, may be null) */
CREATE OR ALTER PROCEDURE dbo.usp_Dose_UpdateMany
    @TenantId INT, @DosesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE d
    SET Status = j.Status, RecordedBy = j.RecordedBy, Reason = j.Reason,
        AdministeredAtUtc = CONVERT(DATETIME2(0), j.AdministeredAt, 126), ReturnedAtUtc = CONVERT(DATETIME2(0), j.ReturnedAt, 126)
    FROM dbo.Doses d
    JOIN OPENJSON(@DosesJson) WITH (Id BIGINT, Status TINYINT, RecordedBy INT, Reason NVARCHAR(300), AdministeredAt NVARCHAR(19),
                                    ReturnedAt NVARCHAR(19)) j ON j.Id = d.Id
    WHERE d.TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_Dose_CountByOrder
CREATE OR ALTER PROCEDURE dbo.usp_Dose_CountByOrder
    @TenantId INT, @OrderId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) FROM dbo.Doses WHERE TenantId = @TenantId AND OrderId = @OrderId;
END
GO
-- #endregion

-- #region usp_Dose_GetIssuedTimes : dose times already issued (any status) for these orders in the window
/* @OrderIdsJson: [1, 2, ...] */
CREATE OR ALTER PROCEDURE dbo.usp_Dose_GetIssuedTimes
    @TenantId INT, @OrderIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0), @ToUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT d.OrderId, d.ScheduledAtUtc
    FROM dbo.Doses d JOIN OPENJSON(@OrderIdsJson) WITH (Id INT '$') j ON j.Id = d.OrderId
    WHERE d.TenantId = @TenantId AND d.ScheduledAtUtc >= @FromUtc AND d.ScheduledAtUtc < @ToUtc;
END
GO
-- #endregion

-- #region usp_Hospital_GetMar : the ward's doses in the window with patient, bed and nurse (HSP-06)
CREATE OR ALTER PROCEDURE dbo.usp_Hospital_GetMar
    @TenantId INT, @WardId INT, @FromUtc DATETIME2(0), @ToUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT d.Id AS DoseId, d.OrderId, d.AdmissionId, p.FullName AS PatientName, b.Code AS BedCode, m.ItemName, m.DoseUnits, m.Route,
           d.ScheduledAtUtc, d.Status, d.AdministeredAtUtc, u.FullName AS NurseName, d.Reason
    FROM dbo.Doses d
    JOIN dbo.Admissions a ON a.Id = d.AdmissionId
    JOIN dbo.Patients p ON p.Id = a.PatientId
    JOIN dbo.WardBeds b ON b.Id = a.BedId
    JOIN dbo.MedicationOrders m ON m.Id = d.OrderId
    LEFT JOIN dbo.Users u ON u.Id = d.RecordedBy
    WHERE d.TenantId = @TenantId AND a.WardId = @WardId AND d.ScheduledAtUtc >= @FromUtc AND d.ScheduledAtUtc < @ToUtc
    ORDER BY b.Code, d.ScheduledAtUtc;
END
GO
-- #endregion

-- ============================================================================================
-- The patient's medicine bill (HSP-08, BR-HSP-2)
-- ============================================================================================

-- #region usp_Hospital_GetBill : per item, doses issued, returned and still on the ward; units and amount charged
CREATE OR ALTER PROCEDURE dbo.usp_Hospital_GetBill
    @TenantId INT, @AdmissionId INT
AS
BEGIN
    SET NOCOUNT ON;
    -- BR-HSP-2: charged = issued minus returned.
    SELECT d.ItemId, MAX(m.ItemName) AS ItemName,
           COUNT(*) AS DosesIssued,
           SUM(CASE WHEN d.Status = 5 THEN 1 ELSE 0 END) AS DosesReturned,
           SUM(CASE WHEN d.Status IN (1, 3, 4) THEN 1 ELSE 0 END) AS DosesOnWard,
           SUM(CASE WHEN d.Status = 5 THEN 0 ELSE d.Quantity END) AS UnitsCharged,
           CAST(SUM(CASE WHEN d.Status = 5 THEN 0 ELSE ROUND(d.Quantity * d.UnitPrice, 2) END) AS DECIMAL(18,2)) AS Amount  -- rounded per dose, like Dose.Charge
    FROM dbo.Doses d
    JOIN dbo.MedicationOrders m ON m.Id = d.OrderId
    WHERE d.TenantId = @TenantId AND d.AdmissionId = @AdmissionId
    GROUP BY d.ItemId
    ORDER BY ItemName;
END
GO
-- #endregion
