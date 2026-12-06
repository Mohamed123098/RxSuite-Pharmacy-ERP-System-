/* Demand forecasting and reorder suggestions (BRD 8.15). The forecasting itself runs in the application
   (RxSuite.Domain.Forecasting); these procedures read the history and context it needs and save what it
   produced. Weeks start on Saturday (2000-01-01 was a Saturday, so it anchors the week arithmetic
   whatever @@DATEFIRST is). Times in JSON are text, 'yyyy-MM-dd' or 'yyyy-MM-ddTHH:mm:ss' (UTC). */

-- ============================================================================================
-- Reading for a run (explicit tenant: the nightly job has no user)
-- ============================================================================================

-- #region usp_Forecast_GetWeeklySales : units per item and Saturday week, net of returns; ward issues count as demand
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_GetWeeklySales
    @TenantId INT, @BranchId INT, @FromUtc DATETIME2(0), @ToUtc DATETIME2(0), @ItemId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    WITH d AS
    (
        SELECT l.ItemId, CAST(s.SoldAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE) AS Day,
               CAST(l.Quantity * l.BaseUnitsPerUnit AS DECIMAL(18,2)) AS Units
        FROM dbo.Sales s JOIN dbo.SaleLines l ON l.SaleId = s.Id
        WHERE s.TenantId = @TenantId AND s.BranchId = @BranchId AND s.SoldAtUtc >= @FromUtc AND s.SoldAtUtc < @ToUtc
          AND (@ItemId IS NULL OR l.ItemId = @ItemId)
        UNION ALL
        SELECT l.ItemId, CAST(r.ReturnedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE),
               -CAST(rl.Quantity * l.BaseUnitsPerUnit AS DECIMAL(18,2))
        FROM dbo.SaleReturns r
        JOIN dbo.SaleReturnLines rl ON rl.SaleReturnId = r.Id
        JOIN dbo.SaleLines l ON l.SaleId = r.SaleId AND l.LineNumber = rl.LineNumber
        WHERE r.TenantId = @TenantId AND r.BranchId = @BranchId AND r.ReturnedAtUtc >= @FromUtc AND r.ReturnedAtUtc < @ToUtc
          AND (@ItemId IS NULL OR l.ItemId = @ItemId)
        UNION ALL
        -- a hospital pharmacy's demand is also what it sends to the wards (9 WardIssue, 10 WardReturn)
        SELECT m.ItemId, CAST(m.CreatedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATE), -CAST(m.Quantity AS DECIMAL(18,2))
        FROM dbo.StockMovements m
        WHERE m.TenantId = @TenantId AND m.BranchId = @BranchId AND m.Type IN (9, 10) AND m.CreatedAtUtc >= @FromUtc AND m.CreatedAtUtc < @ToUtc
          AND (@ItemId IS NULL OR m.ItemId = @ItemId)
    )
    SELECT ItemId, DATEADD(DAY, 7 * (DATEDIFF(DAY, '20000101', Day) / 7), CAST('20000101' AS DATE)) AS WeekStart, SUM(Units) AS Units
    FROM d
    GROUP BY ItemId, DATEADD(DAY, 7 * (DATEDIFF(DAY, '20000101', Day) / 7), CAST('20000101' AS DATE))
    ORDER BY ItemId, WeekStart;
END
GO
-- #endregion

