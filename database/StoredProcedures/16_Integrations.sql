/* Notifications and integrations (BRD 8.16): the notification centre (INT-01), connected providers and
   their health (INT-11), API clients and webhooks (INT-09), the public API's read models and the import
   wizard (INT-10). Procedures used by background jobs or the token endpoint take no tenant and say so. */

-- ============================================================================================
-- Notifications (INT-01, BR-INT-1)
-- ============================================================================================

-- #region usp_Notification_GetRecipients : active users with the permission and the branch, and their channels for the type
CREATE OR ALTER PROCEDURE dbo.usp_Notification_GetRecipients
    @TenantId INT, @Type TINYINT, @Permission NVARCHAR(100) = NULL, @BranchId INT = NULL, @OnlyUserId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT u.Id AS UserId, u.FullName, u.Mobile, u.Email, p.Channels
    FROM dbo.Users u
    JOIN dbo.Roles r ON r.Id = u.RoleId
    LEFT JOIN dbo.NotificationPreferences p ON p.UserId = u.Id AND p.Type = @Type
    WHERE u.TenantId = @TenantId AND u.IsActive = 1
      AND (@OnlyUserId IS NULL OR u.Id = @OnlyUserId)
      AND (@Permission IS NULL OR EXISTS (SELECT 1 FROM dbo.RolePermissions rp WHERE rp.RoleId = r.Id AND rp.Permission = @Permission))
      AND (@BranchId IS NULL OR r.HasAllBranches = 1 OR EXISTS (SELECT 1 FROM dbo.UserBranches ub WHERE ub.UserId = u.Id AND ub.BranchId = @BranchId))
      AND (p.Channels IS NULL OR p.Channels <> 0);   -- 0: the user switched this alert off
END
GO
-- #endregion

-- #region usp_Notification_Exists : an alert with the same key was already raised
CREATE OR ALTER PROCEDURE dbo.usp_Notification_Exists
    @TenantId INT, @Type TINYINT, @DedupKey NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.Notifications WHERE TenantId = @TenantId AND Type = @Type AND DedupKey = @DedupKey)
                THEN 1 ELSE 0 END AS BIT);
END
GO
-- #endregion

-- #region usp_Notification_InsertMany : the notifications and their channels; returns (Ordinal, Id)
/* @NotificationsJson: [{ "Ordinal", "UserId", "Type", "BranchId", "Title", "Body", "ReferenceId", "DedupKey" }]
   @DeliveriesJson:    [{ "Ordinal", "Channel", "Status", "Detail" }] */
CREATE OR ALTER PROCEDURE dbo.usp_Notification_InsertMany
    @TenantId INT, @CreatedAtUtc DATETIME2(0), @NotificationsJson NVARCHAR(MAX), @DeliveriesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Ordinal INT PRIMARY KEY, Id BIGINT NOT NULL);

    MERGE dbo.Notifications AS t
    USING (SELECT * FROM OPENJSON(@NotificationsJson)
           WITH (Ordinal INT, UserId INT, Type TINYINT, BranchId INT, Title NVARCHAR(150), Body NVARCHAR(1000), ReferenceId BIGINT,
                 DedupKey NVARCHAR(100))) AS s
    ON 1 = 0
    WHEN NOT MATCHED THEN
        INSERT (TenantId, UserId, Type, BranchId, Title, Body, ReferenceId, DedupKey, CreatedAtUtc)
        VALUES (@TenantId, s.UserId, s.Type, s.BranchId, s.Title, s.Body, s.ReferenceId, s.DedupKey, @CreatedAtUtc)
    OUTPUT s.Ordinal, inserted.Id INTO @Ids (Ordinal, Id);

    INSERT INTO dbo.NotificationDeliveries (NotificationId, Channel, TenantId, Status, Detail)
    SELECT i.Id, j.Channel, @TenantId, j.Status, j.Detail
    FROM OPENJSON(@DeliveriesJson) WITH (Ordinal INT, Channel TINYINT, Status TINYINT, Detail NVARCHAR(200)) j
    JOIN @Ids i ON i.Ordinal = j.Ordinal;

    SELECT Ordinal, Id FROM @Ids ORDER BY Ordinal;
