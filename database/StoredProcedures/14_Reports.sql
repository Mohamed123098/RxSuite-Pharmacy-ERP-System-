/* Reports (BRD 8.14): the owner's dashboard (REP-01/02), the report library (REP-03 to REP-06) and the
   scheduled summary (REP-08).

   BR-REP-1: every query takes @BranchIdsJson, the branches the user may see, worked out by the
   application ([1,2]); NULL means every branch of the tenant (a scheduled report of the whole chain).
   BR-REP-2: profit = sales without VAT - the cost of the batches sold, recorded on SaleLineBatches at
   the time of sale; a return gives back its share of that cost.
   Business days and hours are Cairo time ('Egypt Standard Time').

   Every library report (usp_Report_Lib_*) takes the same parameters, so the application can run any of
   them from its catalogue; each one uses the parameters it needs. */

-- ============================================================================================
-- Shared facts
-- ============================================================================================

-- #region fn_Report_Branches : the branches in scope
CREATE OR ALTER FUNCTION dbo.fn_Report_Branches (@TenantId INT, @BranchIdsJson NVARCHAR(MAX))
RETURNS TABLE
AS
RETURN
    SELECT b.Id, CASE WHEN b.NameEn <> N'' THEN b.NameEn ELSE b.NameAr END AS BranchName, b.Type
    FROM dbo.Branches b
    WHERE b.TenantId = @TenantId
      AND (@BranchIdsJson IS NULL OR b.Id IN (SELECT CAST(j.value AS INT) FROM OPENJSON(@BranchIdsJson) j));
GO
-- #endregion

-- #region fn_Report_SaleLines : one row per receipt line sold in the window, with its cost (BR-REP-2)
CREATE OR ALTER FUNCTION dbo.fn_Report_SaleLines (@TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0), @ToUtc DATETIME2(0))
RETURNS TABLE
AS
RETURN
    SELECT s.Id AS SaleId, s.BranchId, br.BranchName, s.CashierId, u.FullName AS CashierName, s.PatientId,
           ISNULL(p.FullName, N'Walk-in') AS CustomerName, s.SoldAtUtc,
           CAST(s.SoldAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATETIME2(0)) AS LocalTime,
           l.ItemId, l.ItemName,
           CASE WHEN i.ControlSchedule > 0 THEN N'Controlled' WHEN i.IsRxOnly = 1 THEN N'Prescription' ELSE N'OTC' END AS Category,
           l.Quantity * l.BaseUnitsPerUnit AS Units,
           l.LineTotal AS Gross,
           l.VatAmount AS Vat,
           CAST(l.Quantity * l.UnitPrice - l.LineTotal AS DECIMAL(18,2)) AS Discount,
           CAST(ISNULL(c.Cost, 0) AS DECIMAL(18,2)) AS Cost
    FROM dbo.Sales s
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = s.BranchId
    JOIN dbo.SaleLines l ON l.SaleId = s.Id
    JOIN dbo.Items i ON i.Id = l.ItemId
    LEFT JOIN dbo.Users u ON u.Id = s.CashierId
    LEFT JOIN dbo.Patients p ON p.Id = s.PatientId
    OUTER APPLY (SELECT SUM(b.Quantity * b.UnitCost) AS Cost
                 FROM dbo.SaleLineBatches b WHERE b.SaleId = l.SaleId AND b.LineNumber = l.LineNumber) c
    WHERE s.TenantId = @TenantId AND s.SoldAtUtc >= @FromUtc AND s.SoldAtUtc < @ToUtc;
GO
-- #endregion

-- #region fn_Report_ReturnLines : one row per line returned in the window, with the cost it gives back
CREATE OR ALTER FUNCTION dbo.fn_Report_ReturnLines (@TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0), @ToUtc DATETIME2(0))
RETURNS TABLE
AS
RETURN
    SELECT r.Id AS ReturnId, r.SaleId, r.BranchId, br.BranchName, r.CashierId, u.FullName AS CashierName, s.PatientId,
           ISNULL(p.FullName, N'Walk-in') AS CustomerName, r.ReturnedAtUtc,
           CAST(r.ReturnedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATETIME2(0)) AS LocalTime,
           l.ItemId, l.ItemName,
           CASE WHEN i.ControlSchedule > 0 THEN N'Controlled' WHEN i.IsRxOnly = 1 THEN N'Prescription' ELSE N'OTC' END AS Category,
           rl.Quantity * l.BaseUnitsPerUnit AS Units,
           rl.RefundAmount AS Refund,
           CAST(rl.RefundAmount * l.VatRate / (1 + l.VatRate) AS DECIMAL(18,2)) AS Vat,
           CAST(rl.Quantity * l.BaseUnitsPerUnit * ISNULL(c.UnitCost, 0) AS DECIMAL(18,2)) AS Cost,
           r.Reason, rl.IsResaleable
    FROM dbo.SaleReturns r
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = r.BranchId
    JOIN dbo.SaleReturnLines rl ON rl.SaleReturnId = r.Id
    JOIN dbo.Sales s ON s.Id = r.SaleId
    JOIN dbo.SaleLines l ON l.SaleId = r.SaleId AND l.LineNumber = rl.LineNumber
    JOIN dbo.Items i ON i.Id = l.ItemId
    LEFT JOIN dbo.Users u ON u.Id = r.CashierId
    LEFT JOIN dbo.Patients p ON p.Id = s.PatientId
    OUTER APPLY (SELECT SUM(b.Quantity * b.UnitCost) / NULLIF(SUM(b.Quantity), 0) AS UnitCost
                 FROM dbo.SaleLineBatches b WHERE b.SaleId = l.SaleId AND b.LineNumber = l.LineNumber) c
    WHERE r.TenantId = @TenantId AND r.ReturnedAtUtc >= @FromUtc AND r.ReturnedAtUtc < @ToUtc;