-- #region usp_Forecast_GetItemContext : each active item with stock, levels, sales value, supplier and terms
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_GetItemContext
    @TenantId INT, @BranchId INT, @Today DATE, @SalesFromUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id AS ItemId, CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END AS ItemName,
           CASE WHEN LEN(dr.AtcCode) >= 3 THEN LEFT(dr.AtcCode, 3) WHEN i.IsRxOnly = 1 THEN N'RX' ELSE N'OTC' END AS CategoryKey,
           i.StripsPerBox * i.UnitsPerStrip AS UnitsPerBox,
           ISNULL(st.OnHand, 0) AS OnHandUnits, ISNULL(po.OnOrder, 0) AS OnOrderUnits, ISNULL(st.Value, 0) AS StockValue,
           ISNULL(bs.MinStock, NULLIF(i.ReorderLevel, 0)) AS MinStock, bs.MaxStock,
           ISNULL(sl.SalesValue, 0) AS SalesValue, sl.LastSoldAtUtc,
           sup.SupplierId, t.LeadTimeDays, t.MinOrderBoxes, lc.CostPerBox AS LastCostPerBox
    FROM dbo.Items i
    LEFT JOIN dbo.Drugs dr ON dr.Id = i.DrugId
    LEFT JOIN dbo.BranchItemSettings bs ON bs.TenantId = i.TenantId AND bs.BranchId = @BranchId AND bs.ItemId = i.Id
    OUTER APPLY (SELECT SUM(b.Quantity) AS OnHand, CAST(SUM(b.Quantity * b.UnitCost) AS DECIMAL(18,2)) AS Value
                 FROM dbo.Batches b
                 WHERE b.TenantId = i.TenantId AND b.BranchId = @BranchId AND b.ItemId = i.Id AND b.Status = 1 AND b.ExpiryDate >= @Today) st
    OUTER APPLY (SELECT SUM(pl.QuantityBoxes - pl.ReceivedBoxes) * i.StripsPerBox * i.UnitsPerStrip AS OnOrder   -- boxes on order, in units
                 FROM dbo.PurchaseOrderLines pl JOIN dbo.PurchaseOrders p ON p.Id = pl.PurchaseOrderId
                 WHERE p.TenantId = i.TenantId AND p.BranchId = @BranchId AND pl.ItemId = i.Id AND p.Status IN (2, 3, 4, 5)
                   AND pl.QuantityBoxes > pl.ReceivedBoxes) po
    OUTER APPLY (SELECT SUM(l.LineTotal) AS SalesValue, MAX(s.SoldAtUtc) AS LastSoldAtUtc
                 FROM dbo.Sales s JOIN dbo.SaleLines l ON l.SaleId = s.Id
                 WHERE s.TenantId = i.TenantId AND s.BranchId = @BranchId AND l.ItemId = i.Id AND s.SoldAtUtc >= @SalesFromUtc) sl
    OUTER APPLY (SELECT TOP (1) x.SupplierId FROM
                    (SELECT t2.SupplierId, 0 AS Rank_, NULL AS ReceivedAtUtc FROM dbo.SupplierItemTerms t2
                     WHERE t2.TenantId = i.TenantId AND t2.ItemId = i.Id AND t2.IsPreferred = 1
                     UNION ALL
                     SELECT g.SupplierId, 1, g.ReceivedAtUtc FROM dbo.GoodsReceipts g JOIN dbo.GoodsReceiptLines gl ON gl.GoodsReceiptId = g.Id
                     WHERE g.TenantId = i.TenantId AND gl.ItemId = i.Id) x
                 ORDER BY x.Rank_, x.ReceivedAtUtc DESC) sup
    LEFT JOIN dbo.SupplierItemTerms t ON t.SupplierId = sup.SupplierId AND t.ItemId = i.Id
    OUTER APPLY (SELECT TOP (1) gl.CostPerBox FROM dbo.GoodsReceipts g JOIN dbo.GoodsReceiptLines gl ON gl.GoodsReceiptId = g.Id
                 WHERE g.TenantId = i.TenantId AND gl.ItemId = i.Id ORDER BY g.ReceivedAtUtc DESC, g.Id DESC) lc
    WHERE i.TenantId = @TenantId AND i.IsActive = 1 AND ISNULL(bs.IsHidden, 0) = 0;
END
GO
-- #endregion

-- #region usp_Forecast_GetDecisions : decided suggestions since a time (AI-06 feedback)
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_GetDecisions
    @TenantId INT, @BranchId INT, @SinceUtc DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ItemId, SuggestedBoxes, FinalBoxes, Status, DecidedAtUtc
    FROM dbo.ReorderSuggestions
    WHERE TenantId = @TenantId AND BranchId = @BranchId AND DecidedAtUtc >= @SinceUtc AND Status IN (2, 3, 4, 5)
    ORDER BY ItemId, DecidedAtUtc;
END
GO
-- #endregion