END
GO
-- #endregion

-- #region usp_Notification_GetForUser : result sets 1 the user's notifications (newest first), 2 their channels
CREATE OR ALTER PROCEDURE dbo.usp_Notification_GetForUser
    @TenantId INT, @UserId INT, @UnreadOnly BIT, @Max INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) Id, TenantId, UserId, Type, BranchId, Title, Body, ReferenceId, DedupKey, CreatedAtUtc, ReadAtUtc
    INTO #Mine
    FROM dbo.Notifications
    WHERE TenantId = @TenantId AND UserId = @UserId AND (@UnreadOnly = 0 OR ReadAtUtc IS NULL)
    ORDER BY Id DESC;

    SELECT * FROM #Mine ORDER BY Id DESC;

    SELECT d.NotificationId, d.Channel, d.Status, d.Detail FROM dbo.NotificationDeliveries d JOIN #Mine m ON m.Id = d.NotificationId;
END
GO
-- #endregion

-- #region usp_Notification_CountUnread
CREATE OR ALTER PROCEDURE dbo.usp_Notification_CountUnread
    @TenantId INT, @UserId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) FROM dbo.Notifications WHERE TenantId = @TenantId AND UserId = @UserId AND ReadAtUtc IS NULL;
END
GO
-- #endregion

-- #region usp_Notification_MarkRead : the given ones, or all of the user's (@IdsJson NULL)
CREATE OR ALTER PROCEDURE dbo.usp_Notification_MarkRead
    @TenantId INT, @UserId INT, @IdsJson NVARCHAR(MAX) = NULL, @NowUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.Notifications SET ReadAtUtc = @NowUtc
    WHERE TenantId = @TenantId AND UserId = @UserId AND ReadAtUtc IS NULL
      AND (@IdsJson IS NULL OR Id IN (SELECT CAST(j.value AS BIGINT) FROM OPENJSON(@IdsJson) j));
END
GO
-- #endregion

-- #region usp_NotificationPreference_Get / _Set (US-INT-1)
CREATE OR ALTER PROCEDURE dbo.usp_NotificationPreference_Get
    @TenantId INT, @UserId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Type, Channels FROM dbo.NotificationPreferences WHERE TenantId = @TenantId AND UserId = @UserId ORDER BY Type;
END
GO

/* @PreferencesJson: [{ "Type", "Channels" }] — the types sent are replaced, the others keep their choice */
CREATE OR ALTER PROCEDURE dbo.usp_NotificationPreference_Set
    @TenantId INT, @UserId INT, @PreferencesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    MERGE dbo.NotificationPreferences AS t
    USING (SELECT * FROM OPENJSON(@PreferencesJson) WITH (Type TINYINT, Channels TINYINT)) AS s
    ON t.UserId = @UserId AND t.Type = s.Type
    WHEN MATCHED THEN UPDATE SET Channels = s.Channels
    WHEN NOT MATCHED THEN INSERT (UserId, Type, TenantId, Channels) VALUES (@UserId, s.Type, @TenantId, s.Channels);
END
GO
-- #endregion

-- #region usp_Notification_GetLog : BR-INT-1, every alert and channel, with the message queue's own status for WhatsApp and SMS
CREATE OR ALTER PROCEDURE dbo.usp_Notification_GetLog
    @TenantId INT, @FromUtc DATETIME2(0), @ToUtc DATETIME2(0), @Type TINYINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (5000) n.Id AS NotificationId, n.CreatedAtUtc, n.Type, n.Title, u.FullName AS UserName, d.Channel, d.Status, d.Detail,
           m.Status AS MessageStatus, m.LastError AS MessageError
    FROM dbo.Notifications n
    JOIN dbo.Users u ON u.Id = n.UserId
    JOIN dbo.NotificationDeliveries d ON d.NotificationId = n.Id
    OUTER APPLY (SELECT TOP (1) o.Status, o.LastError FROM dbo.OutboundMessages o
                 WHERE o.TenantId = n.TenantId AND o.Purpose = 5 AND o.ReferenceId = n.Id
                   AND ((d.Channel = 16 AND (o.Channel = 1 OR o.LastError LIKE N'WhatsApp failed%'))   -- a WhatsApp alert that fell back to SMS
                     OR (d.Channel = 8 AND o.Channel = 2 AND (o.LastError IS NULL OR o.LastError NOT LIKE N'WhatsApp failed%')))
                 ORDER BY o.Id) m
    WHERE n.TenantId = @TenantId AND n.CreatedAtUtc >= @FromUtc AND n.CreatedAtUtc < @ToUtc AND (@Type IS NULL OR n.Type = @Type)
    ORDER BY n.Id DESC, d.Channel;