GO
-- #endregion

-- #region fn_Report_Stock : sellable stock per branch and item, at cost and at the shelf price
CREATE OR ALTER FUNCTION dbo.fn_Report_Stock (@TenantId INT, @BranchIdsJson NVARCHAR(MAX), @Today DATE)
RETURNS TABLE
AS
RETURN
    SELECT b.BranchId, br.BranchName, b.ItemId, i.Code, CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END AS ItemName,
           SUM(b.Quantity) AS Units, MIN(b.ExpiryDate) AS NearestExpiry,
           CAST(SUM(b.Quantity * b.UnitCost) AS DECIMAL(18,2)) AS CostValue,
           CAST(SUM(b.Quantity) * MAX(ISNULL(bs.SellingPrice, i.SellingPrice)) / MAX(i.StripsPerBox * i.UnitsPerStrip) AS DECIMAL(18,2)) AS RetailValue
    FROM dbo.Batches b
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = b.BranchId
    JOIN dbo.Items i ON i.Id = b.ItemId
    LEFT JOIN dbo.BranchItemSettings bs ON bs.TenantId = b.TenantId AND bs.BranchId = b.BranchId AND bs.ItemId = b.ItemId
    WHERE b.TenantId = @TenantId AND b.Quantity > 0 AND b.Status = 1 AND b.ExpiryDate >= @Today
    GROUP BY b.BranchId, br.BranchName, b.ItemId, i.Code, i.NameEn, i.NameAr;
GO
-- #endregion

-- ============================================================================================
-- Dashboard (REP-01, REP-02) and the scheduled summary (REP-08)
-- ============================================================================================