-- #region usp_Forecast_GetBranchesDue : the nightly job's branches (active tenants, dispensing, no run since)
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_GetBranchesDue
    @NoRunSinceUtc DATETIME2(0), @Max INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) b.TenantId, b.Id AS BranchId
    FROM dbo.Branches b
    JOIN dbo.Tenants t ON t.Id = b.TenantId
    WHERE t.Status IN (1, 2, 3) AND b.IsActive = 1 AND b.Type <> 2
      AND NOT EXISTS (SELECT 1 FROM dbo.ForecastRuns r WHERE r.TenantId = b.TenantId AND r.BranchId = b.Id AND r.RunAtUtc >= @NoRunSinceUtc)
    ORDER BY b.TenantId, b.Id;
END
GO
-- #endregion

-- ============================================================================================
-- Saving a run
-- ============================================================================================

-- #region usp_Forecast_SaveRun : the run, its forecasts and analysis (replacing the last), and the new suggestions
/* @ForecastsJson:   [{ "ItemId", "Method", "WeekStart", "Quantity", "Low", "High", "SeasonalFactor", "Events" }]
   @StatsJson:       [{ "ItemId", "ItemName", "Method", "WeeksOfHistory", "AverageWeekly", "Cv", "Mape", "Wape", "Abc", "Xyz", "IsDead",
                        "IsSlow", "DaysOfCover", "OnHandUnits", "StockValue", "SalesValue", "LastSoldAt" }]
   @SuggestionsJson: [{ "ItemId", "ItemName", "SupplierId", "Basis", "ForecastUnits", "SafetyStockUnits", "OnHandUnits", "OnOrderUnits",
                        "UnitsPerBox", "SuggestedBoxes", "UnitCost", "ReasonEn", "ReasonAr" }]
   Undecided suggestions of earlier runs expire: the new run has looked at the same items again. */
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_SaveRun
    @TenantId INT, @BranchId INT, @RunAtUtc DATETIME2(0), @ModelVersion NVARCHAR(30), @Basis TINYINT, @WeeksOfHistory INT, @HorizonWeeks INT,
    @ItemsForecast INT, @Suggestions INT, @Wape DECIMAL(9,1) = NULL,
    @ForecastsJson NVARCHAR(MAX), @StatsJson NVARCHAR(MAX), @SuggestionsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.ForecastRuns (TenantId, BranchId, RunAtUtc, ModelVersion, Basis, WeeksOfHistory, HorizonWeeks, ItemsForecast, Suggestions, Wape)
    VALUES (@TenantId, @BranchId, @RunAtUtc, @ModelVersion, @Basis, @WeeksOfHistory, @HorizonWeeks, @ItemsForecast, @Suggestions, @Wape);
    DECLARE @RunId INT = CAST(SCOPE_IDENTITY() AS INT);

    DELETE FROM dbo.Forecasts WHERE TenantId = @TenantId AND BranchId = @BranchId;
    INSERT INTO dbo.Forecasts (TenantId, BranchId, ItemId, WeekStart, Quantity, Low, High, SeasonalFactor, Events, Method, ModelVersion, RunId)
    SELECT @TenantId, @BranchId, j.ItemId, CONVERT(DATE, j.WeekStart, 23), j.Quantity, j.Low, j.High, j.SeasonalFactor, j.Events, j.Method,
           @ModelVersion, @RunId
    FROM OPENJSON(@ForecastsJson)
    WITH (ItemId INT, Method TINYINT, WeekStart NVARCHAR(10), Quantity DECIMAL(18,2), Low DECIMAL(18,2), High DECIMAL(18,2),
          SeasonalFactor DECIMAL(9,3), Events NVARCHAR(100)) j;

    DELETE FROM dbo.ForecastItemStats WHERE TenantId = @TenantId AND BranchId = @BranchId;
    INSERT INTO dbo.ForecastItemStats (TenantId, BranchId, ItemId, RunId, ItemName, Method, WeeksOfHistory, AverageWeekly, Cv, Mape, Wape, Abc, Xyz,
        IsDead, IsSlow, DaysOfCover, OnHandUnits, StockValue, SalesValue, LastSoldAtUtc)
    SELECT @TenantId, @BranchId, j.ItemId, @RunId, j.ItemName, j.Method, j.WeeksOfHistory, j.AverageWeekly, j.Cv, j.Mape, j.Wape, j.Abc, j.Xyz,
           j.IsDead, j.IsSlow, j.DaysOfCover, j.OnHandUnits, j.StockValue, j.SalesValue, CONVERT(DATETIME2(0), j.LastSoldAt, 126)
    FROM OPENJSON(@StatsJson)
    WITH (ItemId INT, ItemName NVARCHAR(200), Method TINYINT, WeeksOfHistory INT, AverageWeekly DECIMAL(18,2), Cv DECIMAL(9,3), Mape DECIMAL(9,1),
          Wape DECIMAL(9,1), Abc TINYINT, Xyz TINYINT, IsDead BIT, IsSlow BIT, DaysOfCover DECIMAL(18,1), OnHandUnits INT, StockValue DECIMAL(18,2),
          SalesValue DECIMAL(18,2), LastSoldAt NVARCHAR(19)) j;

    UPDATE dbo.ReorderSuggestions SET Status = 6 WHERE TenantId = @TenantId AND BranchId = @BranchId AND Status = 1;
    INSERT INTO dbo.ReorderSuggestions (TenantId, BranchId, ItemId, ItemName, SupplierId, Basis, ForecastUnits, SafetyStockUnits, OnHandUnits,
        OnOrderUnits, UnitsPerBox, SuggestedBoxes, UnitCost, ReasonEn, ReasonAr, ModelVersion, Status, CreatedAtUtc)
    SELECT @TenantId, @BranchId, j.ItemId, j.ItemName, j.SupplierId, j.Basis, j.ForecastUnits, j.SafetyStockUnits, j.OnHandUnits, j.OnOrderUnits,
           j.UnitsPerBox, j.SuggestedBoxes, j.UnitCost, j.ReasonEn, j.ReasonAr, @ModelVersion, 1, @RunAtUtc
    FROM OPENJSON(@SuggestionsJson)
    WITH (ItemId INT, ItemName NVARCHAR(200), SupplierId INT, Basis TINYINT, ForecastUnits DECIMAL(18,2), SafetyStockUnits DECIMAL(18,2),
          OnHandUnits INT, OnOrderUnits INT, UnitsPerBox INT, SuggestedBoxes INT, UnitCost DECIMAL(18,2), ReasonEn NVARCHAR(600),
          ReasonAr NVARCHAR(600)) j
    -- an item already accepted or edited and not yet ordered is not suggested again
    WHERE NOT EXISTS (SELECT 1 FROM dbo.ReorderSuggestions o WHERE o.TenantId = @TenantId AND o.BranchId = @BranchId AND o.ItemId = j.ItemId
                      AND o.Status IN (2, 3));

    SELECT @RunId;