END
GO
-- #endregion

-- #region usp_Notification_GetStockAlertCounts : every tenant's branches with stock to reorder or near expiry (nightly, no tenant)
CREATE OR ALTER PROCEDURE dbo.usp_Notification_GetStockAlertCounts
    @Today DATE, @NearExpiryUntil DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT x.TenantId, x.BranchId, x.BranchName, x.LowStockItems, x.NearExpiryBatches, x.NearExpiryValue
    FROM (
        SELECT b.TenantId, b.Id AS BranchId, CASE WHEN b.NameEn <> N'' THEN b.NameEn ELSE b.NameAr END AS BranchName,
               (SELECT COUNT(*)
                FROM dbo.Items i
                LEFT JOIN dbo.BranchItemSettings bs ON bs.TenantId = i.TenantId AND bs.BranchId = b.Id AND bs.ItemId = i.Id
                OUTER APPLY (SELECT SUM(bt.Quantity) AS Available FROM dbo.Batches bt
                             WHERE bt.TenantId = i.TenantId AND bt.ItemId = i.Id AND bt.BranchId = b.Id AND bt.Status = 1 AND bt.ExpiryDate >= @Today) s
                WHERE i.TenantId = b.TenantId AND i.IsActive = 1 AND ISNULL(bs.IsHidden, 0) = 0 AND ISNULL(bs.MinStock, i.ReorderLevel) > 0
                  AND ISNULL(s.Available, 0) <= ISNULL(bs.MinStock, i.ReorderLevel)) AS LowStockItems,
               (SELECT COUNT(*) FROM dbo.Batches bt
                WHERE bt.TenantId = b.TenantId AND bt.BranchId = b.Id AND bt.Quantity > 0 AND bt.Status = 1
                  AND bt.ExpiryDate >= @Today AND bt.ExpiryDate <= @NearExpiryUntil) AS NearExpiryBatches,
               (SELECT ISNULL(CAST(SUM(bt.Quantity * bt.UnitCost) AS DECIMAL(18,2)), 0) FROM dbo.Batches bt
                WHERE bt.TenantId = b.TenantId AND bt.BranchId = b.Id AND bt.Quantity > 0 AND bt.Status = 1
                  AND bt.ExpiryDate >= @Today AND bt.ExpiryDate <= @NearExpiryUntil) AS NearExpiryValue
        FROM dbo.Branches b
        JOIN dbo.Tenants t ON t.Id = b.TenantId
        WHERE t.Status IN (1, 2, 3) AND b.IsActive = 1
    ) x
    WHERE x.LowStockItems > 0 OR x.NearExpiryBatches > 0
    ORDER BY x.TenantId, x.BranchId;
END
GO
-- #endregion

-- ============================================================================================
-- Integrations and health (INT-11)
-- ============================================================================================

-- #region usp_Integration_Get : one type, or all of the tenant's
CREATE OR ALTER PROCEDURE dbo.usp_Integration_Get
    @TenantId INT, @Type TINYINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TenantId, Type, Provider, ProtectedCredentials, CredentialKeys, ExternalId, IsEnabled, Status, LastSuccessAtUtc, LastFailureAtUtc,
           LastError, ConsecutiveFailures, UpdatedAtUtc
    FROM dbo.Integrations WHERE TenantId = @TenantId AND (@Type IS NULL OR Type = @Type)
    ORDER BY Type;