-- #region usp_Report_Dashboard : result sets 1 today and month to date, 2 today by hour, 3 top 10 items of the month,
--                                4 branches of the month, 5 alerts
CREATE OR ALTER PROCEDURE dbo.usp_Report_Dashboard
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @TodayFromUtc DATETIME2(0), @TodayToUtc DATETIME2(0), @MonthFromUtc DATETIME2(0),
    @Today DATE, @NearExpiryUntil DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT * INTO #Sold FROM dbo.fn_Report_SaleLines(@TenantId, @BranchIdsJson, @MonthFromUtc, @TodayToUtc);
    SELECT * INTO #Returned FROM dbo.fn_Report_ReturnLines(@TenantId, @BranchIdsJson, @MonthFromUtc, @TodayToUtc);

    -- 1. KPIs
    SELECT k.Period,
           ISNULL((SELECT SUM(Gross) FROM #Sold WHERE SoldAtUtc >= k.FromUtc), 0) AS Sales,
           ISNULL((SELECT SUM(Refund) FROM #Returned WHERE ReturnedAtUtc >= k.FromUtc), 0) AS Returns,
           ISNULL((SELECT SUM(Gross - Vat) FROM #Sold WHERE SoldAtUtc >= k.FromUtc), 0)
             - ISNULL((SELECT SUM(Refund - Vat) FROM #Returned WHERE ReturnedAtUtc >= k.FromUtc), 0) AS NetSales,
           ISNULL((SELECT SUM(Cost) FROM #Sold WHERE SoldAtUtc >= k.FromUtc), 0)
             - ISNULL((SELECT SUM(Cost) FROM #Returned WHERE ReturnedAtUtc >= k.FromUtc), 0) AS Cost,
           (SELECT COUNT(DISTINCT SaleId) FROM #Sold WHERE SoldAtUtc >= k.FromUtc) AS Transactions
    FROM (VALUES (N'Today', @TodayFromUtc), (N'Month', @MonthFromUtc)) k (Period, FromUtc);

    -- 2. Today by Cairo hour
    SELECT DATEPART(HOUR, LocalTime) AS Hour, SUM(Gross) AS Sales, COUNT(DISTINCT SaleId) AS Transactions
    FROM #Sold WHERE SoldAtUtc >= @TodayFromUtc
    GROUP BY DATEPART(HOUR, LocalTime)
    ORDER BY Hour;

    -- 3. Top 10 items of the month by sales
    SELECT TOP (10) ItemId, MAX(ItemName) AS ItemName, SUM(Units) AS Units, SUM(Gross) AS Sales, SUM(Gross - Vat - Cost) AS Profit
    FROM #Sold
    GROUP BY ItemId
    ORDER BY Sales DESC;

    -- 4. Branches of the month
    SELECT br.Id AS BranchId, br.BranchName, ISNULL(x.Sales, 0) AS Sales, ISNULL(x.Profit, 0) AS Profit, ISNULL(x.Transactions, 0) AS Transactions
    FROM dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br
    OUTER APPLY (SELECT SUM(Gross) AS Sales, SUM(Gross - Vat - Cost) AS Profit, COUNT(DISTINCT SaleId) AS Transactions
                 FROM #Sold WHERE BranchId = br.Id) x
    WHERE br.Type <> 2
    ORDER BY Sales DESC;

    -- 5. Alerts
    EXEC dbo.usp_Report_Alerts @TenantId, @BranchIdsJson, @Today, @NearExpiryUntil;
END
GO
-- #endregion

-- #region usp_Report_Alerts : stock value, near expiry, low stock, ETA documents to fix, insurance not yet paid
CREATE OR ALTER PROCEDURE dbo.usp_Report_Alerts
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @Today DATE, @NearExpiryUntil DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        (SELECT ISNULL(SUM(CostValue), 0) FROM dbo.fn_Report_Stock(@TenantId, @BranchIdsJson, @Today)) AS StockValue,
        (SELECT ISNULL(CAST(SUM(b.Quantity * b.UnitCost) AS DECIMAL(18,2)), 0)
         FROM dbo.Batches b JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = b.BranchId
         WHERE b.TenantId = @TenantId AND b.Quantity > 0 AND b.ExpiryDate >= @Today AND b.ExpiryDate <= @NearExpiryUntil) AS NearExpiryValue,
        (SELECT COUNT(*)
         FROM dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br
         JOIN dbo.Items i ON i.TenantId = @TenantId AND i.IsActive = 1
         LEFT JOIN dbo.BranchItemSettings bs ON bs.TenantId = i.TenantId AND bs.BranchId = br.Id AND bs.ItemId = i.Id
         OUTER APPLY (SELECT SUM(b.Quantity) AS Available FROM dbo.Batches b
                      WHERE b.TenantId = i.TenantId AND b.ItemId = i.Id AND b.BranchId = br.Id AND b.Status = 1 AND b.ExpiryDate >= @Today) s
         WHERE br.Type <> 2 AND ISNULL(bs.IsHidden, 0) = 0 AND ISNULL(bs.MinStock, i.ReorderLevel) > 0
           AND ISNULL(s.Available, 0) <= ISNULL(bs.MinStock, i.ReorderLevel)) AS LowStockItems,
        (SELECT COUNT(*) FROM dbo.EtaDocuments d JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = d.BranchId
         WHERE d.TenantId = @TenantId AND d.Status IN (1, 2, 3, 5)) AS EtaPending,  -- draft, queued, submitted, invalid
        (SELECT ISNULL(SUM(x.InsurerShare - x.PaidAmount - x.RejectedAmount), 0)
         FROM dbo.InsuranceSales x JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = x.BranchId
         WHERE x.TenantId = @TenantId AND x.Status IN (1, 2, 4)) AS InsuranceOutstanding;
END
GO
-- #endregion

-- #region usp_Report_Summary : the scheduled summary of a period (AC-REP-1); result sets 1 figures, 2 top item, 3 alerts
CREATE OR ALTER PROCEDURE dbo.usp_Report_Summary
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX) = NULL, @FromUtc DATETIME2(0), @ToUtc DATETIME2(0), @Today DATE, @NearExpiryUntil DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT * INTO #Sold FROM dbo.fn_Report_SaleLines(@TenantId, @BranchIdsJson, @FromUtc, @ToUtc);
    SELECT * INTO #Returned FROM dbo.fn_Report_ReturnLines(@TenantId, @BranchIdsJson, @FromUtc, @ToUtc);

    SELECT ISNULL((SELECT SUM(Gross) FROM #Sold), 0) AS Sales,
           ISNULL((SELECT SUM(Refund) FROM #Returned), 0) AS Returns,
           ISNULL((SELECT SUM(Gross - Vat) FROM #Sold), 0) - ISNULL((SELECT SUM(Refund - Vat) FROM #Returned), 0) AS NetSales,
           ISNULL((SELECT SUM(Cost) FROM #Sold), 0) - ISNULL((SELECT SUM(Cost) FROM #Returned), 0) AS Cost,
           (SELECT COUNT(DISTINCT SaleId) FROM #Sold) AS Transactions,
           ISNULL((SELECT SUM(Discount) FROM #Sold), 0) AS Discounts;

    SELECT TOP (1) MAX(ItemName) AS ItemName, SUM(Units) AS Units, SUM(Gross) AS Sales
    FROM #Sold GROUP BY ItemId ORDER BY Sales DESC;

    EXEC dbo.usp_Report_Alerts @TenantId, @BranchIdsJson, @Today, @NearExpiryUntil;
END
GO
-- #endregion

-- ============================================================================================
-- Report library: sales (REP-03)
-- ============================================================================================

-- #region usp_Report_Lib_Sales : sales by item, category, cashier, branch, hour, day or customer, net of returns
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Sales
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    WITH f AS
    (
        SELECT CASE @GroupBy WHEN 'category' THEN Category WHEN 'cashier' THEN CashierName WHEN 'branch' THEN BranchName
                             WHEN 'hour' THEN RIGHT('0' + CAST(DATEPART(HOUR, LocalTime) AS VARCHAR(2)), 2) + ':00'
                             WHEN 'day' THEN CONVERT(NVARCHAR(10), CAST(LocalTime AS DATE), 23)
                             WHEN 'customer' THEN CustomerName ELSE ItemName END AS GroupName,
               SaleId, Units, Gross AS Sales, Discount, CAST(0 AS DECIMAL(18,2)) AS Returns, Gross - Vat AS NetSales, Cost
        FROM dbo.fn_Report_SaleLines(@TenantId, @BranchIdsJson, @FromUtc, @ToUtc)
        WHERE (@ItemId IS NULL OR ItemId = @ItemId) AND (@CashierId IS NULL OR CashierId = @CashierId)
        UNION ALL
        SELECT CASE @GroupBy WHEN 'category' THEN Category WHEN 'cashier' THEN CashierName WHEN 'branch' THEN BranchName
                             WHEN 'hour' THEN RIGHT('0' + CAST(DATEPART(HOUR, LocalTime) AS VARCHAR(2)), 2) + ':00'
                             WHEN 'day' THEN CONVERT(NVARCHAR(10), CAST(LocalTime AS DATE), 23)
                             WHEN 'customer' THEN CustomerName ELSE ItemName END,
               NULL, -Units, 0, 0, Refund, -(Refund - Vat), -Cost
        FROM dbo.fn_Report_ReturnLines(@TenantId, @BranchIdsJson, @FromUtc, @ToUtc)
        WHERE (@ItemId IS NULL OR ItemId = @ItemId) AND (@CashierId IS NULL OR CashierId = @CashierId)
    )
    SELECT GroupName, COUNT(DISTINCT SaleId) AS Transactions, SUM(Units) AS Units, SUM(Sales) AS Sales, SUM(Discount) AS Discount,
           SUM(Returns) AS Returns, SUM(NetSales) AS NetSales, SUM(Cost) AS Cost, SUM(NetSales) - SUM(Cost) AS Profit,
           CAST(CASE WHEN SUM(NetSales) = 0 THEN 0 ELSE 100 * (SUM(NetSales) - SUM(Cost)) / SUM(NetSales) END AS DECIMAL(9,2)) AS MarginPercent
    FROM f
    GROUP BY GroupName
    ORDER BY CASE WHEN @GroupBy IN ('hour', 'day') THEN GroupName END, SUM(Sales) DESC;
END
GO
-- #endregion

-- #region usp_Report_Lib_Payments : takings by payment method
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Payments
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE p.Method WHEN 1 THEN N'Cash' WHEN 2 THEN N'Card' WHEN 3 THEN N'Mobile wallet' WHEN 4 THEN N'Fawry' WHEN 5 THEN N'InstaPay'
                         WHEN 6 THEN N'Insurance' WHEN 7 THEN N'Loyalty points' WHEN 8 THEN N'Customer credit'
                         WHEN 9 THEN N'Online payment' ELSE N'Other ' + CAST(p.Method AS NVARCHAR(3)) END AS Method,
           COUNT(DISTINCT p.SaleId) AS Transactions, SUM(p.Amount) AS Amount
    FROM dbo.SalePayments p
    JOIN dbo.Sales s ON s.Id = p.SaleId
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = s.BranchId
    WHERE s.TenantId = @TenantId AND s.SoldAtUtc >= @FromUtc AND s.SoldAtUtc < @ToUtc
      AND (@CashierId IS NULL OR s.CashierId = @CashierId)
    GROUP BY p.Method
    ORDER BY Amount DESC;
END
GO
-- #endregion

-- #region usp_Report_Lib_Returns : every line returned, with the reason
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Returns
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT LocalTime AS ReturnedAt, SaleId AS Receipt, BranchName, CashierName, ItemName, Units, Refund, Reason, IsResaleable
    FROM dbo.fn_Report_ReturnLines(@TenantId, @BranchIdsJson, @FromUtc, @ToUtc)
    WHERE (@ItemId IS NULL OR ItemId = @ItemId) AND (@CashierId IS NULL OR CashierId = @CashierId)
    ORDER BY ReturnedAt;
END
GO
-- #endregion

-- #region usp_Report_Lib_Discounts : lines sold below the shelf price
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Discounts
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT LocalTime AS SoldAt, SaleId AS Receipt, BranchName, CashierName, ItemName, Gross + Discount AS ListValue, Discount,
           CAST(100 * Discount / NULLIF(Gross + Discount, 0) AS DECIMAL(9,2)) AS DiscountPercent
    FROM dbo.fn_Report_SaleLines(@TenantId, @BranchIdsJson, @FromUtc, @ToUtc)
    WHERE Discount > 0 AND (@ItemId IS NULL OR ItemId = @ItemId) AND (@CashierId IS NULL OR CashierId = @CashierId)
    ORDER BY SoldAt;
END
GO
-- #endregion

-- ============================================================================================
-- Report library: inventory (REP-04)
-- ============================================================================================

-- #region usp_Report_Lib_StockOnHand : sellable stock at cost and at the shelf price
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_StockOnHand
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT BranchName, Code, ItemName, Units, NearestExpiry, CostValue, RetailValue
    FROM dbo.fn_Report_Stock(@TenantId, @BranchIdsJson, @Today)
    WHERE @ItemId IS NULL OR ItemId = @ItemId
    ORDER BY BranchName, ItemName;
END
GO
-- #endregion

-- #region usp_Report_Lib_Expiry : batches expiring between two dates
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Expiry
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT br.BranchName, CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END AS ItemName, b.BatchNumber, b.ExpiryDate,
           DATEDIFF(DAY, @Today, b.ExpiryDate) AS DaysLeft, b.Quantity AS Units, CAST(b.Quantity * b.UnitCost AS DECIMAL(18,2)) AS CostValue
    FROM dbo.Batches b
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = b.BranchId
    JOIN dbo.Items i ON i.Id = b.ItemId
    WHERE b.TenantId = @TenantId AND b.Quantity > 0 AND b.ExpiryDate >= @FromDate AND b.ExpiryDate <= @ToDate
      AND (@ItemId IS NULL OR b.ItemId = @ItemId)
    ORDER BY b.ExpiryDate, br.BranchName;
END
GO
-- #endregion

-- #region usp_Report_Lib_DeadStock : stock with no sale for @Days days
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_DeadStock
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT st.BranchName, st.Code, st.ItemName, st.Units, st.CostValue, CAST(ls.LastSoldAtUtc AS DATE) AS LastSold,
           DATEDIFF(DAY, ISNULL(ls.LastSoldAtUtc, fr.FirstReceivedAtUtc), @Today) AS DaysWithoutSale
    FROM dbo.fn_Report_Stock(@TenantId, @BranchIdsJson, @Today) st
    OUTER APPLY (SELECT MAX(s.SoldAtUtc) AS LastSoldAtUtc FROM dbo.Sales s JOIN dbo.SaleLines l ON l.SaleId = s.Id
                 WHERE s.TenantId = @TenantId AND s.BranchId = st.BranchId AND l.ItemId = st.ItemId) ls
    OUTER APPLY (SELECT MIN(b.ReceivedAtUtc) AS FirstReceivedAtUtc FROM dbo.Batches b
                 WHERE b.TenantId = @TenantId AND b.BranchId = st.BranchId AND b.ItemId = st.ItemId AND b.Quantity > 0) fr
    WHERE ISNULL(ls.LastSoldAtUtc, fr.FirstReceivedAtUtc) < DATEADD(DAY, -@Days, CAST(@Today AS DATETIME2(0)))
    ORDER BY st.CostValue DESC;
END
GO
-- #endregion

-- #region usp_Report_Lib_SlowMovers : days of cover = units on hand / units sold per day over @Days days
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_SlowMovers
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT st.BranchName, st.Code, st.ItemName, st.Units, ISNULL(x.UnitsSold, 0) AS UnitsSold,
           CAST(ISNULL(x.UnitsSold, 0) * 1.0 / @Days AS DECIMAL(18,2)) AS PerDay,
           CAST(CASE WHEN ISNULL(x.UnitsSold, 0) = 0 THEN NULL ELSE st.Units * @Days * 1.0 / x.UnitsSold END AS DECIMAL(18,1)) AS DaysOfCover,
           st.CostValue
    FROM dbo.fn_Report_Stock(@TenantId, @BranchIdsJson, @Today) st
    OUTER APPLY (SELECT SUM(l.Quantity * l.BaseUnitsPerUnit) AS UnitsSold FROM dbo.Sales s JOIN dbo.SaleLines l ON l.SaleId = s.Id
                 WHERE s.TenantId = @TenantId AND s.BranchId = st.BranchId AND l.ItemId = st.ItemId AND s.SoldAtUtc >= @FromUtc) x
    WHERE @ItemId IS NULL OR st.ItemId = @ItemId
    ORDER BY CASE WHEN x.UnitsSold IS NULL THEN 0 ELSE 1 END, DaysOfCover DESC;
END
GO
-- #endregion

-- #region usp_Report_Lib_Adjustments : stock adjustments with the reason and the user (count variances included)
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Adjustments
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(m.CreatedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATETIME2(0)) AS AdjustedAt, br.BranchName,
           CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END AS ItemName, b.BatchNumber, m.Quantity AS Units,
           CAST(m.Quantity * b.UnitCost AS DECIMAL(18,2)) AS CostValue, m.Reason, u.FullName AS UserName
    FROM dbo.StockMovements m
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = m.BranchId
    JOIN dbo.Batches b ON b.Id = m.BatchId
    JOIN dbo.Items i ON i.Id = m.ItemId
    LEFT JOIN dbo.Users u ON u.Id = m.UserId
    WHERE m.TenantId = @TenantId AND m.Type = 4 AND m.CreatedAtUtc >= @FromUtc AND m.CreatedAtUtc < @ToUtc
      AND (@ItemId IS NULL OR m.ItemId = @ItemId)
    ORDER BY AdjustedAt;
END
GO
-- #endregion

-- ============================================================================================
-- Report library: purchasing (REP-05)
-- ============================================================================================

-- #region usp_Report_Lib_Purchases : purchases by supplier, item or branch
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Purchases
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE @GroupBy WHEN 'item' THEN CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END
                         WHEN 'branch' THEN br.BranchName
                         ELSE CASE WHEN sp.NameEn <> N'' THEN sp.NameEn ELSE sp.NameAr END END AS GroupName,
           COUNT(DISTINCT g.Id) AS Receipts, SUM(l.QuantityBoxes) AS Boxes, SUM(l.BonusBoxes) AS BonusBoxes,
           CAST(SUM(l.QuantityBoxes * l.CostPerBox * (1 - l.DiscountPercent / 100)) AS DECIMAL(18,2)) AS NetCost,
           CAST(SUM(l.QuantityBoxes * l.CostPerBox * (1 - l.DiscountPercent / 100) * l.VatRate) AS DECIMAL(18,2)) AS Vat,
           CAST(SUM(l.QuantityBoxes * l.CostPerBox * (1 - l.DiscountPercent / 100) * (1 + l.VatRate)) AS DECIMAL(18,2)) AS Total
    FROM dbo.GoodsReceipts g
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = g.BranchId
    JOIN dbo.GoodsReceiptLines l ON l.GoodsReceiptId = g.Id
    JOIN dbo.Items i ON i.Id = l.ItemId
    JOIN dbo.Suppliers sp ON sp.Id = g.SupplierId
    WHERE g.TenantId = @TenantId AND g.ReceivedAtUtc >= @FromUtc AND g.ReceivedAtUtc < @ToUtc
      AND (@SupplierId IS NULL OR g.SupplierId = @SupplierId) AND (@ItemId IS NULL OR l.ItemId = @ItemId)
    GROUP BY CASE @GroupBy WHEN 'item' THEN CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END
                           WHEN 'branch' THEN br.BranchName
                           ELSE CASE WHEN sp.NameEn <> N'' THEN sp.NameEn ELSE sp.NameAr END END
    ORDER BY Total DESC;
END
GO
-- #endregion

-- #region usp_Report_Lib_PriceChanges : receipts whose cost per box differs from the item's previous receipt
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_PriceChanges
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    WITH r AS
    (
        SELECT g.ReceivedAtUtc, g.SupplierId, g.BranchId, l.ItemId, l.CostPerBox,
               LAG(l.CostPerBox) OVER (PARTITION BY l.ItemId ORDER BY g.ReceivedAtUtc, g.Id) AS PreviousCost
        FROM dbo.GoodsReceipts g
        JOIN dbo.GoodsReceiptLines l ON l.GoodsReceiptId = g.Id
        WHERE g.TenantId = @TenantId AND g.ReceivedAtUtc < @ToUtc
    )
    SELECT CAST(r.ReceivedAtUtc AT TIME ZONE 'UTC' AT TIME ZONE 'Egypt Standard Time' AS DATETIME2(0)) AS ReceivedAt,
           CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END AS ItemName,
           CASE WHEN sp.NameEn <> N'' THEN sp.NameEn ELSE sp.NameAr END AS SupplierName, br.BranchName,
           r.PreviousCost, r.CostPerBox AS NewCost,
           CAST(100 * (r.CostPerBox - r.PreviousCost) / r.PreviousCost AS DECIMAL(9,2)) AS ChangePercent
    FROM r
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = r.BranchId
    JOIN dbo.Items i ON i.Id = r.ItemId
    JOIN dbo.Suppliers sp ON sp.Id = r.SupplierId
    WHERE r.ReceivedAtUtc >= @FromUtc AND r.PreviousCost IS NOT NULL AND r.PreviousCost > 0 AND r.CostPerBox <> r.PreviousCost
      AND (@SupplierId IS NULL OR r.SupplierId = @SupplierId) AND (@ItemId IS NULL OR r.ItemId = @ItemId)
    ORDER BY ABS(r.CostPerBox - r.PreviousCost) / r.PreviousCost DESC;
END
GO
-- #endregion

-- #region usp_Report_Lib_Bonus : bonus boxes received, valued at the cost per box
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_Bonus
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN sp.NameEn <> N'' THEN sp.NameEn ELSE sp.NameAr END AS SupplierName,
           CASE WHEN i.NameEn <> N'' THEN i.NameEn ELSE i.NameAr END AS ItemName,
           COUNT(DISTINCT g.Id) AS Receipts, SUM(l.QuantityBoxes) AS Boxes, SUM(l.BonusBoxes) AS BonusBoxes,
           CAST(SUM(l.BonusBoxes * l.CostPerBox) AS DECIMAL(18,2)) AS BonusValue
    FROM dbo.GoodsReceipts g
    JOIN dbo.fn_Report_Branches(@TenantId, @BranchIdsJson) br ON br.Id = g.BranchId
    JOIN dbo.GoodsReceiptLines l ON l.GoodsReceiptId = g.Id
    JOIN dbo.Items i ON i.Id = l.ItemId
    JOIN dbo.Suppliers sp ON sp.Id = g.SupplierId
    WHERE g.TenantId = @TenantId AND g.ReceivedAtUtc >= @FromUtc AND g.ReceivedAtUtc < @ToUtc AND l.BonusBoxes > 0
      AND (@SupplierId IS NULL OR g.SupplierId = @SupplierId) AND (@ItemId IS NULL OR l.ItemId = @ItemId)
    GROUP BY sp.NameEn, sp.NameAr, i.NameEn, i.NameAr
    ORDER BY BonusValue DESC;
END
GO
-- #endregion

-- #region usp_Report_Lib_SupplierAgeing : each supplier's balance by days past due
/* No supplier payments are recorded line by line (PUR-10 keeps a running balance), so the balance is
   laid over the newest receipts: payments are taken to clear the oldest first. A receipt is due
   PaymentTermDays after it was received. The balance is the whole chain's, so the application runs
   this for users who see every branch. */
CREATE OR ALTER PROCEDURE dbo.usp_Report_Lib_SupplierAgeing
    @TenantId INT, @BranchIdsJson NVARCHAR(MAX), @FromUtc DATETIME2(0) = NULL, @ToUtc DATETIME2(0) = NULL, @FromDate DATE = NULL,
    @ToDate DATE = NULL, @Today DATE, @GroupBy NVARCHAR(20) = NULL, @ItemId INT = NULL, @SupplierId INT = NULL, @CashierId INT = NULL,
    @Days INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    WITH r AS
    (
        SELECT sp.Id AS SupplierId, sp.Balance, g.Total,
               DATEDIFF(DAY, DATEADD(DAY, sp.PaymentTermDays, CAST(g.ReceivedAtUtc AS DATE)), @Today) AS DaysPastDue,
               SUM(g.Total) OVER (PARTITION BY sp.Id ORDER BY g.ReceivedAtUtc DESC, g.Id DESC ROWS UNBOUNDED PRECEDING) AS NewerTotal
        FROM dbo.Suppliers sp
        JOIN dbo.GoodsReceipts g ON g.SupplierId = sp.Id AND g.TenantId = sp.TenantId
        WHERE sp.TenantId = @TenantId AND sp.Balance > 0 AND (@SupplierId IS NULL OR sp.Id = @SupplierId)
    ),
    o AS
    (
        -- the part of each receipt still open: newest first until the balance is used up
        SELECT SupplierId, DaysPastDue,
               CASE WHEN NewerTotal <= Balance THEN Total
                    WHEN NewerTotal - Total < Balance THEN Balance - (NewerTotal - Total)
                    ELSE 0 END AS OpenAmount
        FROM r
    )
    SELECT CASE WHEN sp.NameEn <> N'' THEN sp.NameEn ELSE sp.NameAr END AS SupplierName, sp.Balance,
           ISNULL(SUM(CASE WHEN o.DaysPastDue <= 0 THEN o.OpenAmount END), 0) AS NotDue,
           ISNULL(SUM(CASE WHEN o.DaysPastDue BETWEEN 1 AND 30 THEN o.OpenAmount END), 0) AS Days1To30,
           ISNULL(SUM(CASE WHEN o.DaysPastDue BETWEEN 31 AND 60 THEN o.OpenAmount END), 0) AS Days31To60,
           ISNULL(SUM(CASE WHEN o.DaysPastDue BETWEEN 61 AND 90 THEN o.OpenAmount END), 0) AS Days61To90,
           ISNULL(SUM(CASE WHEN o.DaysPastDue > 90 THEN o.OpenAmount END), 0)
             + sp.Balance - ISNULL(SUM(o.OpenAmount), 0) AS Over90   -- a balance older than every receipt (opening balance)
    FROM dbo.Suppliers sp
    LEFT JOIN o ON o.SupplierId = sp.Id
    WHERE sp.TenantId = @TenantId AND sp.Balance > 0 AND (@SupplierId IS NULL OR sp.Id = @SupplierId)
    GROUP BY sp.Id, sp.NameEn, sp.NameAr, sp.Balance
    ORDER BY sp.Balance DESC;
END
GO
-- #endregion

-- ============================================================================================
-- Report schedules (REP-08)
-- ============================================================================================

-- #region usp_ReportSchedule_Insert : the schedule and its recipients; returns the Id
/* @RecipientsJson: ["01001234567", ...] */
CREATE OR ALTER PROCEDURE dbo.usp_ReportSchedule_Insert
    @TenantId INT, @Name NVARCHAR(100), @Report TINYINT, @Frequency TINYINT, @LocalMinutes INT, @DayOfWeek TINYINT = NULL,
    @DayOfMonth TINYINT = NULL, @BranchId INT = NULL, @Channel TINYINT, @IsActive BIT, @CreatedBy INT, @CreatedAtUtc DATETIME2(0),
    @NextRunAtUtc DATETIME2(0), @RecipientsJson NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.ReportSchedules (TenantId, Name, Report, Frequency, LocalMinutes, DayOfWeek, DayOfMonth, BranchId, Channel, IsActive,
        CreatedBy, CreatedAtUtc, NextRunAtUtc)
    VALUES (@TenantId, @Name, @Report, @Frequency, @LocalMinutes, @DayOfWeek, @DayOfMonth, @BranchId, @Channel, @IsActive,
        @CreatedBy, @CreatedAtUtc, @NextRunAtUtc);
    DECLARE @Id INT = CAST(SCOPE_IDENTITY() AS INT);

    INSERT INTO dbo.ReportScheduleRecipients (ScheduleId, TenantId, Mobile)
    SELECT @Id, @TenantId, j.value FROM OPENJSON(@RecipientsJson) j;

    SELECT @Id;
END
GO
-- #endregion

-- #region usp_ReportSchedule_GetMany : result sets 1 schedules, 2 recipients
/* @ScheduleId one schedule of the tenant; otherwise all of the tenant's.
   @DueBeforeUtc (no tenant): the active schedules of every tenant due by then, oldest first. */
CREATE OR ALTER PROCEDURE dbo.usp_ReportSchedule_GetMany
    @TenantId INT = NULL, @ScheduleId INT = NULL, @DueBeforeUtc DATETIME2(0) = NULL, @Max INT = 100
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Max) Id, TenantId, Name, Report, Frequency, LocalMinutes, DayOfWeek, DayOfMonth, BranchId, Channel, IsActive, CreatedBy,
           CreatedAtUtc, NextRunAtUtc, LastRunAtUtc
    INTO #Schedules
    FROM dbo.ReportSchedules
    WHERE (@TenantId IS NULL OR TenantId = @TenantId)
      AND (@ScheduleId IS NULL OR Id = @ScheduleId)
      AND (@DueBeforeUtc IS NULL OR (IsActive = 1 AND NextRunAtUtc <= @DueBeforeUtc))
    ORDER BY NextRunAtUtc, Id;

    SELECT * FROM #Schedules ORDER BY NextRunAtUtc, Id;

    SELECT r.ScheduleId, r.Mobile FROM dbo.ReportScheduleRecipients r JOIN #Schedules s ON s.Id = r.ScheduleId;
END
GO
-- #endregion

-- #region usp_ReportSchedule_Update : after a run, or when disabled
CREATE OR ALTER PROCEDURE dbo.usp_ReportSchedule_Update
    @TenantId INT, @ScheduleId INT, @IsActive BIT, @NextRunAtUtc DATETIME2(0), @LastRunAtUtc DATETIME2(0) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.ReportSchedules SET IsActive = @IsActive, NextRunAtUtc = @NextRunAtUtc, LastRunAtUtc = @LastRunAtUtc
    WHERE TenantId = @TenantId AND Id = @ScheduleId;
    IF @@ROWCOUNT = 0 THROW 50080, 'The report schedule does not exist.', 1;
END
GO
-- #endregion
