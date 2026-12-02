/* Online orders and delivery procedures (BRD 8.12): delivery zones, the online order with its lines,
   images, reservations and status history, the inbox, the driver's list, and the patient-facing
   reads (catalogue, customer by mobile). Procedures called without a logged-in user (the shop,
   WhatsApp, the payment provider) receive the tenant explicitly from the application. */

-- ============================================================================================
-- Delivery zones (ONL-06)
-- ============================================================================================

-- #region usp_DeliveryZone_Insert : returns the Id
/* @AreasJson: [{ "Area", "AreaKey" }] */
CREATE OR ALTER PROCEDURE dbo.usp_DeliveryZone_Insert
    @TenantId INT, @BranchId INT, @Name NVARCHAR(100), @Fee DECIMAL(18,2), @MinOrder DECIMAL(18,2), @EtaMinutes INT, @IsActive BIT,
    @AreasJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Branches WHERE TenantId = @TenantId AND Id = @BranchId)
        THROW 50060, 'The branch does not exist.', 1;

    INSERT INTO dbo.DeliveryZones (TenantId, BranchId, Name, Fee, MinOrder, EtaMinutes, IsActive)
    VALUES (@TenantId, @BranchId, @Name, @Fee, @MinOrder, @EtaMinutes, @IsActive);

    DECLARE @ZoneId INT = CAST(SCOPE_IDENTITY() AS INT);
    INSERT INTO dbo.DeliveryZoneAreas (ZoneId, TenantId, Area, AreaKey)
    SELECT @ZoneId, @TenantId, j.Area, j.AreaKey FROM OPENJSON(@AreasJson) WITH (Area NVARCHAR(100), AreaKey NVARCHAR(100)) j;

    SELECT @ZoneId;
END
GO
-- #endregion

-- #region usp_DeliveryZone_Update : terms and areas
CREATE OR ALTER PROCEDURE dbo.usp_DeliveryZone_Update
    @TenantId INT, @ZoneId INT, @Name NVARCHAR(100), @Fee DECIMAL(18,2), @MinOrder DECIMAL(18,2), @EtaMinutes INT, @IsActive BIT,
    @AreasJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.DeliveryZones SET Name = @Name, Fee = @Fee, MinOrder = @MinOrder, EtaMinutes = @EtaMinutes, IsActive = @IsActive
    WHERE TenantId = @TenantId AND Id = @ZoneId;
    IF @@ROWCOUNT = 0 THROW 50061, 'The delivery zone does not exist.', 1;

    DELETE FROM dbo.DeliveryZoneAreas WHERE TenantId = @TenantId AND ZoneId = @ZoneId;
    INSERT INTO dbo.DeliveryZoneAreas (ZoneId, TenantId, Area, AreaKey)
    SELECT @ZoneId, @TenantId, j.Area, j.AreaKey FROM OPENJSON(@AreasJson) WITH (Area NVARCHAR(100), AreaKey NVARCHAR(100)) j;
END
GO
-- #endregion

-- #region usp_DeliveryZone_GetAll : result sets 1 zones (one branch or all), 2 their areas; also used without a user
CREATE OR ALTER PROCEDURE dbo.usp_DeliveryZone_GetAll
    @TenantId INT, @BranchId INT = NULL, @ZoneId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, BranchId, Name, Fee, MinOrder, EtaMinutes, IsActive
    INTO #Zones
    FROM dbo.DeliveryZones
    WHERE TenantId = @TenantId AND (@BranchId IS NULL OR BranchId = @BranchId) AND (@ZoneId IS NULL OR Id = @ZoneId);

    SELECT * FROM #Zones ORDER BY BranchId, Name;

    SELECT a.ZoneId, a.Area FROM dbo.DeliveryZoneAreas a JOIN #Zones z ON z.Id = a.ZoneId WHERE a.TenantId = @TenantId ORDER BY a.Area;
END
GO
-- #endregion