END
GO
-- #endregion

-- #region usp_Integration_GetByExternalId : every tenant; the pharmacy a provider's callback names (WhatsApp phone number id), enabled or not
CREATE OR ALTER PROCEDURE dbo.usp_Integration_GetByExternalId
    @Type TINYINT, @ExternalId NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TenantId, Type, Provider, ProtectedCredentials, CredentialKeys, ExternalId, IsEnabled, Status, LastSuccessAtUtc,
           LastFailureAtUtc, LastError, ConsecutiveFailures, UpdatedAtUtc
    FROM dbo.Integrations
    WHERE Type = @Type AND ExternalId = @ExternalId;
END
GO
-- #endregion

-- #region usp_Integration_Save : insert or update one provider's settings and health
CREATE OR ALTER PROCEDURE dbo.usp_Integration_Save
    @TenantId INT, @Type TINYINT, @Provider NVARCHAR(50), @ProtectedCredentials NVARCHAR(MAX) = NULL, @CredentialKeys NVARCHAR(300),
    @ExternalId NVARCHAR(100) = NULL, @IsEnabled BIT, @Status TINYINT, @LastSuccessAtUtc DATETIME2(0) = NULL, @LastFailureAtUtc DATETIME2(0) = NULL, @LastError NVARCHAR(300) = NULL,
    @ConsecutiveFailures INT, @UpdatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    MERGE dbo.Integrations WITH (HOLDLOCK) AS t
    USING (SELECT @TenantId AS TenantId, @Type AS Type) AS s ON t.TenantId = s.TenantId AND t.Type = s.Type
    WHEN MATCHED THEN UPDATE SET Provider = @Provider, ProtectedCredentials = @ProtectedCredentials, CredentialKeys = @CredentialKeys,
        ExternalId = @ExternalId, IsEnabled = @IsEnabled, Status = @Status, LastSuccessAtUtc = @LastSuccessAtUtc, LastFailureAtUtc = @LastFailureAtUtc, LastError = @LastError,
        ConsecutiveFailures = @ConsecutiveFailures, UpdatedAtUtc = @UpdatedAtUtc
    WHEN NOT MATCHED THEN INSERT (TenantId, Type, Provider, ProtectedCredentials, CredentialKeys, ExternalId, IsEnabled, Status, LastSuccessAtUtc,
        LastFailureAtUtc, LastError, ConsecutiveFailures, UpdatedAtUtc)
        VALUES (@TenantId, @Type, @Provider, @ProtectedCredentials, @CredentialKeys, @ExternalId, @IsEnabled, @Status, @LastSuccessAtUtc, @LastFailureAtUtc,
        @LastError, @ConsecutiveFailures, @UpdatedAtUtc);
END
GO
-- #endregion

-- #region usp_Integration_GetQueues : the retry queues: waiting, oldest waiting, and given up in the last 24 hours
CREATE OR ALTER PROCEDURE dbo.usp_Integration_GetQueues
    @TenantId INT, @NowUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Since DATETIME2(0) = DATEADD(HOUR, -24, @NowUtc);
    SELECT N'WhatsApp / SMS' AS Queue,
           (SELECT COUNT(*) FROM dbo.OutboundMessages WHERE TenantId = @TenantId AND Status = 1) AS Waiting,
           (SELECT COUNT(*) FROM dbo.OutboundMessages WHERE TenantId = @TenantId AND Status = 3 AND CreatedAtUtc >= @Since) AS FailedLast24Hours,
           (SELECT MIN(CreatedAtUtc) FROM dbo.OutboundMessages WHERE TenantId = @TenantId AND Status = 1) AS OldestWaitingUtc
    UNION ALL
    SELECT N'Webhooks',
           (SELECT COUNT(*) FROM dbo.WebhookDeliveries WHERE TenantId = @TenantId AND Status = 1),
           (SELECT COUNT(*) FROM dbo.WebhookDeliveries WHERE TenantId = @TenantId AND Status = 3 AND CreatedAtUtc >= @Since),
           (SELECT MIN(CreatedAtUtc) FROM dbo.WebhookDeliveries WHERE TenantId = @TenantId AND Status = 1)
    UNION ALL
    SELECT N'e-Receipts (ETA)',
           (SELECT COUNT(*) FROM dbo.EtaDocuments WHERE TenantId = @TenantId AND Status IN (1, 2)),
           (SELECT COUNT(*) FROM dbo.EtaDocuments WHERE TenantId = @TenantId AND Status = 5 AND CreatedAtUtc >= @Since),
           (SELECT MIN(CreatedAtUtc) FROM dbo.EtaDocuments WHERE TenantId = @TenantId AND Status IN (1, 2));