END
GO
-- #endregion

-- ============================================================================================
-- Screens
-- ============================================================================================

-- #region usp_Forecast_GetLastRun
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_GetLastRun
    @TenantId INT, @BranchId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1) Id, RunAtUtc, ModelVersion, Basis, WeeksOfHistory, HorizonWeeks, ItemsForecast, Suggestions, Wape
    FROM dbo.ForecastRuns WHERE TenantId = @TenantId AND BranchId = @BranchId
    ORDER BY RunAtUtc DESC, Id DESC;
END
GO
-- #endregion

-- #region usp_Forecast_GetItemWeeks : the item's forecast weeks with the range
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_GetItemWeeks
    @TenantId INT, @BranchId INT, @ItemId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT WeekStart, Quantity, Low, High, SeasonalFactor, Events
    FROM dbo.Forecasts WHERE TenantId = @TenantId AND BranchId = @BranchId AND ItemId = @ItemId
    ORDER BY WeekStart;
END
GO
-- #endregion

-- #region usp_Forecast_GetStats : the analysis of the branch's items (or one item)
CREATE OR ALTER PROCEDURE dbo.usp_Forecast_GetStats
    @TenantId INT, @BranchId INT, @ItemId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ItemId, ItemName, Method, WeeksOfHistory, AverageWeekly, Cv, Mape, Wape, Abc, Xyz, IsDead, IsSlow, DaysOfCover, OnHandUnits, StockValue,
           SalesValue, LastSoldAtUtc
    FROM dbo.ForecastItemStats
    WHERE TenantId = @TenantId AND BranchId = @BranchId AND (@ItemId IS NULL OR ItemId = @ItemId)
    ORDER BY SalesValue DESC;
END
GO
-- #endregion