-- ============================================================================================
-- The online order
-- ============================================================================================

-- #region usp_OnlineOrder_Insert : the order with lines, images and its first status; returns the Id
/* @LinesJson:   [{ "LineNumber", "ItemId", "ItemName", "Unit", "Quantity", "BaseUnits", "UnitPrice", "LineTotal", "IsRxOnly" }]
   @ImagesJson:  ["key", ...]
   @HistoryJson: [{ "Status", "ByUserId", "Note" }]   all recorded at @StatusChangedAtUtc */
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_Insert
    @TenantId INT, @Channel TINYINT, @PatientId INT, @BranchId INT = NULL, @Fulfilment TINYINT, @Area NVARCHAR(100) = NULL,
    @Address NVARCHAR(300) = NULL, @ZoneId INT = NULL, @DeliveryFee DECIMAL(18,2), @MinOrder DECIMAL(18,2), @EtaMinutes INT = NULL,
    @PaymentMethod TINYINT, @PaymentStatus TINYINT, @Status TINYINT, @CreatedAtUtc DATETIME2(0), @StatusChangedAtUtc DATETIME2(0),
    @CustomerNote NVARCHAR(2000) = NULL, @TrackingToken CHAR(32), @LinesJson NVARCHAR(MAX), @ImagesJson NVARCHAR(MAX),
    @HistoryJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Patients WHERE TenantId = @TenantId AND Id = @PatientId)
        THROW 50062, 'The customer does not exist.', 1;

    INSERT INTO dbo.OnlineOrders (TenantId, Channel, PatientId, BranchId, Fulfilment, Area, Address, ZoneId, DeliveryFee, MinOrder, EtaMinutes,
                                  PaymentMethod, PaymentStatus, Status, CreatedAtUtc, StatusChangedAtUtc, CustomerNote, PharmacistReviewed,
                                  TrackingToken)
    VALUES (@TenantId, @Channel, @PatientId, @BranchId, @Fulfilment, @Area, @Address, @ZoneId, @DeliveryFee, @MinOrder, @EtaMinutes,
            @PaymentMethod, @PaymentStatus, @Status, @CreatedAtUtc, @StatusChangedAtUtc, @CustomerNote, 0, @TrackingToken);

    DECLARE @OrderId BIGINT = CAST(SCOPE_IDENTITY() AS BIGINT);

    INSERT INTO dbo.OnlineOrderLines (OrderId, LineNumber, TenantId, ItemId, ItemName, Unit, Quantity, BaseUnits, UnitPrice, LineTotal, IsRxOnly)
    SELECT @OrderId, j.LineNumber, @TenantId, i.Id, j.ItemName, j.Unit, j.Quantity, j.BaseUnits, j.UnitPrice, j.LineTotal, j.IsRxOnly
    FROM OPENJSON(@LinesJson) WITH (LineNumber INT, ItemId INT, ItemName NVARCHAR(200), Unit TINYINT, Quantity INT, BaseUnits INT,
                                    UnitPrice DECIMAL(18,2), LineTotal DECIMAL(18,2), IsRxOnly BIT) j
    JOIN dbo.Items i ON i.Id = j.ItemId AND i.TenantId = @TenantId;

    INSERT INTO dbo.OnlineOrderImages (OrderId, Seq, TenantId, ImageKey)
    SELECT @OrderId, CAST(j.[key] AS INT) + 1, @TenantId, j.[value] FROM OPENJSON(@ImagesJson) j;

    INSERT INTO dbo.OnlineOrderHistory (OrderId, TenantId, Status, AtUtc, ByUserId, Note)
    SELECT @OrderId, @TenantId, j.Status, @StatusChangedAtUtc, j.ByUserId, j.Note
    FROM OPENJSON(@HistoryJson) WITH (Status TINYINT, ByUserId INT, Note NVARCHAR(300)) j;

    SELECT @OrderId;
END
GO
-- #endregion