END
GO
-- #endregion

-- ============================================================================================
-- API clients (INT-09)
-- ============================================================================================

-- #region usp_ApiClient_Insert
CREATE OR ALTER PROCEDURE dbo.usp_ApiClient_Insert
    @TenantId INT, @Name NVARCHAR(100), @ClientId NVARCHAR(40), @SecretHash CHAR(64), @Scopes NVARCHAR(200), @IsActive BIT, @CreatedBy INT,
    @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.ApiClients (TenantId, Name, ClientId, SecretHash, Scopes, IsActive, CreatedBy, CreatedAtUtc)
    VALUES (@TenantId, @Name, @ClientId, @SecretHash, @Scopes, @IsActive, @CreatedBy, @CreatedAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_ApiClient_GetByClientId : the token endpoint and the guard (no tenant: the client id is unique)
CREATE OR ALTER PROCEDURE dbo.usp_ApiClient_GetByClientId
    @ClientId NVARCHAR(40)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, Name, ClientId, SecretHash, Scopes, IsActive, CreatedBy, CreatedAtUtc, LastUsedAtUtc
    FROM dbo.ApiClients WHERE ClientId = @ClientId;
END
GO
-- #endregion

-- #region usp_ApiClient_GetMany : one client, or all of the tenant's
CREATE OR ALTER PROCEDURE dbo.usp_ApiClient_GetMany
    @TenantId INT, @Id INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, Name, ClientId, SecretHash, Scopes, IsActive, CreatedBy, CreatedAtUtc, LastUsedAtUtc
    FROM dbo.ApiClients WHERE TenantId = @TenantId AND (@Id IS NULL OR Id = @Id)
    ORDER BY Id;
END
GO
-- #endregion

-- #region usp_ApiClient_Update : revoked, or last used
CREATE OR ALTER PROCEDURE dbo.usp_ApiClient_Update
    @TenantId INT, @Id INT, @IsActive BIT, @LastUsedAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.ApiClients SET IsActive = @IsActive, LastUsedAtUtc = @LastUsedAtUtc WHERE TenantId = @TenantId AND Id = @Id;
END
GO
-- #endregion

-- ============================================================================================
-- Webhooks (INT-09, INT-11)
-- ============================================================================================

-- #region usp_WebhookSubscription_Insert
CREATE OR ALTER PROCEDURE dbo.usp_WebhookSubscription_Insert
    @TenantId INT, @Url NVARCHAR(500), @Events NVARCHAR(300), @ProtectedSecret NVARCHAR(MAX), @IsActive BIT, @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WebhookSubscriptions (TenantId, Url, Events, ProtectedSecret, IsActive, ConsecutiveFailures, CreatedAtUtc)
    VALUES (@TenantId, @Url, @Events, @ProtectedSecret, @IsActive, 0, @CreatedAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_WebhookSubscription_GetMany : one subscription, or all of the tenant's
CREATE OR ALTER PROCEDURE dbo.usp_WebhookSubscription_GetMany
    @TenantId INT, @Id INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, Url, Events, ProtectedSecret, IsActive, ConsecutiveFailures, DisabledReason, CreatedAtUtc
    FROM dbo.WebhookSubscriptions WHERE TenantId = @TenantId AND (@Id IS NULL OR Id = @Id)
    ORDER BY Id;
END
GO
-- #endregion

-- #region usp_WebhookSubscription_Update
CREATE OR ALTER PROCEDURE dbo.usp_WebhookSubscription_Update
    @TenantId INT, @Id INT, @IsActive BIT, @ConsecutiveFailures INT, @DisabledReason NVARCHAR(200) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WebhookSubscriptions SET IsActive = @IsActive, ConsecutiveFailures = @ConsecutiveFailures, DisabledReason = @DisabledReason
    WHERE TenantId = @TenantId AND Id = @Id;
END
GO
-- #endregion

-- #region usp_WebhookDelivery_InsertMany
/* @DeliveriesJson: [{ "SubscriptionId", "Event", "Payload" }] */
CREATE OR ALTER PROCEDURE dbo.usp_WebhookDelivery_InsertMany
    @TenantId INT, @CreatedAtUtc DATETIME2(0), @DeliveriesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WebhookDeliveries (TenantId, SubscriptionId, Event, Payload, Status, Attempts, NextAttemptAtUtc, CreatedAtUtc)
    SELECT @TenantId, j.SubscriptionId, j.Event, j.Payload, 1, 0, @CreatedAtUtc, @CreatedAtUtc
    FROM OPENJSON(@DeliveriesJson) WITH (SubscriptionId INT, Event NVARCHAR(50), Payload NVARCHAR(MAX)) j
    WHERE EXISTS (SELECT 1 FROM dbo.WebhookSubscriptions s WHERE s.Id = j.SubscriptionId AND s.TenantId = @TenantId);
END
GO
-- #endregion

-- #region usp_WebhookDelivery_GetDue : every tenant's due deliveries (background job, no tenant); rows locked by another worker are skipped
CREATE OR ALTER PROCEDURE dbo.usp_WebhookDelivery_GetDue
    @NowUtc DATETIME2(0), @Max INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) Id, TenantId, SubscriptionId, Event, Payload, Status, Attempts, NextAttemptAtUtc, LastStatusCode, LastError, CreatedAtUtc,
           DeliveredAtUtc
    FROM dbo.WebhookDeliveries WITH (UPDLOCK, READPAST)
    WHERE Status = 1 AND NextAttemptAtUtc <= @NowUtc
    ORDER BY NextAttemptAtUtc, Id;
END
GO
-- #endregion

-- #region usp_WebhookDelivery_GetMany : the delivery log, or one delivery
CREATE OR ALTER PROCEDURE dbo.usp_WebhookDelivery_GetMany
    @TenantId INT, @Id BIGINT = NULL, @SubscriptionId INT = NULL, @Status TINYINT = NULL, @Max INT = 100
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) Id, TenantId, SubscriptionId, Event, Payload, Status, Attempts, NextAttemptAtUtc, LastStatusCode, LastError, CreatedAtUtc,
           DeliveredAtUtc
    FROM dbo.WebhookDeliveries
    WHERE TenantId = @TenantId AND (@Id IS NULL OR Id = @Id) AND (@SubscriptionId IS NULL OR SubscriptionId = @SubscriptionId)
      AND (@Status IS NULL OR Status = @Status)
    ORDER BY Id DESC;