-- #region usp_ReorderSuggestion_GetMany : open suggestions of a branch, or the branch's last 30 days, or by ids
/* @IdsJson: [1, 2, ...] */
CREATE OR ALTER PROCEDURE dbo.usp_ReorderSuggestion_GetMany
    @TenantId INT, @BranchId INT = NULL, @IdsJson NVARCHAR(MAX) = NULL, @OpenOnly BIT = 1, @SinceUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, TenantId, BranchId, ItemId, ItemName, SupplierId, Basis, ForecastUnits, SafetyStockUnits, OnHandUnits, OnOrderUnits, UnitsPerBox,
           SuggestedBoxes, UnitCost, ReasonEn, ReasonAr, ModelVersion, Status, FinalBoxes, DecidedBy, DecidedAtUtc, DecisionNote, PurchaseOrderId,
           CreatedAtUtc
    FROM dbo.ReorderSuggestions
    WHERE TenantId = @TenantId
      AND (@BranchId IS NULL OR BranchId = @BranchId)
      AND (@IdsJson IS NULL OR Id IN (SELECT CAST(j.value AS INT) FROM OPENJSON(@IdsJson) j))
      AND (@IdsJson IS NOT NULL OR (@OpenOnly = 1 AND Status IN (1, 2, 3)) OR (@OpenOnly = 0 AND CreatedAtUtc >= @SinceUtc))
    ORDER BY Id;
END
GO
-- #endregion

-- #region usp_ReorderSuggestion_UpdateMany : decisions, supplier changes and the purchase order
/* @SuggestionsJson: [{ "Id", "Status", "SupplierId", "UnitCost", "FinalBoxes", "DecidedBy", "DecidedAt", "DecisionNote", "PurchaseOrderId" }] */
CREATE OR ALTER PROCEDURE dbo.usp_ReorderSuggestion_UpdateMany
    @TenantId INT, @SuggestionsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE s
    SET Status = j.Status, SupplierId = j.SupplierId, UnitCost = j.UnitCost, FinalBoxes = j.FinalBoxes, DecidedBy = j.DecidedBy,
        DecidedAtUtc = CONVERT(DATETIME2(0), j.DecidedAt, 126), DecisionNote = j.DecisionNote, PurchaseOrderId = j.PurchaseOrderId
    FROM dbo.ReorderSuggestions s
    JOIN OPENJSON(@SuggestionsJson)
         WITH (Id INT, Status TINYINT, SupplierId INT, UnitCost DECIMAL(18,2), FinalBoxes INT, DecidedBy INT, DecidedAt NVARCHAR(19),
               DecisionNote NVARCHAR(300), PurchaseOrderId INT) j ON j.Id = s.Id
    WHERE s.TenantId = @TenantId;
END
GO
-- #endregion

-- #region usp_SupplierItemTerms_Upsert : a supplier's terms for an item; preferring one supplier un-prefers the others
CREATE OR ALTER PROCEDURE dbo.usp_SupplierItemTerms_Upsert
    @TenantId INT, @SupplierId INT, @ItemId INT, @LeadTimeDays INT, @MinOrderBoxes INT, @IsPreferred BIT
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Suppliers WHERE TenantId = @TenantId AND Id = @SupplierId)
        THROW 50090, 'The supplier does not exist.', 1;

    IF @IsPreferred = 1
        UPDATE dbo.SupplierItemTerms SET IsPreferred = 0 WHERE TenantId = @TenantId AND ItemId = @ItemId AND SupplierId <> @SupplierId;

    MERGE dbo.SupplierItemTerms AS t
    USING (SELECT @SupplierId AS SupplierId, @ItemId AS ItemId) AS s ON t.SupplierId = s.SupplierId AND t.ItemId = s.ItemId
    WHEN MATCHED THEN UPDATE SET LeadTimeDays = @LeadTimeDays, MinOrderBoxes = @MinOrderBoxes, IsPreferred = @IsPreferred
    WHEN NOT MATCHED THEN INSERT (TenantId, SupplierId, ItemId, LeadTimeDays, MinOrderBoxes, IsPreferred)
         VALUES (@TenantId, @SupplierId, @ItemId, @LeadTimeDays, @MinOrderBoxes, @IsPreferred);
END
GO
-- #endregion