-- #region usp_OnlineOrder_Update : header, lines, images and reservations as they are now; new history entries appended
/* @LinesJson, @ImagesJson as for the insert; @ReservationsJson: [{ "LineNumber", "BatchId", "Quantity", "UnitCost" }];
   @HistoryJson: [{ "Status", "ByUserId", "Note" }] only the entries added since the order was read, recorded at @NowUtc */
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_Update
    @TenantId INT, @OrderId BIGINT, @BranchId INT = NULL, @Fulfilment TINYINT, @Area NVARCHAR(100) = NULL, @Address NVARCHAR(300) = NULL,
    @ZoneId INT = NULL, @DeliveryFee DECIMAL(18,2), @MinOrder DECIMAL(18,2), @EtaMinutes INT = NULL, @PaymentStatus TINYINT,
    @PaymentReference NVARCHAR(100) = NULL, @PaymentLink NVARCHAR(500) = NULL, @Status TINYINT, @StatusChangedAtUtc DATETIME2(0),
    @CustomerNote NVARCHAR(2000) = NULL, @CancelReason NVARCHAR(300) = NULL, @QuotedBy INT = NULL, @PharmacistReviewed BIT,
    @DriverId INT = NULL, @SaleId BIGINT = NULL, @CashCollected DECIMAL(18,2) = NULL, @ProofImageKey NVARCHAR(200) = NULL,
    @DeliveredAtUtc DATETIME2(0) = NULL, @Rating TINYINT = NULL, @Feedback NVARCHAR(500) = NULL,
    @NowUtc DATETIME2(0), @LinesJson NVARCHAR(MAX), @ImagesJson NVARCHAR(MAX), @ReservationsJson NVARCHAR(MAX), @HistoryJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.OnlineOrders
    SET BranchId = @BranchId, Fulfilment = @Fulfilment, Area = @Area, Address = @Address, ZoneId = @ZoneId, DeliveryFee = @DeliveryFee,
        MinOrder = @MinOrder, EtaMinutes = @EtaMinutes, PaymentStatus = @PaymentStatus, PaymentReference = @PaymentReference,
        PaymentLink = @PaymentLink, Status = @Status, StatusChangedAtUtc = @StatusChangedAtUtc, CustomerNote = @CustomerNote,
        CancelReason = @CancelReason, QuotedBy = @QuotedBy, PharmacistReviewed = @PharmacistReviewed, DriverId = @DriverId, SaleId = @SaleId,
        CashCollected = @CashCollected, ProofImageKey = @ProofImageKey, DeliveredAtUtc = @DeliveredAtUtc, Rating = @Rating, Feedback = @Feedback
    WHERE TenantId = @TenantId AND Id = @OrderId;
    IF @@ROWCOUNT = 0 THROW 50063, 'The order does not exist.', 1;

    DELETE FROM dbo.OnlineOrderLines WHERE TenantId = @TenantId AND OrderId = @OrderId;
    INSERT INTO dbo.OnlineOrderLines (OrderId, LineNumber, TenantId, ItemId, ItemName, Unit, Quantity, BaseUnits, UnitPrice, LineTotal, IsRxOnly)
    SELECT @OrderId, j.LineNumber, @TenantId, i.Id, j.ItemName, j.Unit, j.Quantity, j.BaseUnits, j.UnitPrice, j.LineTotal, j.IsRxOnly
    FROM OPENJSON(@LinesJson) WITH (LineNumber INT, ItemId INT, ItemName NVARCHAR(200), Unit TINYINT, Quantity INT, BaseUnits INT,
                                    UnitPrice DECIMAL(18,2), LineTotal DECIMAL(18,2), IsRxOnly BIT) j
    JOIN dbo.Items i ON i.Id = j.ItemId AND i.TenantId = @TenantId;

    DELETE FROM dbo.OnlineOrderImages WHERE TenantId = @TenantId AND OrderId = @OrderId;
    INSERT INTO dbo.OnlineOrderImages (OrderId, Seq, TenantId, ImageKey)
    SELECT @OrderId, CAST(j.[key] AS INT) + 1, @TenantId, j.[value] FROM OPENJSON(@ImagesJson) j;

    DELETE FROM dbo.OnlineOrderReservations WHERE TenantId = @TenantId AND OrderId = @OrderId;
    INSERT INTO dbo.OnlineOrderReservations (OrderId, LineNumber, BatchId, TenantId, Quantity, UnitCost)
    SELECT @OrderId, j.LineNumber, b.Id, @TenantId, j.Quantity, j.UnitCost
    FROM OPENJSON(@ReservationsJson) WITH (LineNumber INT, BatchId INT, Quantity INT, UnitCost DECIMAL(18,6)) j
    JOIN dbo.Batches b ON b.Id = j.BatchId AND b.TenantId = @TenantId;

    INSERT INTO dbo.OnlineOrderHistory (OrderId, TenantId, Status, AtUtc, ByUserId, Note)
    SELECT @OrderId, @TenantId, j.Status, @NowUtc, j.ByUserId, j.Note
    FROM OPENJSON(@HistoryJson) WITH (Status TINYINT, ByUserId INT, Note NVARCHAR(300)) j;