END
GO
-- #endregion

-- #region usp_WebhookDelivery_Update
CREATE OR ALTER PROCEDURE dbo.usp_WebhookDelivery_Update
    @TenantId INT, @Id BIGINT, @Status TINYINT, @Attempts INT, @NextAttemptAtUtc DATETIME2(0), @LastStatusCode INT = NULL,
    @LastError NVARCHAR(300) = NULL, @DeliveredAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WebhookDeliveries
    SET Status = @Status, Attempts = @Attempts, NextAttemptAtUtc = @NextAttemptAtUtc, LastStatusCode = @LastStatusCode, LastError = @LastError,
        DeliveredAtUtc = @DeliveredAtUtc
    WHERE TenantId = @TenantId AND Id = @Id;
END
GO
-- #endregion

-- ============================================================================================
-- Public API read models (INT-09); paged with OFFSET, @Take is one more than the page to tell if there is a next one
-- ============================================================================================

-- #region usp_Api_GetItems
CREATE OR ALTER PROCEDURE dbo.usp_Api_GetItems
    @TenantId INT, @Skip INT, @Take INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id, i.Code, i.NameEn, i.NameAr,
           (SELECT STRING_AGG(b.Barcode, N';') FROM dbo.ItemBarcodes b WHERE b.ItemId = i.Id) AS Barcodes,
           i.ScientificName, i.Strength, i.DosageForm, i.StripsPerBox * i.UnitsPerStrip AS UnitsPerBox, i.SellingPrice, i.OfficialPrice, i.VatRate,
           i.IsRxOnly, i.IsActive
    FROM dbo.Items i
    WHERE i.TenantId = @TenantId
    ORDER BY i.Id
    OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