END
GO
-- #endregion

-- #region usp_OnlineOrder_GetById : result sets 1 the order, 2 lines, 3 images, 4 reservations, 5 history
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_GetById
    @TenantId INT, @OrderId BIGINT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, Channel, PatientId, BranchId, Fulfilment, Area, Address, ZoneId, DeliveryFee, MinOrder, EtaMinutes, PaymentMethod,
           PaymentStatus, PaymentReference, PaymentLink, Status, CreatedAtUtc, StatusChangedAtUtc, CustomerNote, CancelReason, QuotedBy,
           PharmacistReviewed, DriverId, SaleId, CashCollected, ProofImageKey, DeliveredAtUtc, Rating, Feedback, TrackingToken
    FROM dbo.OnlineOrders WHERE TenantId = @TenantId AND Id = @OrderId;

    SELECT LineNumber, ItemId, ItemName, Unit, Quantity, BaseUnits, UnitPrice, LineTotal, IsRxOnly
    FROM dbo.OnlineOrderLines WHERE TenantId = @TenantId AND OrderId = @OrderId ORDER BY LineNumber;

    SELECT ImageKey FROM dbo.OnlineOrderImages WHERE TenantId = @TenantId AND OrderId = @OrderId ORDER BY Seq;

    SELECT LineNumber, BatchId, Quantity, UnitCost FROM dbo.OnlineOrderReservations WHERE TenantId = @TenantId AND OrderId = @OrderId;

    SELECT Status, AtUtc, ByUserId, Note FROM dbo.OnlineOrderHistory WHERE TenantId = @TenantId AND OrderId = @OrderId ORDER BY Id;
END
GO
-- #endregion

-- #region usp_OnlineOrder_GetIdByToken : US-ONL-2 the tracking link (no user); returns tenant and order
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_GetIdByToken
    @TrackingToken CHAR(32)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TenantId, Id AS OrderId FROM dbo.OnlineOrders WHERE TrackingToken = @TrackingToken;
END
GO
-- #endregion

-- #region usp_OnlineOrder_GetOpenWhatsApp : ONL-03 the customer's WhatsApp order still being priced
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_GetOpenWhatsApp
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1) Id FROM dbo.OnlineOrders
    WHERE TenantId = @TenantId AND PatientId = @PatientId AND Channel = 3 AND Status IN (1, 2)
    ORDER BY Id DESC;
END
GO
-- #endregion