END
GO
-- #endregion

-- #region usp_Api_GetStock : sellable units per branch and item
CREATE OR ALTER PROCEDURE dbo.usp_Api_GetStock
    @TenantId INT, @BranchId INT = NULL, @Today DATE, @Skip INT, @Take INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.BranchId, b.ItemId, i.Code AS ItemCode, SUM(b.Quantity) AS Units, CAST(MIN(b.ExpiryDate) AS DATETIME2(0)) AS NearestExpiry
    FROM dbo.Batches b JOIN dbo.Items i ON i.Id = b.ItemId
    WHERE b.TenantId = @TenantId AND b.Quantity > 0 AND b.Status = 1 AND b.ExpiryDate >= @Today AND (@BranchId IS NULL OR b.BranchId = @BranchId)
    GROUP BY b.BranchId, b.ItemId, i.Code
    ORDER BY b.BranchId, b.ItemId
    OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
END
GO
-- #endregion

-- #region usp_Api_GetSales
CREATE OR ALTER PROCEDURE dbo.usp_Api_GetSales
    @TenantId INT, @FromUtc DATETIME2(0), @ToUtc DATETIME2(0), @BranchId INT = NULL, @Skip INT, @Take INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id, s.BranchId, s.SoldAtUtc, s.Total, s.VatTotal, s.PatientId AS CustomerId,
           (SELECT COUNT(*) FROM dbo.SaleLines l WHERE l.SaleId = s.Id) AS Lines,
           ISNULL((SELECT SUM(r.RefundTotal) FROM dbo.SaleReturns r WHERE r.SaleId = s.Id), 0) AS Returned
    FROM dbo.Sales s
    WHERE s.TenantId = @TenantId AND s.SoldAtUtc >= @FromUtc AND s.SoldAtUtc < @ToUtc AND (@BranchId IS NULL OR s.BranchId = @BranchId)
    ORDER BY s.SoldAtUtc, s.Id
    OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
END
GO
-- #endregion

-- #region usp_Api_GetCustomers : contact details only, never health data; anonymised customers are left out
CREATE OR ALTER PROCEDURE dbo.usp_Api_GetCustomers
    @TenantId INT, @CreatedSinceUtc DATETIME2(0) = NULL, @Skip INT, @Take INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT p.Id, p.FullName, p.Mobile, ISNULL(c.Granted, 0) AS MarketingConsent, p.CreatedAtUtc
    FROM dbo.Patients p
    OUTER APPLY (SELECT TOP (1) pc.Granted FROM dbo.PatientConsents pc
                 WHERE pc.TenantId = p.TenantId AND pc.PatientId = p.Id AND pc.Type = 2 ORDER BY pc.Id DESC) c
    WHERE p.TenantId = @TenantId AND p.IsAnonymised = 0 AND (@CreatedSinceUtc IS NULL OR p.CreatedAtUtc >= @CreatedSinceUtc)
    ORDER BY p.Id
    OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
END
GO
-- #endregion

-- #region usp_Api_GetOrders
CREATE OR ALTER PROCEDURE dbo.usp_Api_GetOrders
    @TenantId INT, @FromUtc DATETIME2(0), @ToUtc DATETIME2(0), @Skip INT, @Take INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT o.Id, o.BranchId,
           CASE o.Channel WHEN 1 THEN N'App' WHEN 2 THEN N'Web' WHEN 3 THEN N'WhatsApp' ELSE N'Phone' END AS Channel,
           CASE o.Status WHEN 1 THEN N'New' WHEN 2 THEN N'Quoted' WHEN 3 THEN N'Confirmed' WHEN 4 THEN N'Preparing' WHEN 5 THEN N'Ready'
                         WHEN 6 THEN N'OutForDelivery' WHEN 7 THEN N'Delivered' ELSE N'Cancelled' END AS Status,
           ISNULL((SELECT SUM(l.LineTotal) FROM dbo.OnlineOrderLines l WHERE l.OrderId = o.Id), 0) + o.DeliveryFee AS Total,
           o.CreatedAtUtc AS PlacedAtUtc
    FROM dbo.OnlineOrders o
    WHERE o.TenantId = @TenantId AND o.CreatedAtUtc >= @FromUtc AND o.CreatedAtUtc < @ToUtc
    ORDER BY o.CreatedAtUtc, o.Id
    OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;
END
GO
-- #endregion

-- ============================================================================================
-- Import wizard (INT-10)
-- ============================================================================================

-- #region usp_Import_GetItemsByCode
/* @CodesJson: ["A1", "B2", ...] */
CREATE OR ALTER PROCEDURE dbo.usp_Import_GetItemsByCode
    @TenantId INT, @CodesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Code, i.Id AS ItemId
    FROM dbo.Items i
    WHERE i.TenantId = @TenantId AND i.Code IN (SELECT CAST(j.value AS NVARCHAR(50)) FROM OPENJSON(@CodesJson) j);
END
GO
-- #endregion

-- #region usp_Import_GetExistingBarcodes
CREATE OR ALTER PROCEDURE dbo.usp_Import_GetExistingBarcodes
    @TenantId INT, @BarcodesJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT DISTINCT b.Barcode
    FROM dbo.ItemBarcodes b
    WHERE b.TenantId = @TenantId AND b.Barcode IN (SELECT CAST(j.value AS NVARCHAR(50)) FROM OPENJSON(@BarcodesJson) j);
END
GO
-- #endregion

-- #region usp_ImportJob_Insert : returns the Id
CREATE OR ALTER PROCEDURE dbo.usp_ImportJob_Insert
    @TenantId INT, @UserId INT, @Kind TINYINT, @FileName NVARCHAR(200), @BranchId INT = NULL, @DryRun BIT, @TotalRows INT, @ValidRows INT,
    @InvalidRows INT, @Imported INT, @ErrorFile VARBINARY(MAX) = NULL, @CreatedAtUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.ImportJobs (TenantId, Kind, FileName, BranchId, DryRun, TotalRows, ValidRows, InvalidRows, Imported, ErrorFile, CreatedBy,
        CreatedAtUtc)
    VALUES (@TenantId, @Kind, @FileName, @BranchId, @DryRun, @TotalRows, @ValidRows, @InvalidRows, @Imported, @ErrorFile, @UserId, @CreatedAtUtc);
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END
GO
-- #endregion

-- #region usp_ImportJob_GetMany : the import history
CREATE OR ALTER PROCEDURE dbo.usp_ImportJob_GetMany
    @TenantId INT, @Max INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) j.Id, j.Kind, j.FileName, j.BranchId, j.DryRun, j.TotalRows, j.ValidRows, j.InvalidRows, j.Imported,
           u.FullName AS CreatedByName, j.CreatedAtUtc
    FROM dbo.ImportJobs j JOIN dbo.Users u ON u.Id = j.CreatedBy
    WHERE j.TenantId = @TenantId
    ORDER BY j.Id DESC;
END
GO
-- #endregion

-- #region usp_ImportJob_GetErrorFile : AC-INT-1, the rejected rows with their reasons
CREATE OR ALTER PROCEDURE dbo.usp_ImportJob_GetErrorFile
    @TenantId INT, @JobId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT N'import-' + CAST(Id AS NVARCHAR(10)) + N'-errors.xlsx' AS FileName, ErrorFile
    FROM dbo.ImportJobs WHERE TenantId = @TenantId AND Id = @JobId AND ErrorFile IS NOT NULL;
END
GO
-- #endregion