-- #region usp_OnlineOrder_GetInbox : ONL-04 one branch or all, optionally one status; closed orders of the last 2 days only
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_GetInbox
    @TenantId INT, @BranchId INT = NULL, @Status TINYINT = NULL, @UnassignedToo BIT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (500) o.Id, o.Channel, o.BranchId, b.NameEn AS BranchName, o.PatientId, p.FullName AS CustomerName, p.Mobile, o.Fulfilment, o.Area,
           o.Status, o.PaymentMethod, o.PaymentStatus,
           ISNULL((SELECT SUM(l.LineTotal) FROM dbo.OnlineOrderLines l WHERE l.OrderId = o.Id AND l.TenantId = @TenantId), 0) AS ItemsTotal,
           o.DeliveryFee,
           (SELECT COUNT(*) FROM dbo.OnlineOrderImages i WHERE i.OrderId = o.Id AND i.TenantId = @TenantId) AS ImageCount,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.OnlineOrderLines l WHERE l.OrderId = o.Id AND l.TenantId = @TenantId AND l.IsRxOnly = 1)
                     THEN 1 ELSE 0 END AS BIT) AS HasRxItems,
           o.EtaMinutes, o.CreatedAtUtc, o.StatusChangedAtUtc
    FROM dbo.OnlineOrders o
    JOIN dbo.Patients p ON p.Id = o.PatientId AND p.TenantId = @TenantId
    LEFT JOIN dbo.Branches b ON b.Id = o.BranchId AND b.TenantId = @TenantId
    WHERE o.TenantId = @TenantId
      AND (@BranchId IS NULL OR o.BranchId = @BranchId OR (@UnassignedToo = 1 AND o.BranchId IS NULL))
      AND (@Status IS NULL OR o.Status = @Status)
      AND (o.Status NOT IN (7, 8) OR o.StatusChangedAtUtc >= DATEADD(DAY, -2, SYSUTCDATETIME()))
    ORDER BY o.StatusChangedAtUtc;
END
GO
-- #endregion

-- #region usp_OnlineOrder_GetDriverOrders : US-ONL-4 the driver's orders out for delivery
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_GetDriverOrders
    @TenantId INT, @DriverId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT o.Id, p.FullName AS CustomerName, p.Mobile, o.Area, o.Address, o.PaymentMethod,
           ISNULL((SELECT SUM(l.LineTotal) FROM dbo.OnlineOrderLines l WHERE l.OrderId = o.Id AND l.TenantId = @TenantId), 0) AS ItemsTotal,
           o.DeliveryFee,
           (SELECT COUNT(*) FROM dbo.OnlineOrderLines l WHERE l.OrderId = o.Id AND l.TenantId = @TenantId) AS ItemCount,
           o.StatusChangedAtUtc
    FROM dbo.OnlineOrders o
    JOIN dbo.Patients p ON p.Id = o.PatientId AND p.TenantId = @TenantId
    WHERE o.TenantId = @TenantId AND o.DriverId = @DriverId AND o.Status = 6
    ORDER BY o.StatusChangedAtUtc;
END
GO
-- #endregion

-- #region usp_OnlineOrder_GetRunDeliveries : ONL-08 orders delivered on one run (their receipts are on the run's shift)
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_GetRunDeliveries
    @TenantId INT, @ShiftId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT o.Id AS OrderId, o.SaleId, o.PaymentMethod,
           ISNULL((SELECT SUM(l.LineTotal) FROM dbo.OnlineOrderLines l WHERE l.OrderId = o.Id AND l.TenantId = @TenantId), 0) AS ItemsTotal,
           o.DeliveryFee, ISNULL(o.CashCollected, 0) AS CashCollected, o.DeliveredAtUtc
    FROM dbo.OnlineOrders o
    JOIN dbo.Sales s ON s.Id = o.SaleId AND s.TenantId = @TenantId
    WHERE o.TenantId = @TenantId AND s.ShiftId = @ShiftId
    ORDER BY o.DeliveredAtUtc;
END
GO
-- #endregion

-- #region usp_OnlineOrder_CountOutWithDriver
CREATE OR ALTER PROCEDURE dbo.usp_OnlineOrder_CountOutWithDriver
    @TenantId INT, @DriverId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) FROM dbo.OnlineOrders WHERE TenantId = @TenantId AND DriverId = @DriverId AND Status = 6;
END
GO
-- #endregion

-- ============================================================================================
-- Patient-facing reads (no user: the tenant is given)
-- ============================================================================================

-- #region usp_Online_GetCatalogue : ONL-01 / ONL-11 active OTC items only, with the branch's price and stock
CREATE OR ALTER PROCEDURE dbo.usp_Online_GetCatalogue
    @TenantId INT, @Term NVARCHAR(100) = NULL, @BranchId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (100) i.Id AS ItemId, i.NameEn, i.NameAr, i.DosageForm, ISNULL(s.SellingPrice, i.SellingPrice) AS BoxPrice,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.Batches b
                                  WHERE b.TenantId = @TenantId AND b.ItemId = i.Id AND b.Status = 1 AND b.Quantity > 0
                                    AND b.ExpiryDate > CAST(SYSUTCDATETIME() AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE)
                                    AND (@BranchId IS NULL OR b.BranchId = @BranchId))
                     THEN 1 ELSE 0 END AS BIT) AS InStock
    FROM dbo.Items i
    LEFT JOIN dbo.BranchItemSettings s ON s.TenantId = @TenantId AND s.BranchId = @BranchId AND s.ItemId = i.Id
    WHERE i.TenantId = @TenantId AND i.IsActive = 1 AND i.IsRxOnly = 0 AND i.ControlSchedule = 0
      AND ISNULL(s.IsHidden, 0) = 0
      AND (@Term IS NULL OR i.NameEn LIKE N'%' + @Term + N'%' OR i.NameAr LIKE N'%' + @Term + N'%' OR i.ScientificName LIKE N'%' + @Term + N'%')
    ORDER BY i.NameEn;
END
GO
-- #endregion

-- #region usp_Customer_GetOrCreateByMobile : the customer with this mobile, created (name only) when new
CREATE OR ALTER PROCEDURE dbo.usp_Customer_GetOrCreateByMobile
    @TenantId INT, @Mobile NVARCHAR(20), @Name NVARCHAR(150) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @PatientId INT = (SELECT Id FROM dbo.Patients WITH (UPDLOCK, HOLDLOCK) WHERE TenantId = @TenantId AND Mobile = @Mobile);
    IF @PatientId IS NULL
    BEGIN
        INSERT INTO dbo.Patients (TenantId, FullName, Mobile) VALUES (@TenantId, ISNULL(NULLIF(@Name, N''), @Mobile), @Mobile);
        SET @PatientId = CAST(SCOPE_IDENTITY() AS INT);
    END
    SELECT @PatientId;
END
GO
-- #endregion

-- #region usp_Customer_GetContact : name and mobile for order messages
CREATE OR ALTER PROCEDURE dbo.usp_Customer_GetContact
    @TenantId INT, @PatientId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT FullName, Mobile, IsAnonymised FROM dbo.Patients WHERE TenantId = @TenantId AND Id = @PatientId;
END
GO
-- #endregion

-- #region usp_CustomerAddress_Add : the address book; an address already there is not added twice. Returns its Id
CREATE OR ALTER PROCEDURE dbo.usp_CustomerAddress_Add
    @TenantId INT, @PatientId INT, @Area NVARCHAR(100), @Address NVARCHAR(300)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Id INT = (SELECT Id FROM dbo.CustomerAddresses
                       WHERE TenantId = @TenantId AND PatientId = @PatientId AND Area = @Area AND Address = @Address);
    IF @Id IS NULL
    BEGIN
        INSERT INTO dbo.CustomerAddresses (TenantId, PatientId, Area, Address) VALUES (@TenantId, @PatientId, @Area, @Address);
        SET @Id = CAST(SCOPE_IDENTITY() AS INT);
    END
    SELECT @Id;
END
GO
-- #endregion
