/* =====================================================================================
   RxSuite - database schema (SQL Server 2019+)
   Run order: 001_Schema.sql -> 002_Seed.sql -> every file in /StoredProcedures
   - Every tenant-owned table carries TenantId (NFR-05); every procedure filters on it.
   - Enum columns are TINYINT and match the C# enums in the Domain project.
   - Stock quantities are in the smallest unit (BR-INV-1).
   ===================================================================================== */

-- #region Platform (BRD 8.1)
CREATE TABLE dbo.Plans
(
    Id                    INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Plans PRIMARY KEY,
    Code                  NVARCHAR(20)  NOT NULL CONSTRAINT UQ_Plans_Code UNIQUE,
    NameEn                NVARCHAR(50)  NOT NULL,
    NameAr                NVARCHAR(50)  NOT NULL,
    MonthlyPricePerBranch DECIMAL(18,2) NOT NULL,
    MaxBranches           INT           NULL,   -- NULL = unlimited
    MaxUsersPerBranch     INT           NULL,   -- NULL = unlimited
    IsActive              BIT           NOT NULL CONSTRAINT DF_Plans_IsActive DEFAULT (1)
);

CREATE TABLE dbo.Tenants
(
    Id                       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Tenants PRIMARY KEY,
    LegalNameEn              NVARCHAR(200) NOT NULL,
    LegalNameAr              NVARCHAR(200) NOT NULL,
    CustomerType             TINYINT       NOT NULL,  -- 1 Pharmacy, 2 Chain, 3 Hospital
    TaxRegistrationNumber    NVARCHAR(30)  NOT NULL,
    CommercialRegisterNumber NVARCHAR(30)  NOT NULL,
    LicenceNumber            NVARCHAR(30)  NOT NULL,
    Governorate              NVARCHAR(60)  NOT NULL,
    City                     NVARCHAR(60)  NOT NULL,
    Address                  NVARCHAR(300) NOT NULL,
    Status                   TINYINT       NOT NULL,  -- 1 Trial, 2 Active, 3 Grace, 4 ReadOnly, 5 Cancelled
    CreatedAtUtc             DATETIME2(0)  NOT NULL CONSTRAINT DF_Tenants_CreatedAtUtc DEFAULT (SYSUTCDATETIME())
);

CREATE TABLE dbo.Subscriptions
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Subscriptions PRIMARY KEY,
    TenantId     INT           NOT NULL CONSTRAINT FK_Subscriptions_Tenants REFERENCES dbo.Tenants (Id)
                                        CONSTRAINT UQ_Subscriptions_TenantId UNIQUE,  -- one current subscription per tenant
    PlanId       INT           NOT NULL CONSTRAINT FK_Subscriptions_Plans REFERENCES dbo.Plans (Id),
    BillingCycle TINYINT       NOT NULL,  -- 1 Monthly, 2 Yearly
    BranchCount  INT           NOT NULL,
    IsTrial      BIT           NOT NULL,
    StartDate    DATE          NOT NULL,
    RenewalDate  DATE          NOT NULL,
    Price        DECIMAL(18,2) NOT NULL,
    AutoRenew    BIT           NOT NULL
);

CREATE TABLE dbo.SubscriptionPayments
(
    Id               INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_SubscriptionPayments PRIMARY KEY,
    TenantId         INT           NOT NULL CONSTRAINT FK_SubscriptionPayments_Tenants REFERENCES dbo.Tenants (Id),
    Amount           DECIMAL(18,2) NOT NULL,
    Method           NVARCHAR(30)  NOT NULL,
    GatewayReference NVARCHAR(100) NOT NULL,  -- SUB-06: a gateway token/reference, never card data
    PaidAtUtc        DATETIME2(0)  NOT NULL CONSTRAINT DF_SubscriptionPayments_PaidAtUtc DEFAULT (SYSUTCDATETIME())
);

CREATE TABLE dbo.Branches
(
    Id       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Branches PRIMARY KEY,
    TenantId INT           NOT NULL CONSTRAINT FK_Branches_Tenants REFERENCES dbo.Tenants (Id),
    NameEn   NVARCHAR(100) NOT NULL,
    NameAr   NVARCHAR(100) NOT NULL,
    Type     TINYINT       NOT NULL,  -- 1 Branch, 2 Warehouse, 3 Hospital (BRD 8.13)
    Address  NVARCHAR(300) NOT NULL,
    IsActive BIT           NOT NULL CONSTRAINT DF_Branches_IsActive DEFAULT (1)
);
CREATE INDEX IX_Branches_TenantId ON dbo.Branches (TenantId);
-- #endregion

-- #region Identity and audit (BRD 8.2)
CREATE TABLE dbo.Roles
(
    Id                 INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Roles PRIMARY KEY,
    Code               NVARCHAR(30) NOT NULL CONSTRAINT UQ_Roles_Code UNIQUE,
    NameEn             NVARCHAR(50) NOT NULL,
    NameAr             NVARCHAR(50) NOT NULL,
    MaxDiscountPercent DECIMAL(5,2) NOT NULL,
    HasAllBranches     BIT          NOT NULL
);

CREATE TABLE dbo.RolePermissions
(
    RoleId     INT          NOT NULL CONSTRAINT FK_RolePermissions_Roles REFERENCES dbo.Roles (Id),
    Permission NVARCHAR(50) NOT NULL,
    CONSTRAINT PK_RolePermissions PRIMARY KEY (RoleId, Permission)
);

CREATE TABLE dbo.Users
(
    Id               INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Users PRIMARY KEY,
    TenantId         INT           NOT NULL CONSTRAINT FK_Users_Tenants REFERENCES dbo.Tenants (Id),
    FullName         NVARCHAR(150) NOT NULL,
    Mobile           NVARCHAR(20)  NOT NULL,
    Email            NVARCHAR(150) NOT NULL,
    PasswordHash     NVARCHAR(200) NOT NULL,
    PinHash          NVARCHAR(200) NULL,
    RoleId           INT           NOT NULL CONSTRAINT FK_Users_Roles REFERENCES dbo.Roles (Id),
    IsPharmacist     BIT           NOT NULL,
    LicenceNumber    NVARCHAR(30)  NULL,
    LicenceExpiry    DATE          NULL,
    IsActive         BIT           NOT NULL CONSTRAINT DF_Users_IsActive DEFAULT (1),
    FailedLoginCount INT           NOT NULL CONSTRAINT DF_Users_FailedLoginCount DEFAULT (0),
    LockedUntilUtc   DATETIME2(0)  NULL,
    LastLoginUtc     DATETIME2(0)  NULL,
    CreatedAtUtc     DATETIME2(0)  NOT NULL CONSTRAINT DF_Users_CreatedAtUtc DEFAULT (SYSUTCDATETIME())
);
-- A login (mobile or e-mail) identifies one user across the whole platform.
CREATE UNIQUE INDEX UQ_Users_Email  ON dbo.Users (Email)  WHERE Email  <> N'';
CREATE UNIQUE INDEX UQ_Users_Mobile ON dbo.Users (Mobile) WHERE Mobile <> N'';
CREATE INDEX IX_Users_TenantId ON dbo.Users (TenantId);

CREATE TABLE dbo.UserBranches
(
    UserId   INT NOT NULL CONSTRAINT FK_UserBranches_Users REFERENCES dbo.Users (Id),
    BranchId INT NOT NULL CONSTRAINT FK_UserBranches_Branches REFERENCES dbo.Branches (Id),
    TenantId INT NOT NULL,
    CONSTRAINT PK_UserBranches PRIMARY KEY (UserId, BranchId)
);

CREATE TABLE dbo.AuditLog
(
    Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AuditLog PRIMARY KEY,
    TenantId     INT           NOT NULL,
    TimestampUtc DATETIME2(0)  NOT NULL,
    UserId       INT           NULL,
    BranchId     INT           NULL,
    Module       NVARCHAR(30)  NOT NULL,
    Action       NVARCHAR(50)  NOT NULL,
    RecordId     NVARCHAR(50)  NULL,
    OldValue     NVARCHAR(MAX) NULL,
    NewValue     NVARCHAR(MAX) NULL,
    Reason       NVARCHAR(500) NULL
);
CREATE INDEX IX_AuditLog_Tenant_Time ON dbo.AuditLog (TenantId, TimestampUtc DESC);
GO

-- USR-12 / NFR-13: audit entries cannot be changed or deleted by anyone.
CREATE TRIGGER dbo.TR_AuditLog_Immutable ON dbo.AuditLog
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 51000, 'Audit entries are immutable: they cannot be updated or deleted.', 1;
END
GO
-- #endregion

-- #region Central drug database (BRD 8.6 RX-01, RX-11)
-- Shared by every tenant and updated centrally, so these tables carry no TenantId.
-- Doses and limits are per ingredient; strengths are per smallest unit (one tablet, one ml).
CREATE TABLE dbo.Ingredients
(
    Code           NVARCHAR(50)  NOT NULL CONSTRAINT PK_Ingredients PRIMARY KEY,   -- e.g. AMOXICILLIN
    Name           NVARCHAR(150) NOT NULL,
    ClassCode      NVARCHAR(50)  NULL,     -- e.g. PENICILLINS: class allergies and duplicate therapy
    MaxDailyDoseMg DECIMAL(12,3) NULL,
    MinAgeYears    INT           NULL
);

CREATE TABLE dbo.Drugs
(
    Id                    INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Drugs PRIMARY KEY,
    TradeName             NVARCHAR(200) NOT NULL,
    Strength              NVARCHAR(50)  NOT NULL,
    DosageForm            NVARCHAR(50)  NOT NULL,
    AtcCode               NVARCHAR(10)  NULL,
    Manufacturer          NVARCHAR(150) NULL,
    EdaRegistrationNumber NVARCHAR(50)  NULL,
    OfficialPrice         DECIMAL(18,2) NULL,
    IsRxOnly              BIT           NOT NULL,
    ControlSchedule       TINYINT       NOT NULL CONSTRAINT DF_Drugs_ControlSchedule DEFAULT (0),  -- 0 None, 1 Narcotic, 2 Psychotropic
    PregnancyCategory     NVARCHAR(5)   NULL,
    LabelWarningEn        NVARCHAR(300) NULL,
    LabelWarningAr        NVARCHAR(300) NULL,
    UpdatedAtUtc          DATETIME2(0)  NOT NULL CONSTRAINT DF_Drugs_UpdatedAtUtc DEFAULT (SYSUTCDATETIME())
);
CREATE INDEX IX_Drugs_TradeName ON dbo.Drugs (TradeName);

CREATE TABLE dbo.DrugIngredients
(
    DrugId            INT           NOT NULL CONSTRAINT FK_DrugIngredients_Drugs REFERENCES dbo.Drugs (Id),
    IngredientCode    NVARCHAR(50)  NOT NULL CONSTRAINT FK_DrugIngredients_Ingredients REFERENCES dbo.Ingredients (Code),
    StrengthMgPerUnit DECIMAL(12,3) NULL,
    CONSTRAINT PK_DrugIngredients PRIMARY KEY (DrugId, IngredientCode)
);

-- RX-02: each pair is stored once, with the codes in alphabetical order.
CREATE TABLE dbo.DrugInteractions
(
    IngredientA    NVARCHAR(50)  NOT NULL CONSTRAINT FK_DrugInteractions_A REFERENCES dbo.Ingredients (Code),
    IngredientB    NVARCHAR(50)  NOT NULL CONSTRAINT FK_DrugInteractions_B REFERENCES dbo.Ingredients (Code),
    Severity       TINYINT       NOT NULL CONSTRAINT CK_DrugInteractions_Severity CHECK (Severity BETWEEN 1 AND 4),  -- 1 Minor .. 4 Contraindicated
    Description    NVARCHAR(500) NOT NULL,
    Recommendation NVARCHAR(300) NULL,
    CONSTRAINT PK_DrugInteractions PRIMARY KEY (IngredientA, IngredientB),
    CONSTRAINT CK_DrugInteractions_Order CHECK (IngredientA < IngredientB)
);
CREATE INDEX IX_DrugInteractions_B ON dbo.DrugInteractions (IngredientB);
-- #endregion

-- #region Catalog and inventory (BRD 8.4)
CREATE TABLE dbo.Items
(
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Items PRIMARY KEY,
    TenantId       INT           NOT NULL CONSTRAINT FK_Items_Tenants REFERENCES dbo.Tenants (Id),
    Code           NVARCHAR(30)  NOT NULL,
    NameEn         NVARCHAR(200) NOT NULL,
    NameAr         NVARCHAR(200) NOT NULL,
    ScientificName NVARCHAR(200) NOT NULL,
    Strength       NVARCHAR(50)  NOT NULL,
    DosageForm     NVARCHAR(50)  NOT NULL,
    StripsPerBox   INT           NOT NULL CONSTRAINT CK_Items_StripsPerBox CHECK (StripsPerBox >= 1),
    UnitsPerStrip  INT           NOT NULL CONSTRAINT CK_Items_UnitsPerStrip CHECK (UnitsPerStrip >= 1),
    OfficialPrice  DECIMAL(18,2) NULL,      -- EDA price of a box
    SellingPrice   DECIMAL(18,2) NOT NULL CONSTRAINT CK_Items_SellingPrice CHECK (SellingPrice > 0),
    VatRate        DECIMAL(5,4)  NOT NULL,  -- 0 = exempt, 0.14 = 14%
    EtaItemCode    NVARCHAR(50)  NULL,      -- ACC-02
    IsRxOnly       BIT           NOT NULL,
    ControlSchedule TINYINT      NOT NULL CONSTRAINT DF_Items_ControlSchedule DEFAULT (0),  -- CTL-01: 0 None, 1 Narcotic, 2 Psychotropic
    DrugId         INT           NULL CONSTRAINT FK_Items_Drugs REFERENCES dbo.Drugs (Id),  -- RX-01
    ControlledLimitPerPrescription INT NULL,  -- CTL-08, smallest units
    ControlledLimitPerPatient      INT NULL,  -- CTL-08, smallest units per limit window
    ReorderLevel   INT           NOT NULL,
    IsActive       BIT           NOT NULL CONSTRAINT DF_Items_IsActive DEFAULT (1),
    CONSTRAINT UQ_Items_Tenant_Code UNIQUE (TenantId, Code)
);

CREATE TABLE dbo.ItemBarcodes
(
    Id       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ItemBarcodes PRIMARY KEY,
    TenantId INT          NOT NULL,
    ItemId   INT          NOT NULL CONSTRAINT FK_ItemBarcodes_Items REFERENCES dbo.Items (Id),
    Barcode  NVARCHAR(50) NOT NULL,
    CONSTRAINT UQ_ItemBarcodes_Tenant_Barcode UNIQUE (TenantId, Barcode)   -- INV-02: many barcodes per item
);

CREATE TABLE dbo.Batches
(
    Id            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Batches PRIMARY KEY,
    TenantId      INT           NOT NULL,
    BranchId      INT           NOT NULL CONSTRAINT FK_Batches_Branches REFERENCES dbo.Branches (Id),
    ItemId        INT           NOT NULL CONSTRAINT FK_Batches_Items REFERENCES dbo.Items (Id),
    BatchNumber   NVARCHAR(50)  NOT NULL,
    ExpiryDate    DATE          NOT NULL,
    Quantity      INT           NOT NULL CONSTRAINT CK_Batches_Quantity CHECK (Quantity >= 0),  -- final guard against negative stock
    UnitCost      DECIMAL(18,6) NOT NULL,  -- cost of one smallest unit
    Status        TINYINT       NOT NULL CONSTRAINT DF_Batches_Status DEFAULT (1),  -- 1 Available, 2 Quarantine, 3 Recalled
    ReceivedAtUtc DATETIME2(0)  NOT NULL CONSTRAINT DF_Batches_ReceivedAtUtc DEFAULT (SYSUTCDATETIME()),
    -- BR-INV-2: a batch is item + batch number + expiry (per branch)
    CONSTRAINT UQ_Batches_Key UNIQUE (TenantId, BranchId, ItemId, BatchNumber, ExpiryDate)
);
CREATE INDEX IX_Batches_Expiry ON dbo.Batches (Status, ExpiryDate);

CREATE TABLE dbo.StockMovements
(
    Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_StockMovements PRIMARY KEY,
    TenantId     INT           NOT NULL,
    BranchId     INT           NOT NULL,
    BatchId      INT           NOT NULL CONSTRAINT FK_StockMovements_Batches REFERENCES dbo.Batches (Id),
    ItemId       INT           NOT NULL,
    Quantity     INT           NOT NULL,  -- signed: + in, - out
    Type         TINYINT       NOT NULL,  -- 1 Purchase, 2 Sale, 3 SaleReturn, 4 Adjustment, 5 TransferOut, 6 TransferIn,
                                          -- 7 OrderReservation, 8 OrderRelease (BR-ONL-3), 9 WardIssue, 10 WardReturn (BRD 8.13), 11 OpeningStock (INT-10)
    DocumentType NVARCHAR(30)  NOT NULL,
    DocumentId   BIGINT        NOT NULL,
    Reason       NVARCHAR(300) NULL,
    UserId       INT           NULL,
    CreatedAtUtc DATETIME2(0)  NOT NULL CONSTRAINT DF_StockMovements_CreatedAtUtc DEFAULT (SYSUTCDATETIME())
);
CREATE INDEX IX_StockMovements_Card ON dbo.StockMovements (TenantId, BranchId, ItemId, CreatedAtUtc DESC);
-- #endregion

-- #region Purchasing (BRD 8.5)
CREATE TABLE dbo.Suppliers
(
    Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Suppliers PRIMARY KEY,
    TenantId        INT           NOT NULL CONSTRAINT FK_Suppliers_Tenants REFERENCES dbo.Tenants (Id),
    NameEn          NVARCHAR(150) NOT NULL,
    NameAr          NVARCHAR(150) NOT NULL,
    Type            TINYINT       NOT NULL,  -- 1 Distributor, 2 Manufacturer, 3 Other
    TaxNumber       NVARCHAR(30)  NOT NULL,
    Phone           NVARCHAR(30)  NOT NULL,
    PaymentTermDays INT           NOT NULL,
    CreditLimit     DECIMAL(18,2) NOT NULL,
    Balance         DECIMAL(18,2) NOT NULL CONSTRAINT DF_Suppliers_Balance DEFAULT (0),
    IsActive        BIT           NOT NULL CONSTRAINT DF_Suppliers_IsActive DEFAULT (1)
);

CREATE TABLE dbo.PurchaseOrders
(
    Id                   INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PurchaseOrders PRIMARY KEY,
    TenantId             INT           NOT NULL,
    SupplierId           INT           NOT NULL CONSTRAINT FK_PurchaseOrders_Suppliers REFERENCES dbo.Suppliers (Id),
    BranchId             INT           NOT NULL CONSTRAINT FK_PurchaseOrders_Branches REFERENCES dbo.Branches (Id),
    Status               TINYINT       NOT NULL,  -- 1 Draft, 2 PendingApproval, 3 Approved, 4 Sent, 5 PartiallyReceived, 6 Closed, 7 Cancelled
    ExpectedDeliveryDate DATE          NULL,
    Notes                NVARCHAR(500) NOT NULL,
    Total                DECIMAL(18,2) NOT NULL,
    CreatedBy            INT           NOT NULL,
    ApprovedBy           INT           NULL,
    CreatedAtUtc         DATETIME2(0)  NOT NULL CONSTRAINT DF_PurchaseOrders_CreatedAtUtc DEFAULT (SYSUTCDATETIME())
);

CREATE TABLE dbo.PurchaseOrderLines
(
    Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PurchaseOrderLines PRIMARY KEY,
    PurchaseOrderId INT           NOT NULL CONSTRAINT FK_PurchaseOrderLines_Orders REFERENCES dbo.PurchaseOrders (Id),
    TenantId        INT           NOT NULL,
    ItemId          INT           NOT NULL CONSTRAINT FK_PurchaseOrderLines_Items REFERENCES dbo.Items (Id),
    QuantityBoxes   INT           NOT NULL,
    BonusBoxes      INT           NOT NULL,
    UnitCost        DECIMAL(18,2) NOT NULL,
    DiscountPercent DECIMAL(5,2)  NOT NULL,
    ReceivedBoxes   INT           NOT NULL CONSTRAINT DF_PurchaseOrderLines_Received DEFAULT (0),
    CONSTRAINT UQ_PurchaseOrderLines_Order_Item UNIQUE (PurchaseOrderId, ItemId)
);

CREATE TABLE dbo.GoodsReceipts
(
    Id                    INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_GoodsReceipts PRIMARY KEY,
    TenantId              INT           NOT NULL,
    SupplierId            INT           NOT NULL CONSTRAINT FK_GoodsReceipts_Suppliers REFERENCES dbo.Suppliers (Id),
    BranchId              INT           NOT NULL CONSTRAINT FK_GoodsReceipts_Branches REFERENCES dbo.Branches (Id),
    PurchaseOrderId       INT           NULL CONSTRAINT FK_GoodsReceipts_Orders REFERENCES dbo.PurchaseOrders (Id),
    SupplierInvoiceNumber NVARCHAR(50)  NOT NULL,
    ReceivedBy            INT           NOT NULL,
    Total                 DECIMAL(18,2) NOT NULL,
    ReceivedAtUtc         DATETIME2(0)  NOT NULL CONSTRAINT DF_GoodsReceipts_ReceivedAtUtc DEFAULT (SYSUTCDATETIME())
);

CREATE TABLE dbo.GoodsReceiptLines
(
    Id                      INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_GoodsReceiptLines PRIMARY KEY,
    GoodsReceiptId          INT           NOT NULL CONSTRAINT FK_GoodsReceiptLines_Receipts REFERENCES dbo.GoodsReceipts (Id),
    TenantId                INT           NOT NULL,
    ItemId                  INT           NOT NULL CONSTRAINT FK_GoodsReceiptLines_Items REFERENCES dbo.Items (Id),
    BatchNumber             NVARCHAR(50)  NOT NULL,
    ExpiryDate              DATE          NOT NULL,
    QuantityBoxes           INT           NOT NULL,
    BonusBoxes              INT           NOT NULL,
    CostPerBox              DECIMAL(18,2) NOT NULL,
    DiscountPercent         DECIMAL(5,2)  NOT NULL,
    VatRate                 DECIMAL(5,4)  NOT NULL,
    ShelfLifeOverrideReason NVARCHAR(300) NULL
);
-- #endregion

-- #region Sales (BRD 8.3)
CREATE TABLE dbo.Shifts
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Shifts PRIMARY KEY,
    TenantId     INT           NOT NULL,
    BranchId     INT           NOT NULL CONSTRAINT FK_Shifts_Branches REFERENCES dbo.Branches (Id),
    CashierId    INT           NOT NULL CONSTRAINT FK_Shifts_Users REFERENCES dbo.Users (Id),
    TerminalCode NVARCHAR(30)  NOT NULL,
    OpeningFloat DECIMAL(18,2) NOT NULL,
    Status       TINYINT       NOT NULL,  -- 1 Open, 2 Closed
    OpenedAtUtc  DATETIME2(0)  NOT NULL,
    ClosedAtUtc  DATETIME2(0)  NULL,
    ExpectedCash DECIMAL(18,2) NULL,
    CountedCash  DECIMAL(18,2) NULL,
    Variance     DECIMAL(18,2) NULL,
    ClosingNote  NVARCHAR(300) NULL,
    ApprovedBy   INT           NULL
);
-- A cashier has at most one open shift per branch, even if two requests arrive together.
CREATE UNIQUE INDEX UQ_Shifts_OneOpen ON dbo.Shifts (TenantId, BranchId, CashierId) WHERE Status = 1;

CREATE TABLE dbo.CashMovements
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_CashMovements PRIMARY KEY,
    TenantId     INT           NOT NULL,
    ShiftId      INT           NOT NULL CONSTRAINT FK_CashMovements_Shifts REFERENCES dbo.Shifts (Id),
    Type         TINYINT       NOT NULL,  -- 1 PayIn, 2 PayOut
    Amount       DECIMAL(18,2) NOT NULL,
    Reason       NVARCHAR(300) NOT NULL,
    UserId       INT           NOT NULL,
    CreatedAtUtc DATETIME2(0)  NOT NULL CONSTRAINT DF_CashMovements_CreatedAtUtc DEFAULT (SYSUTCDATETIME())
);

CREATE TABLE dbo.Sales
(
    Id                     BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Sales PRIMARY KEY,
    TenantId               INT              NOT NULL,
    BranchId               INT              NOT NULL CONSTRAINT FK_Sales_Branches REFERENCES dbo.Branches (Id),
    ShiftId                INT              NOT NULL CONSTRAINT FK_Sales_Shifts REFERENCES dbo.Shifts (Id),
    CashierId              INT              NOT NULL,
    PharmacistId           INT              NULL,
    OfflineId              UNIQUEIDENTIFIER NULL,
    BuyerName              NVARCHAR(150)    NULL,
    BuyerNationalId        NVARCHAR(20)     NULL,
    BuyerTaxNumber         NVARCHAR(30)     NULL,
    InvoiceDiscountPercent DECIMAL(5,2)     NOT NULL,
    Total                  DECIMAL(18,2)    NOT NULL,
    VatTotal               DECIMAL(18,2)    NOT NULL,
    ChangeGiven            DECIMAL(18,2)    NOT NULL,
    SoldAtUtc              DATETIME2(0)     NOT NULL,
    PatientId              INT              NULL  -- CRM-03; FK_Sales_Patients is added after dbo.Patients below
);
-- BR-POS-5: the same offline sale can never be stored twice.
CREATE UNIQUE INDEX UQ_Sales_OfflineId ON dbo.Sales (TenantId, OfflineId) WHERE OfflineId IS NOT NULL;
CREATE INDEX IX_Sales_Shift ON dbo.Sales (TenantId, ShiftId);

CREATE TABLE dbo.SaleLines
(
    SaleId           BIGINT        NOT NULL CONSTRAINT FK_SaleLines_Sales REFERENCES dbo.Sales (Id),
    LineNumber       INT           NOT NULL,
    TenantId         INT           NOT NULL,
    ItemId           INT           NOT NULL CONSTRAINT FK_SaleLines_Items REFERENCES dbo.Items (Id),
    ItemName         NVARCHAR(200) NOT NULL,   -- snapshot (BR-POS-4)
    UnitType         TINYINT       NOT NULL,   -- 1 Box, 2 Strip, 3 Unit
    Quantity         INT           NOT NULL,
    BaseUnitsPerUnit INT           NOT NULL,
    UnitPrice        DECIMAL(18,2) NOT NULL,
    DiscountPercent  DECIMAL(5,2)  NOT NULL,
    VatRate          DECIMAL(5,4)  NOT NULL,
    LineTotal        DECIMAL(18,2) NOT NULL,
    VatAmount        DECIMAL(18,2) NOT NULL,
    ReturnedQuantity INT           NOT NULL CONSTRAINT DF_SaleLines_Returned DEFAULT (0),
    CONSTRAINT PK_SaleLines PRIMARY KEY (SaleId, LineNumber),
    CONSTRAINT CK_SaleLines_Returned CHECK (ReturnedQuantity <= Quantity)
);

CREATE TABLE dbo.SaleLineBatches
(
    SaleId           BIGINT NOT NULL,
    LineNumber       INT    NOT NULL,
    BatchId          INT    NOT NULL CONSTRAINT FK_SaleLineBatches_Batches REFERENCES dbo.Batches (Id),
    TenantId         INT    NOT NULL,
    Quantity         INT    NOT NULL,
    ReturnedQuantity INT    NOT NULL CONSTRAINT DF_SaleLineBatches_Returned DEFAULT (0),
    UnitCost         DECIMAL(18,6) NOT NULL CONSTRAINT DF_SaleLineBatches_UnitCost DEFAULT (0),  -- BR-REP-2: cost of one unit when sold
    CONSTRAINT PK_SaleLineBatches PRIMARY KEY (SaleId, LineNumber, BatchId),
    CONSTRAINT FK_SaleLineBatches_Lines FOREIGN KEY (SaleId, LineNumber) REFERENCES dbo.SaleLines (SaleId, LineNumber),
    CONSTRAINT CK_SaleLineBatches_Returned CHECK (ReturnedQuantity <= Quantity)
);

CREATE TABLE dbo.SalePayments
(
    Id        BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_SalePayments PRIMARY KEY,
    SaleId    BIGINT        NOT NULL CONSTRAINT FK_SalePayments_Sales REFERENCES dbo.Sales (Id),
    TenantId  INT           NOT NULL,
    Method    TINYINT       NOT NULL,  -- 1 Cash, 2 Card, 3 MobileWallet, 4 Fawry, 5 InstaPay, 6 InsuranceCredit, 7 LoyaltyPoints, 8 CustomerCredit, 9 OnlinePayment
    Amount    DECIMAL(18,2) NOT NULL,
    Reference NVARCHAR(100) NULL
);

CREATE TABLE dbo.SaleReturns
(
    Id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_SaleReturns PRIMARY KEY,
    TenantId      INT           NOT NULL,
    SaleId        BIGINT        NOT NULL CONSTRAINT FK_SaleReturns_Sales REFERENCES dbo.Sales (Id),
    BranchId      INT           NOT NULL,
    ShiftId       INT           NOT NULL CONSTRAINT FK_SaleReturns_Shifts REFERENCES dbo.Shifts (Id),
    CashierId     INT           NOT NULL,
    RefundMethod  TINYINT       NOT NULL,  -- 1 Cash, 2 OriginalMethod, 3 StoreCredit
    Reason        NVARCHAR(300) NOT NULL,
    RefundTotal   DECIMAL(18,2) NOT NULL,
    ReturnedAtUtc DATETIME2(0)  NOT NULL
);

CREATE TABLE dbo.SaleReturnLines
(
    Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_SaleReturnLines PRIMARY KEY,
    SaleReturnId BIGINT        NOT NULL CONSTRAINT FK_SaleReturnLines_Returns REFERENCES dbo.SaleReturns (Id),
    TenantId     INT           NOT NULL,
    LineNumber   INT           NOT NULL,
    Quantity     INT           NOT NULL,
    IsResaleable BIT           NOT NULL,
    RefundAmount DECIMAL(18,2) NOT NULL
);
-- #endregion

-- #region Tax (BRD 8.9)
CREATE TABLE dbo.EtaDocuments
(
    Id                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_EtaDocuments PRIMARY KEY,
    TenantId           INT           NOT NULL,
    BranchId           INT           NOT NULL,
    Type               TINYINT       NOT NULL,  -- 1 Receipt, 2 Invoice, 3 ReturnReceipt, 4 CreditNote
    SaleId             BIGINT        NULL CONSTRAINT FK_EtaDocuments_Sales REFERENCES dbo.Sales (Id),
    SaleReturnId       BIGINT        NULL CONSTRAINT FK_EtaDocuments_Returns REFERENCES dbo.SaleReturns (Id),
    OriginalDocumentId BIGINT        NULL CONSTRAINT FK_EtaDocuments_Original REFERENCES dbo.EtaDocuments (Id),  -- ACC-06
    Status             TINYINT       NOT NULL,  -- 1 Draft, 2 Queued, 3 Submitted, 4 Valid, 5 Invalid, 6 Cancelled
    Uuid               NVARCHAR(100) NULL,
    LongId             NVARCHAR(200) NULL,
    QrCode             NVARCHAR(MAX) NULL,
    Errors             NVARCHAR(MAX) NULL,
    Attempts           INT           NOT NULL CONSTRAINT DF_EtaDocuments_Attempts DEFAULT (0),
    CreatedAtUtc       DATETIME2(0)  NOT NULL,
    SubmittedAtUtc     DATETIME2(0)  NULL
);
CREATE INDEX IX_EtaDocuments_Queue ON dbo.EtaDocuments (Status, CreatedAtUtc);
CREATE INDEX IX_EtaDocuments_Sale ON dbo.EtaDocuments (TenantId, SaleId);
-- #endregion

-- #region Prescriptions (BRD 8.6)
CREATE TABLE dbo.Patients
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Patients PRIMARY KEY,
    TenantId     INT           NOT NULL CONSTRAINT FK_Patients_Tenants REFERENCES dbo.Tenants (Id),
    FullName     NVARCHAR(150) NOT NULL,
    NationalId   NVARCHAR(14)  NULL,
    Mobile       NVARCHAR(20)  NULL,
    BirthDate    DATE          NULL,
    Gender       TINYINT       NOT NULL CONSTRAINT DF_Patients_Gender DEFAULT (0),  -- 0 Unspecified, 1 Male, 2 Female (CRM-01)
    Address      NVARCHAR(300) NULL,
    Notes        NVARCHAR(500) NULL,
    CreditLimit  DECIMAL(18,2) NULL,  -- CRM-06: NULL means no credit account
    IsAnonymised BIT           NOT NULL CONSTRAINT DF_Patients_IsAnonymised DEFAULT (0),  -- CRM-08, BR-CRM-3
    AnonymisedAtUtc DATETIME2(0) NULL,
    CreatedAtUtc DATETIME2(0)  NOT NULL CONSTRAINT DF_Patients_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_Patients_CreditLimit CHECK (CreditLimit IS NULL OR CreditLimit >= 0)
);
-- CRM-01: one customer per mobile in a tenant.
CREATE UNIQUE INDEX UX_Patients_Mobile ON dbo.Patients (TenantId, Mobile) WHERE Mobile IS NOT NULL;
CREATE INDEX IX_Patients_Name ON dbo.Patients (TenantId, FullName);
CREATE UNIQUE INDEX UQ_Patients_NationalId ON dbo.Patients (TenantId, NationalId) WHERE NationalId IS NOT NULL;
-- The sale's customer (CRM-03); dbo.Sales is created before dbo.Patients, so its key is added here.
ALTER TABLE dbo.Sales ADD CONSTRAINT FK_Sales_Patients FOREIGN KEY (PatientId) REFERENCES dbo.Patients (Id);

CREATE TABLE dbo.PatientAllergies
(
    PatientId    INT           NOT NULL CONSTRAINT FK_PatientAllergies_Patients REFERENCES dbo.Patients (Id),
    TenantId     INT           NOT NULL,
    AllergenCode NVARCHAR(50)  NOT NULL,  -- an ingredient code or a class code
    Note         NVARCHAR(200) NULL,
    CONSTRAINT PK_PatientAllergies PRIMARY KEY (PatientId, AllergenCode)
);

CREATE TABLE dbo.Prescribers
(
    Id            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Prescribers PRIMARY KEY,
    TenantId      INT           NOT NULL CONSTRAINT FK_Prescribers_Tenants REFERENCES dbo.Tenants (Id),
    FullName      NVARCHAR(150) NOT NULL,
    Specialty     NVARCHAR(100) NULL,
    LicenceNumber NVARCHAR(50)  NULL,
    Clinic        NVARCHAR(150) NULL
);
CREATE INDEX IX_Prescribers_Name ON dbo.Prescribers (TenantId, FullName);

CREATE TABLE dbo.Prescriptions
(
    Id                 INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Prescriptions PRIMARY KEY,
    TenantId           INT           NOT NULL,
    BranchId           INT           NOT NULL CONSTRAINT FK_Prescriptions_Branches REFERENCES dbo.Branches (Id),
    PatientId          INT           NOT NULL CONSTRAINT FK_Prescriptions_Patients REFERENCES dbo.Patients (Id),
    PrescriberId       INT           NOT NULL CONSTRAINT FK_Prescriptions_Prescribers REFERENCES dbo.Prescribers (Id),
    PrescriptionNumber NVARCHAR(50)  NULL,
    PrescribedOn       DATE          NOT NULL,
    Diagnosis          NVARCHAR(300) NULL,
    Status             TINYINT       NOT NULL,  -- 1 Open, 2 PartiallyDispensed, 3 Completed, 4 Cancelled
    RecordedBy         INT           NOT NULL CONSTRAINT FK_Prescriptions_Users REFERENCES dbo.Users (Id),
    RecordedAtUtc      DATETIME2(0)  NOT NULL
);
CREATE INDEX IX_Prescriptions_Patient ON dbo.Prescriptions (TenantId, PatientId);
CREATE INDEX IX_Prescriptions_Open ON dbo.Prescriptions (TenantId, Status) WHERE Status IN (1, 2);

CREATE TABLE dbo.PrescriptionLines
(
    PrescriptionId     INT           NOT NULL CONSTRAINT FK_PrescriptionLines_Prescriptions REFERENCES dbo.Prescriptions (Id),
    LineNumber         INT           NOT NULL,
    TenantId           INT           NOT NULL,
    ItemId             INT           NOT NULL CONSTRAINT FK_PrescriptionLines_Items REFERENCES dbo.Items (Id),
    ItemName           NVARCHAR(200) NOT NULL,
    Unit               TINYINT       NOT NULL,
    Quantity           INT           NOT NULL CONSTRAINT CK_PrescriptionLines_Quantity CHECK (Quantity > 0),
    RefillsAllowed     INT           NOT NULL CONSTRAINT CK_PrescriptionLines_Refills CHECK (RefillsAllowed BETWEEN 0 AND 12),
    BaseUnitsPerUnit   INT           NOT NULL,
    DoseUnits          DECIMAL(9,3)  NULL,
    FrequencyPerDay    INT           NULL,
    DurationDays       INT           NULL,
    Instructions       NVARCHAR(300) NULL,
    DispensedBaseUnits INT           NOT NULL CONSTRAINT DF_PrescriptionLines_Dispensed DEFAULT (0),
    CONSTRAINT PK_PrescriptionLines PRIMARY KEY (PrescriptionId, LineNumber),
    -- RX-06: the final guard against dispensing more than the first fill plus the refills.
    CONSTRAINT CK_PrescriptionLines_Dispensed
        CHECK (DispensedBaseUnits >= 0 AND DispensedBaseUnits <= Quantity * (1 + RefillsAllowed) * BaseUnitsPerUnit)
);

-- RX-05 / BR-RX-3: the image itself is stored encrypted outside the database; this is its index.
CREATE TABLE dbo.PrescriptionImages
(
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PrescriptionImages PRIMARY KEY,
    TenantId       INT           NOT NULL,
    PrescriptionId INT           NOT NULL CONSTRAINT FK_PrescriptionImages_Prescriptions REFERENCES dbo.Prescriptions (Id),
    StorageKey     NVARCHAR(200) NOT NULL,
    ContentType    NVARCHAR(50)  NOT NULL,
    SizeBytes      INT           NOT NULL,
    UploadedBy     INT           NOT NULL CONSTRAINT FK_PrescriptionImages_Users REFERENCES dbo.Users (Id),
    UploadedAtUtc  DATETIME2(0)  NOT NULL
);

CREATE TABLE dbo.Dispenses
(
    Id                  BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Dispenses PRIMARY KEY,
    TenantId            INT            NOT NULL,
    BranchId            INT            NOT NULL CONSTRAINT FK_Dispenses_Branches REFERENCES dbo.Branches (Id),
    PrescriptionId      INT            NULL CONSTRAINT FK_Dispenses_Prescriptions REFERENCES dbo.Prescriptions (Id),
    PatientId           INT            NULL CONSTRAINT FK_Dispenses_Patients REFERENCES dbo.Patients (Id),
    SaleId              BIGINT         NOT NULL CONSTRAINT FK_Dispenses_Sales REFERENCES dbo.Sales (Id),
    PharmacistId        INT            NOT NULL CONSTRAINT FK_Dispenses_Users REFERENCES dbo.Users (Id),
    CounsellingNote     NVARCHAR(1000) NULL,  -- RX-10
    PrescriptionPending BIT            NOT NULL, -- BR-RX-1 "record later"
    DispensedAtUtc      DATETIME2(0)   NOT NULL
);
CREATE INDEX IX_Dispenses_Patient ON dbo.Dispenses (TenantId, PatientId, DispensedAtUtc DESC);
CREATE INDEX IX_Dispenses_Sale ON dbo.Dispenses (TenantId, SaleId);

CREATE TABLE dbo.DispenseLines
(
    DispenseId             BIGINT NOT NULL CONSTRAINT FK_DispenseLines_Dispenses REFERENCES dbo.Dispenses (Id),
    SaleLineNumber         INT    NOT NULL,
    TenantId               INT    NOT NULL,
    PrescriptionLineNumber INT    NULL,
    ItemId                 INT    NOT NULL,
    BaseUnits              INT    NOT NULL,
    CONSTRAINT PK_DispenseLines PRIMARY KEY (DispenseId, SaleLineNumber)
);

-- Key data "Dispense": the alerts shown and the overrides with their reasons (RX-03, BR-RX-2).
CREATE TABLE dbo.DispenseAlerts
(
    Id             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DispenseAlerts PRIMARY KEY,
    DispenseId     BIGINT        NOT NULL CONSTRAINT FK_DispenseAlerts_Dispenses REFERENCES dbo.Dispenses (Id),
    TenantId       INT           NOT NULL,
    Code           NVARCHAR(150) NOT NULL,
    Type           TINYINT       NOT NULL,
    Severity       TINYINT       NOT NULL,
    Message        NVARCHAR(600) NOT NULL,
    OverrideReason NVARCHAR(500) NULL
);
-- #endregion

-- #region Controlled drugs register (BRD 8.7)
CREATE TABLE dbo.ControlledRegister
(
    Id                  BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ControlledRegister PRIMARY KEY,
    TenantId            INT           NOT NULL,
    BranchId            INT           NOT NULL CONSTRAINT FK_ControlledRegister_Branches REFERENCES dbo.Branches (Id),
    ItemId              INT           NOT NULL CONSTRAINT FK_ControlledRegister_Items REFERENCES dbo.Items (Id),
    BatchId             INT           NULL CONSTRAINT FK_ControlledRegister_Batches REFERENCES dbo.Batches (Id),
    Type                TINYINT       NOT NULL,  -- 1 Purchase, 2 Dispense, 3 Destruction, 4 Adjustment, 5 Correction, 6 TransferOut, 7 TransferIn
    Quantity            INT           NOT NULL,  -- signed, smallest unit
    Balance             INT           NOT NULL CONSTRAINT CK_ControlledRegister_Balance CHECK (Balance >= 0),
    OccurredAtUtc       DATETIME2(0)  NOT NULL,
    DocumentType        NVARCHAR(30)  NOT NULL,
    DocumentId          BIGINT        NOT NULL,
    PatientId           INT           NULL,
    PatientName         NVARCHAR(150) NULL,
    PatientNationalId   NVARCHAR(14)  NULL,
    PrescriberName      NVARCHAR(150) NULL,
    PrescriberLicence   NVARCHAR(50)  NULL,
    PrescriptionId      INT           NULL,
    PrescriptionNumber  NVARCHAR(50)  NULL,
    PrescriptionDate    DATE          NULL,
    PrescriptionImageId INT           NULL,
    PharmacistId        INT           NOT NULL CONSTRAINT FK_ControlledRegister_Users REFERENCES dbo.Users (Id),
    CorrectsEntryId     BIGINT        NULL CONSTRAINT FK_ControlledRegister_Corrects REFERENCES dbo.ControlledRegister (Id),
    Note                NVARCHAR(500) NULL,
    RecordedAtUtc       DATETIME2(0)  NOT NULL CONSTRAINT DF_ControlledRegister_RecordedAtUtc DEFAULT (SYSUTCDATETIME())
);
CREATE INDEX IX_ControlledRegister_Item ON dbo.ControlledRegister (TenantId, BranchId, ItemId, Id);
CREATE INDEX IX_ControlledRegister_Patient ON dbo.ControlledRegister (TenantId, PatientId, ItemId, OccurredAtUtc)
    WHERE PatientId IS NOT NULL;
GO

-- CTL-05 / BR-CTL-2: register entries cannot be changed or deleted by any role, Owner included.
CREATE TRIGGER dbo.TR_ControlledRegister_Immutable ON dbo.ControlledRegister
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 51001, 'Controlled register entries are append-only: add a correction entry instead.', 1;
END
GO

-- CTL-06: signed weekly counts of the locked cabinet.
CREATE TABLE dbo.ControlledBalanceChecks
(
    Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ControlledBalanceChecks PRIMARY KEY,
    TenantId        INT           NOT NULL,
    BranchId        INT           NOT NULL CONSTRAINT FK_ControlledBalanceChecks_Branches REFERENCES dbo.Branches (Id),
    ItemId          INT           NOT NULL CONSTRAINT FK_ControlledBalanceChecks_Items REFERENCES dbo.Items (Id),
    CountedQuantity INT           NOT NULL,
    RegisterBalance INT           NOT NULL,
    StockQuantity   INT           NOT NULL,
    IsMismatch      BIT           NOT NULL,
    PharmacistId    INT           NOT NULL CONSTRAINT FK_ControlledBalanceChecks_Users REFERENCES dbo.Users (Id),
    Note            NVARCHAR(500) NULL,
    CheckedAtUtc    DATETIME2(0)  NOT NULL
);
CREATE INDEX IX_ControlledBalanceChecks_Item ON dbo.ControlledBalanceChecks (TenantId, BranchId, ItemId, CheckedAtUtc DESC);
GO

-- A signed count is evidence for the inspector: it cannot be changed either.
CREATE TRIGGER dbo.TR_ControlledBalanceChecks_Immutable ON dbo.ControlledBalanceChecks
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 51002, 'Balance checks are signed records and cannot be changed or deleted.', 1;
END
GO
-- #endregion

-- #region Multi-branch and warehouse (BRD 8.8)
-- MBR-02: per-branch price, min/max and visibility; a missing row means "use the central item".
CREATE TABLE dbo.BranchItemSettings
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_BranchItemSettings PRIMARY KEY,
    TenantId     INT           NOT NULL,
    BranchId     INT           NOT NULL CONSTRAINT FK_BranchItemSettings_Branches REFERENCES dbo.Branches (Id),
    ItemId       INT           NOT NULL CONSTRAINT FK_BranchItemSettings_Items REFERENCES dbo.Items (Id),
    SellingPrice DECIMAL(18,2) NULL CONSTRAINT CK_BranchItemSettings_Price CHECK (SellingPrice > 0),
    MinStock     INT           NULL,
    MaxStock     INT           NULL,
    IsHidden     BIT           NOT NULL CONSTRAINT DF_BranchItemSettings_IsHidden DEFAULT (0),
    CONSTRAINT UQ_BranchItemSettings UNIQUE (TenantId, BranchId, ItemId),
    CONSTRAINT CK_BranchItemSettings_MinMax CHECK (MinStock IS NULL OR MaxStock IS NULL OR MinStock <= MaxStock)
);

CREATE TABLE dbo.Transfers
(
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Transfers PRIMARY KEY,
    TenantId       INT           NOT NULL,
    FromBranchId   INT           NOT NULL CONSTRAINT FK_Transfers_From REFERENCES dbo.Branches (Id),
    ToBranchId     INT           NOT NULL CONSTRAINT FK_Transfers_To REFERENCES dbo.Branches (Id),
    Status         TINYINT       NOT NULL,  -- 1 Requested, 2 Approved, 3 InTransit, 4 Received, 5 ReceivedWithShortage, 6 Rejected, 7 Cancelled
    IsDirect       BIT           NOT NULL,  -- MBR-04
    Note           NVARCHAR(300) NULL,
    RequestedBy    INT           NOT NULL CONSTRAINT FK_Transfers_RequestedBy REFERENCES dbo.Users (Id),
    RequestedAtUtc DATETIME2(0)  NOT NULL,
    ApprovedBy     INT           NULL,
    ApprovedAtUtc  DATETIME2(0)  NULL,
    ShippedBy      INT           NULL,
    ShippedAtUtc   DATETIME2(0)  NULL,
    ReceivedBy     INT           NULL,
    ReceivedAtUtc  DATETIME2(0)  NULL,
    ClosingNote    NVARCHAR(300) NULL,
    CONSTRAINT CK_Transfers_Locations CHECK (FromBranchId <> ToBranchId)
);
CREATE INDEX IX_Transfers_Open ON dbo.Transfers (TenantId, Status) INCLUDE (FromBranchId, ToBranchId);

CREATE TABLE dbo.TransferLines
(
    TransferId        INT           NOT NULL CONSTRAINT FK_TransferLines_Transfers REFERENCES dbo.Transfers (Id),
    LineNumber        INT           NOT NULL,
    TenantId          INT           NOT NULL,
    ItemId            INT           NOT NULL CONSTRAINT FK_TransferLines_Items REFERENCES dbo.Items (Id),
    ItemName          NVARCHAR(200) NOT NULL,
    RequestedQuantity INT           NOT NULL CONSTRAINT CK_TransferLines_Quantity CHECK (RequestedQuantity > 0),  -- smallest unit
    CONSTRAINT PK_TransferLines PRIMARY KEY (TransferId, LineNumber)
);

-- BR-MBR-2: batch number, expiry and cost travel with the stock. While QuantityReceived is NULL the
-- units are in transit (BR-MBR-1); afterwards QuantitySent - QuantityReceived is the shortage (AC-MBR-1).
CREATE TABLE dbo.TransferBatches
(
    TransferId         INT           NOT NULL CONSTRAINT FK_TransferBatches_Transfers REFERENCES dbo.Transfers (Id),
    SourceBatchId      INT           NOT NULL CONSTRAINT FK_TransferBatches_Source REFERENCES dbo.Batches (Id),
    TenantId           INT           NOT NULL,
    LineNumber         INT           NOT NULL,
    BatchNumber        NVARCHAR(50)  NOT NULL,
    ExpiryDate         DATE          NOT NULL,
    UnitCost           DECIMAL(18,6) NOT NULL,
    QuantitySent       INT           NOT NULL CONSTRAINT CK_TransferBatches_Sent CHECK (QuantitySent > 0),
    QuantityReceived   INT           NULL,
    DestinationBatchId INT           NULL CONSTRAINT FK_TransferBatches_Destination REFERENCES dbo.Batches (Id),
    CONSTRAINT PK_TransferBatches PRIMARY KEY (TransferId, SourceBatchId),
    CONSTRAINT CK_TransferBatches_Received CHECK (QuantityReceived IS NULL OR QuantityReceived BETWEEN 0 AND QuantitySent)
);
-- #endregion

-- #region Insurance (BRD 8.10)
CREATE TABLE dbo.Insurers
(
    Id       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Insurers PRIMARY KEY,
    TenantId INT           NOT NULL CONSTRAINT FK_Insurers_Tenants REFERENCES dbo.Tenants (Id),
    Name     NVARCHAR(150) NOT NULL,
    Code     NVARCHAR(30)  NOT NULL,
    IsActive BIT           NOT NULL CONSTRAINT DF_Insurers_IsActive DEFAULT (1),
    CONSTRAINT UQ_Insurers_Code UNIQUE (TenantId, Code)
);

-- INS-01: coverage per category, co-pay, limits and the formulary of one contract plan.
CREATE TABLE dbo.InsurancePlans
(
    Id                      INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InsurancePlans PRIMARY KEY,
    TenantId                INT           NOT NULL,
    InsurerId               INT           NOT NULL CONSTRAINT FK_InsurancePlans_Insurers REFERENCES dbo.Insurers (Id),
    Name                    NVARCHAR(150) NOT NULL,
    ValidFrom               DATE          NOT NULL,
    ValidTo                 DATE          NOT NULL,
    PrescriptionCoverage    DECIMAL(5,2)  NOT NULL,
    OverTheCounterCoverage  DECIMAL(5,2)  NOT NULL,
    ControlledCoverage      DECIMAL(5,2)  NOT NULL,
    FixedCoPayPerVisit      DECIMAL(18,2) NOT NULL,
    PerVisitLimit           DECIMAL(18,2) NULL,
    AnnualLimit             DECIMAL(18,2) NULL,
    FormularyMode           TINYINT       NOT NULL,  -- 1 Open, 2 Closed
    ContractDiscountPercent DECIMAL(5,2)  NOT NULL,
    CONSTRAINT CK_InsurancePlans_Dates CHECK (ValidTo >= ValidFrom),
    CONSTRAINT CK_InsurancePlans_Coverage CHECK (PrescriptionCoverage BETWEEN 0 AND 100 AND OverTheCounterCoverage BETWEEN 0 AND 100
                                                 AND ControlledCoverage BETWEEN 0 AND 100)
);

-- INS-01 formulary and BR-INS-2 contract prices (box price, VAT included).
CREATE TABLE dbo.InsurancePlanItems
(
    PlanId        INT           NOT NULL CONSTRAINT FK_InsurancePlanItems_Plans REFERENCES dbo.InsurancePlans (Id),
    ItemId        INT           NOT NULL CONSTRAINT FK_InsurancePlanItems_Items REFERENCES dbo.Items (Id),
    TenantId      INT           NOT NULL,
    [Rule]        TINYINT       NOT NULL,  -- 1 Covered, 2 Excluded, 3 RequiresApproval
    ContractPrice DECIMAL(18,2) NULL,
    CONSTRAINT PK_InsurancePlanItems PRIMARY KEY (PlanId, ItemId)
);

CREATE TABLE dbo.InsuranceCards
(
    Id                INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InsuranceCards PRIMARY KEY,
    TenantId          INT           NOT NULL,
    PatientId         INT           NOT NULL CONSTRAINT FK_InsuranceCards_Patients REFERENCES dbo.Patients (Id),
    PlanId            INT           NOT NULL CONSTRAINT FK_InsuranceCards_Plans REFERENCES dbo.InsurancePlans (Id),
    MemberId          NVARCHAR(50)  NOT NULL,
    ValidFrom         DATE          NOT NULL,
    ValidTo           DATE          NOT NULL,
    PrincipalMemberId NVARCHAR(50)  NULL,  -- INS-02 dependants
    Relationship      NVARCHAR(50)  NULL,
    ImageKey          NVARCHAR(200) NULL,  -- encrypted in the document store
    IsActive          BIT           NOT NULL CONSTRAINT DF_InsuranceCards_IsActive DEFAULT (1),
    CONSTRAINT UQ_InsuranceCards_Member UNIQUE (TenantId, PlanId, MemberId)
);
CREATE INDEX IX_InsuranceCards_Patient ON dbo.InsuranceCards (TenantId, PatientId);

CREATE TABLE dbo.PreApprovals
(
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PreApprovals PRIMARY KEY,
    TenantId       INT           NOT NULL,
    CardId         INT           NOT NULL CONSTRAINT FK_PreApprovals_Cards REFERENCES dbo.InsuranceCards (Id),
    PrescriptionId INT           NULL CONSTRAINT FK_PreApprovals_Prescriptions REFERENCES dbo.Prescriptions (Id),
    Status         TINYINT       NOT NULL,  -- 1 Pending, 2 Approved, 3 Partial, 4 Rejected
    ApprovalNumber NVARCHAR(50)  NULL,
    Note           NVARCHAR(300) NULL,
    DocumentKey    NVARCHAR(200) NULL,  -- INS-06
    RequestedAtUtc DATETIME2(0)  NOT NULL,
    DecidedAtUtc   DATETIME2(0)  NULL,
    UsedBySaleId   BIGINT        NULL CONSTRAINT FK_PreApprovals_Sales REFERENCES dbo.Sales (Id)
);
CREATE INDEX IX_PreApprovals_Status ON dbo.PreApprovals (TenantId, Status);

CREATE TABLE dbo.PreApprovalLines
(
    PreApprovalId     INT NOT NULL CONSTRAINT FK_PreApprovalLines_PreApprovals REFERENCES dbo.PreApprovals (Id),
    ItemId            INT NOT NULL CONSTRAINT FK_PreApprovalLines_Items REFERENCES dbo.Items (Id),
    TenantId          INT NOT NULL,
    RequestedQuantity INT NOT NULL,
    ApprovedQuantity  INT NULL,
    CONSTRAINT PK_PreApprovalLines PRIMARY KEY (PreApprovalId, ItemId),
    CONSTRAINT CK_PreApprovalLines_Approved CHECK (ApprovedQuantity IS NULL OR ApprovedQuantity BETWEEN 0 AND RequestedQuantity)
);

CREATE TABLE dbo.ClaimBatches
(
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ClaimBatches PRIMARY KEY,
    TenantId       INT           NOT NULL,
    InsurerId      INT           NOT NULL CONSTRAINT FK_ClaimBatches_Insurers REFERENCES dbo.Insurers (Id),
    [Year]         INT           NOT NULL,
    [Month]        INT           NOT NULL,
    Status         TINYINT       NOT NULL,  -- 1 Draft, 2 Submitted, 3 Settled
    SaleCount      INT           NOT NULL,
    ClaimedTotal   DECIMAL(18,2) NOT NULL,
    PaidTotal      DECIMAL(18,2) NOT NULL CONSTRAINT DF_ClaimBatches_Paid DEFAULT (0),
    RejectedTotal  DECIMAL(18,2) NOT NULL CONSTRAINT DF_ClaimBatches_Rejected DEFAULT (0),
    CreatedAtUtc   DATETIME2(0)  NOT NULL,
    SubmittedAtUtc DATETIME2(0)  NULL
);
CREATE INDEX IX_ClaimBatches_Insurer ON dbo.ClaimBatches (TenantId, InsurerId, [Year], [Month]);

-- Key data "Insurance sale": the insurer's side of one receipt (INS-05).
CREATE TABLE dbo.InsuranceSales
(
    Id                   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InsuranceSales PRIMARY KEY,
    TenantId             INT           NOT NULL,
    SaleId               BIGINT        NOT NULL CONSTRAINT FK_InsuranceSales_Sales REFERENCES dbo.Sales (Id),
    BranchId             INT           NOT NULL,
    CardId               INT           NOT NULL CONSTRAINT FK_InsuranceSales_Cards REFERENCES dbo.InsuranceCards (Id),
    PlanId               INT           NOT NULL,
    InsurerId            INT           NOT NULL CONSTRAINT FK_InsuranceSales_Insurers REFERENCES dbo.Insurers (Id),
    PrescriptionId       INT           NULL CONSTRAINT FK_InsuranceSales_Prescriptions REFERENCES dbo.Prescriptions (Id),
    PreApprovalId        INT           NULL CONSTRAINT FK_InsuranceSales_PreApprovals REFERENCES dbo.PreApprovals (Id),
    EligibilityReference NVARCHAR(100) NOT NULL,
    InsurerShare         DECIMAL(18,2) NOT NULL,
    PatientShare         DECIMAL(18,2) NOT NULL,
    ClaimAmount          DECIMAL(18,2) NOT NULL,  -- the current claim: the share, or the rejected part when resubmitted
    Status               TINYINT       NOT NULL,  -- 1 Unclaimed, 2 Claimed, 3 Paid, 4 PartiallyPaid, 5 Rejected
    ClaimBatchId         INT           NULL CONSTRAINT FK_InsuranceSales_Batches REFERENCES dbo.ClaimBatches (Id),
    PaidAmount           DECIMAL(18,2) NOT NULL CONSTRAINT DF_InsuranceSales_Paid DEFAULT (0),  -- all claims together
    RejectedAmount       DECIMAL(18,2) NOT NULL CONSTRAINT DF_InsuranceSales_Rejected DEFAULT (0),
    RejectionReason      NVARCHAR(300) NULL,
    ResubmissionCount    INT           NOT NULL CONSTRAINT DF_InsuranceSales_Resubmissions DEFAULT (0),
    SoldAtUtc            DATETIME2(0)  NOT NULL,
    CONSTRAINT UQ_InsuranceSales_Sale UNIQUE (SaleId)
);
CREATE INDEX IX_InsuranceSales_Claim ON dbo.InsuranceSales (TenantId, InsurerId, Status, SoldAtUtc);
CREATE INDEX IX_InsuranceSales_Card ON dbo.InsuranceSales (TenantId, CardId, SoldAtUtc);

CREATE TABLE dbo.InsuranceSaleLines
(
    InsuranceSaleId BIGINT        NOT NULL CONSTRAINT FK_InsuranceSaleLines_Sales REFERENCES dbo.InsuranceSales (Id),
    SaleLineNumber  INT           NOT NULL,
    TenantId        INT           NOT NULL,
    ItemId          INT           NOT NULL,
    LineTotal       DECIMAL(18,2) NOT NULL,
    CoveragePercent DECIMAL(5,2)  NOT NULL,
    InsurerShare    DECIMAL(18,2) NOT NULL,
    PatientShare    DECIMAL(18,2) NOT NULL,
    Note            NVARCHAR(200) NULL,
    CONSTRAINT PK_InsuranceSaleLines PRIMARY KEY (InsuranceSaleId, SaleLineNumber)
);

-- INS-08: money received from an insurer against a batch.
CREATE TABLE dbo.InsurerPayments
(
    Id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_InsurerPayments PRIMARY KEY,
    TenantId      INT           NOT NULL,
    ClaimBatchId  INT           NOT NULL CONSTRAINT FK_InsurerPayments_Batches REFERENCES dbo.ClaimBatches (Id),
    Amount        DECIMAL(18,2) NOT NULL,
    Reference     NVARCHAR(100) NOT NULL,
    ReceivedOn    DATE          NOT NULL,
    RecordedBy    INT           NOT NULL CONSTRAINT FK_InsurerPayments_Users REFERENCES dbo.Users (Id),
    RecordedAtUtc DATETIME2(0)  NOT NULL
);
-- #endregion

-- #region Customers and loyalty (BRD 8.11)
CREATE INDEX IX_Sales_Patient ON dbo.Sales (TenantId, PatientId, SoldAtUtc) WHERE PatientId IS NOT NULL;

-- CRM-01: long-term conditions (health data, BR-CRM-2).
CREATE TABLE dbo.PatientConditions
(
    PatientId     INT           NOT NULL CONSTRAINT FK_PatientConditions_Patients REFERENCES dbo.Patients (Id),
    TenantId      INT           NOT NULL,
    ConditionCode NVARCHAR(50)  NOT NULL,
    Note          NVARCHAR(200) NULL,
    CONSTRAINT PK_PatientConditions PRIMARY KEY (PatientId, ConditionCode)
);
CREATE INDEX IX_PatientConditions_Code ON dbo.PatientConditions (TenantId, ConditionCode);

-- CRM-02: every consent decision, never updated; the latest per type applies.
CREATE TABLE dbo.PatientConsents
(
    Id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_PatientConsents PRIMARY KEY,
    TenantId      INT          NOT NULL,
    PatientId     INT          NOT NULL CONSTRAINT FK_PatientConsents_Patients REFERENCES dbo.Patients (Id),
    Type          TINYINT      NOT NULL,  -- 1 DataProcessing, 2 Marketing, 3 RefillReminders
    Granted       BIT          NOT NULL,
    Channel       TINYINT      NOT NULL,  -- 1 InPerson, 2 Phone, 3 WhatsApp, 4 Sms, 5 App
    RecordedAtUtc DATETIME2(0) NOT NULL,
    RecordedBy    INT          NOT NULL CONSTRAINT FK_PatientConsents_Users REFERENCES dbo.Users (Id)
);
CREATE INDEX IX_PatientConsents_Patient ON dbo.PatientConsents (TenantId, PatientId, Type, Id);

-- CRM-04: the tenant's points programme, its tiers and the items that earn nothing.
CREATE TABLE dbo.LoyaltyPrograms
(
    TenantId                 INT           NOT NULL CONSTRAINT PK_LoyaltyPrograms PRIMARY KEY
                                           CONSTRAINT FK_LoyaltyPrograms_Tenants REFERENCES dbo.Tenants (Id),
    IsEnabled                BIT           NOT NULL,
    PointsPerEgp             DECIMAL(9,4)  NOT NULL,
    PrescriptionMultiplier   DECIMAL(5,2)  NOT NULL,
    OverTheCounterMultiplier DECIMAL(5,2)  NOT NULL,
    ControlledMultiplier     DECIMAL(5,2)  NOT NULL,
    PointValue               DECIMAL(9,4)  NOT NULL,  -- EGP per point
    MinRedeemPoints          INT           NOT NULL,
    ExpiryMonths             INT           NOT NULL   -- 0: points never expire
);

CREATE TABLE dbo.LoyaltyTiers
(
    TenantId         INT          NOT NULL CONSTRAINT FK_LoyaltyTiers_Programs REFERENCES dbo.LoyaltyPrograms (TenantId),
    Name             NVARCHAR(50) NOT NULL,
    MinPointsPerYear INT          NOT NULL,
    EarnMultiplier   DECIMAL(5,2) NOT NULL,
    CONSTRAINT PK_LoyaltyTiers PRIMARY KEY (TenantId, Name)
);

CREATE TABLE dbo.LoyaltyExcludedItems
(
    TenantId INT NOT NULL CONSTRAINT FK_LoyaltyExcludedItems_Programs REFERENCES dbo.LoyaltyPrograms (TenantId),
    ItemId   INT NOT NULL CONSTRAINT FK_LoyaltyExcludedItems_Items REFERENCES dbo.Items (Id),
    CONSTRAINT PK_LoyaltyExcludedItems PRIMARY KEY (TenantId, ItemId)
);

-- Key data "Loyalty transaction". A positive entry is a lot: RemainingPoints falls as points are used or expire.
CREATE TABLE dbo.LoyaltyEntries
(
    Id              BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_LoyaltyEntries PRIMARY KEY,
    TenantId        INT           NOT NULL,
    PatientId       INT           NOT NULL CONSTRAINT FK_LoyaltyEntries_Patients REFERENCES dbo.Patients (Id),
    Type            TINYINT       NOT NULL,  -- 1 Earn, 2 Redeem, 3 Expire, 4 ReturnReversal, 5 Adjustment
    Points          INT           NOT NULL,
    SaleId          BIGINT        NULL CONSTRAINT FK_LoyaltyEntries_Sales REFERENCES dbo.Sales (Id),
    SaleReturnId    BIGINT        NULL,
    ExpiresOn       DATE          NULL,
    RemainingPoints INT           NULL,
    Note            NVARCHAR(300) NULL,
    CreatedAtUtc    DATETIME2(0)  NOT NULL,
    CONSTRAINT CK_LoyaltyEntries_Remaining CHECK (RemainingPoints IS NULL OR RemainingPoints BETWEEN 0 AND Points)
);
CREATE INDEX IX_LoyaltyEntries_Patient ON dbo.LoyaltyEntries (TenantId, PatientId, Id);
CREATE INDEX IX_LoyaltyEntries_OpenLots ON dbo.LoyaltyEntries (ExpiresOn) INCLUDE (RemainingPoints) WHERE RemainingPoints > 0;
CREATE INDEX IX_LoyaltyEntries_Sale ON dbo.LoyaltyEntries (TenantId, SaleId) WHERE SaleId IS NOT NULL;

-- CRM-06: the customer's statement. A positive amount raises what they owe.
CREATE TABLE dbo.CreditEntries
(
    Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_CreditEntries PRIMARY KEY,
    TenantId     INT           NOT NULL,
    PatientId    INT           NOT NULL CONSTRAINT FK_CreditEntries_Patients REFERENCES dbo.Patients (Id),
    BranchId     INT           NULL CONSTRAINT FK_CreditEntries_Branches REFERENCES dbo.Branches (Id),
    Type         TINYINT       NOT NULL,  -- 1 Charge, 2 Payment, 3 Refund, 4 Adjustment
    Amount       DECIMAL(18,2) NOT NULL,
    SaleId       BIGINT        NULL CONSTRAINT FK_CreditEntries_Sales REFERENCES dbo.Sales (Id),
    SaleReturnId BIGINT        NULL,
    Method       TINYINT       NULL,
    Reference    NVARCHAR(100) NULL,
    Note         NVARCHAR(300) NULL,
    CreatedBy    INT           NOT NULL CONSTRAINT FK_CreditEntries_Users REFERENCES dbo.Users (Id),
    CreatedAtUtc DATETIME2(0)  NOT NULL,
    CONSTRAINT CK_CreditEntries_Amount CHECK (Amount <> 0)
);
CREATE INDEX IX_CreditEntries_Patient ON dbo.CreditEntries (TenantId, PatientId, CreatedAtUtc) INCLUDE (Amount);

-- CRM-05 / AC-CRM-1.
CREATE TABLE dbo.RefillReminders
(
    Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_RefillReminders PRIMARY KEY,
    TenantId     INT           NOT NULL,
    PatientId    INT           NOT NULL CONSTRAINT FK_RefillReminders_Patients REFERENCES dbo.Patients (Id),
    ItemId       INT           NOT NULL CONSTRAINT FK_RefillReminders_Items REFERENCES dbo.Items (Id),
    BranchId     INT           NOT NULL CONSTRAINT FK_RefillReminders_Branches REFERENCES dbo.Branches (Id),
    SaleId       BIGINT        NULL CONSTRAINT FK_RefillReminders_Sales REFERENCES dbo.Sales (Id),
    DispensedOn  DATE          NOT NULL,
    DaysOfSupply INT           NOT NULL,
    RunsOutOn    DATE          NOT NULL,
    DueOn        DATE          NOT NULL,
    Status       TINYINT       NOT NULL,  -- 1 Scheduled, 2 Sent, 3 Skipped, 4 Cancelled
    MessageId    BIGINT        NULL,
    Note         NVARCHAR(200) NULL,
    CONSTRAINT CK_RefillReminders_Days CHECK (DaysOfSupply > 0)
);
CREATE INDEX IX_RefillReminders_Due ON dbo.RefillReminders (Status, DueOn) WHERE Status = 1;
CREATE INDEX IX_RefillReminders_Patient ON dbo.RefillReminders (TenantId, PatientId, ItemId, Status);

-- The queue of WhatsApp / SMS messages (reminders and campaigns).
CREATE TABLE dbo.OutboundMessages
(
    Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_OutboundMessages PRIMARY KEY,
    TenantId          INT            NOT NULL,
    PatientId         INT            NULL CONSTRAINT FK_OutboundMessages_Patients REFERENCES dbo.Patients (Id),  -- NULL: to staff (REP-08)
    Channel           TINYINT        NOT NULL,  -- 1 WhatsApp, 2 Sms
    Mobile            NVARCHAR(20)   NOT NULL,
    Body              NVARCHAR(1000) NOT NULL,
    Purpose           TINYINT        NOT NULL,  -- 1 RefillReminder, 2 Campaign, 3 OrderUpdate, 4 Report, 5 Alert
    ReferenceId       BIGINT         NOT NULL,
    Status            TINYINT        NOT NULL,  -- 1 Queued, 2 Sent, 3 Failed, 4 Cancelled, 5 Delivered, 6 Read (BR-INT-1)
    Attempts          INT            NOT NULL CONSTRAINT DF_OutboundMessages_Attempts DEFAULT (0),
    LastError         NVARCHAR(300)  NULL,
    ProviderMessageId NVARCHAR(100)  NULL,  -- WhatsApp: the wamid its status callbacks name
    CreatedAtUtc      DATETIME2(0)   NOT NULL,
    SentAtUtc         DATETIME2(0)   NULL,
    DeliveredAtUtc    DATETIME2(0)   NULL,
    ReadAtUtc         DATETIME2(0)   NULL,
    NextAttemptAtUtc  DATETIME2(0)   NULL,  -- waits until then (no provider yet for the pharmacy)
    TemplateParametersJson NVARCHAR(2000) NULL  -- INT-02: the WhatsApp template's variables, in order
);
CREATE INDEX IX_OutboundMessages_Queue ON dbo.OutboundMessages (Status, Id) INCLUDE (NextAttemptAtUtc) WHERE Status = 1;
CREATE INDEX IX_OutboundMessages_Provider ON dbo.OutboundMessages (ProviderMessageId) WHERE ProviderMessageId IS NOT NULL;
CREATE INDEX IX_OutboundMessages_Reference ON dbo.OutboundMessages (TenantId, Purpose, ReferenceId);

-- CRM-07.
CREATE TABLE dbo.Campaigns
(
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Campaigns PRIMARY KEY,
    TenantId       INT            NOT NULL,
    Name           NVARCHAR(150)  NOT NULL,
    Channel        TINYINT        NOT NULL,
    Body           NVARCHAR(1000) NOT NULL,
    ConditionCode  NVARCHAR(50)   NULL,
    InactiveDays   INT            NULL,
    BranchId       INT            NULL,
    TierName       NVARCHAR(50)   NULL,
    Status         TINYINT        NOT NULL,  -- 1 Draft, 2 Sent
    MatchedCount   INT            NOT NULL CONSTRAINT DF_Campaigns_Matched DEFAULT (0),
    RecipientCount INT            NOT NULL CONSTRAINT DF_Campaigns_Recipients DEFAULT (0),
    CreatedBy      INT            NOT NULL CONSTRAINT FK_Campaigns_Users REFERENCES dbo.Users (Id),
    CreatedAtUtc   DATETIME2(0)   NOT NULL,
    SentAtUtc      DATETIME2(0)   NULL
);
-- #endregion

-- #region Online orders and delivery (BRD 8.12)
-- ONL-06: the areas a branch delivers to, with fee, minimum order and time.
CREATE TABLE dbo.DeliveryZones
(
    Id         INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DeliveryZones PRIMARY KEY,
    TenantId   INT           NOT NULL,
    BranchId   INT           NOT NULL CONSTRAINT FK_DeliveryZones_Branches REFERENCES dbo.Branches (Id),
    Name       NVARCHAR(100) NOT NULL,
    Fee        DECIMAL(18,2) NOT NULL CONSTRAINT CK_DeliveryZones_Fee CHECK (Fee >= 0),
    MinOrder   DECIMAL(18,2) NOT NULL CONSTRAINT CK_DeliveryZones_Min CHECK (MinOrder >= 0),
    EtaMinutes INT           NOT NULL CONSTRAINT CK_DeliveryZones_Eta CHECK (EtaMinutes > 0),
    IsActive   BIT           NOT NULL
);

CREATE TABLE dbo.DeliveryZoneAreas
(
    ZoneId   INT           NOT NULL CONSTRAINT FK_DeliveryZoneAreas_Zones REFERENCES dbo.DeliveryZones (Id),
    TenantId INT           NOT NULL,
    Area     NVARCHAR(100) NOT NULL,
    AreaKey  NVARCHAR(100) NOT NULL,  -- lower case, single spaces: what matching uses
    CONSTRAINT PK_DeliveryZoneAreas PRIMARY KEY (ZoneId, AreaKey)
);
CREATE INDEX IX_DeliveryZoneAreas_Key ON dbo.DeliveryZoneAreas (TenantId, AreaKey);

-- CRM-01 / ONL-01 address book, filled from delivery orders.
CREATE TABLE dbo.CustomerAddresses
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_CustomerAddresses PRIMARY KEY,
    TenantId     INT           NOT NULL,
    PatientId    INT           NOT NULL CONSTRAINT FK_CustomerAddresses_Patients REFERENCES dbo.Patients (Id),
    Area         NVARCHAR(100) NOT NULL,
    Address      NVARCHAR(300) NOT NULL,
    CreatedAtUtc DATETIME2(0)  NOT NULL CONSTRAINT DF_CustomerAddresses_CreatedAtUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT UQ_CustomerAddresses UNIQUE (TenantId, PatientId, Area, Address)
);

-- Key data "Online order".
CREATE TABLE dbo.OnlineOrders
(
    Id                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_OnlineOrders PRIMARY KEY,
    TenantId           INT            NOT NULL CONSTRAINT FK_OnlineOrders_Tenants REFERENCES dbo.Tenants (Id),
    Channel            TINYINT        NOT NULL,  -- 1 App, 2 Web, 3 WhatsApp, 4 Phone
    PatientId          INT            NOT NULL CONSTRAINT FK_OnlineOrders_Patients REFERENCES dbo.Patients (Id),
    BranchId           INT            NULL CONSTRAINT FK_OnlineOrders_Branches REFERENCES dbo.Branches (Id),  -- NULL: not routed yet
    Fulfilment         TINYINT        NOT NULL,  -- 1 Delivery, 2 Pickup
    Area               NVARCHAR(100)  NULL,
    Address            NVARCHAR(300)  NULL,
    ZoneId             INT            NULL CONSTRAINT FK_OnlineOrders_Zones REFERENCES dbo.DeliveryZones (Id),
    DeliveryFee        DECIMAL(18,2)  NOT NULL,
    MinOrder           DECIMAL(18,2)  NOT NULL,
    EtaMinutes         INT            NULL,
    PaymentMethod      TINYINT        NOT NULL,  -- 1 CashOnDelivery, 2 Online
    PaymentStatus      TINYINT        NOT NULL,  -- 1 Unpaid, 2 Paid, 3 RefundPending, 4 Refunded
    PaymentReference   NVARCHAR(100)  NULL,
    PaymentLink        NVARCHAR(500)  NULL,
    Status             TINYINT        NOT NULL,  -- ONL-04: 1 New .. 7 Delivered, 8 Cancelled
    CreatedAtUtc       DATETIME2(0)   NOT NULL,
    StatusChangedAtUtc DATETIME2(0)   NOT NULL,  -- the SLA timer starts here
    CustomerNote       NVARCHAR(2000) NULL,
    CancelReason       NVARCHAR(300)  NULL,
    QuotedBy           INT            NULL CONSTRAINT FK_OnlineOrders_QuotedBy REFERENCES dbo.Users (Id),
    PharmacistReviewed BIT            NOT NULL,  -- BR-ONL-1
    DriverId           INT            NULL CONSTRAINT FK_OnlineOrders_Driver REFERENCES dbo.Users (Id),
    SaleId             BIGINT         NULL CONSTRAINT FK_OnlineOrders_Sales REFERENCES dbo.Sales (Id),
    CashCollected      DECIMAL(18,2)  NULL,
    ProofImageKey      NVARCHAR(200)  NULL,
    DeliveredAtUtc     DATETIME2(0)   NULL,
    Rating             TINYINT        NULL CONSTRAINT CK_OnlineOrders_Rating CHECK (Rating BETWEEN 1 AND 5),
    Feedback           NVARCHAR(500)  NULL,
    TrackingToken      CHAR(32)       NOT NULL,
    CONSTRAINT UQ_OnlineOrders_Token UNIQUE (TrackingToken)
);
CREATE INDEX IX_OnlineOrders_Inbox ON dbo.OnlineOrders (TenantId, BranchId, Status, StatusChangedAtUtc);
CREATE INDEX IX_OnlineOrders_Driver ON dbo.OnlineOrders (TenantId, DriverId, Status) WHERE DriverId IS NOT NULL;
CREATE INDEX IX_OnlineOrders_Patient ON dbo.OnlineOrders (TenantId, PatientId, Channel, Status);

CREATE TABLE dbo.OnlineOrderLines
(
    OrderId    BIGINT        NOT NULL CONSTRAINT FK_OnlineOrderLines_Orders REFERENCES dbo.OnlineOrders (Id),
    LineNumber INT           NOT NULL,
    TenantId   INT           NOT NULL,
    ItemId     INT           NOT NULL CONSTRAINT FK_OnlineOrderLines_Items REFERENCES dbo.Items (Id),
    ItemName   NVARCHAR(200) NOT NULL,
    Unit       TINYINT       NOT NULL,
    Quantity   INT           NOT NULL CONSTRAINT CK_OnlineOrderLines_Quantity CHECK (Quantity > 0),
    BaseUnits  INT           NOT NULL,
    UnitPrice  DECIMAL(18,2) NOT NULL,
    LineTotal  DECIMAL(18,2) NOT NULL,
    IsRxOnly   BIT           NOT NULL,
    CONSTRAINT PK_OnlineOrderLines PRIMARY KEY (OrderId, LineNumber)
);

-- Key data "Rx images": encrypted in the document store.
CREATE TABLE dbo.OnlineOrderImages
(
    OrderId  BIGINT        NOT NULL CONSTRAINT FK_OnlineOrderImages_Orders REFERENCES dbo.OnlineOrders (Id),
    Seq      INT           NOT NULL,
    TenantId INT           NOT NULL,
    ImageKey NVARCHAR(200) NOT NULL,
    CONSTRAINT PK_OnlineOrderImages PRIMARY KEY (OrderId, Seq)
);

-- BR-ONL-3: stock set aside per line and batch while the order is confirmed.
CREATE TABLE dbo.OnlineOrderReservations
(
    OrderId    BIGINT        NOT NULL CONSTRAINT FK_OnlineOrderReservations_Orders REFERENCES dbo.OnlineOrders (Id),
    LineNumber INT           NOT NULL,
    BatchId    INT           NOT NULL CONSTRAINT FK_OnlineOrderReservations_Batches REFERENCES dbo.Batches (Id),
    TenantId   INT           NOT NULL,
    Quantity   INT           NOT NULL CONSTRAINT CK_OnlineOrderReservations_Quantity CHECK (Quantity > 0),
    UnitCost   DECIMAL(18,6) NOT NULL,
    CONSTRAINT PK_OnlineOrderReservations PRIMARY KEY (OrderId, LineNumber, BatchId)
);

-- Key data "status history", appended only.
CREATE TABLE dbo.OnlineOrderHistory
(
    Id       BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_OnlineOrderHistory PRIMARY KEY,
    OrderId  BIGINT        NOT NULL CONSTRAINT FK_OnlineOrderHistory_Orders REFERENCES dbo.OnlineOrders (Id),
    TenantId INT           NOT NULL,
    Status   TINYINT       NOT NULL,
    AtUtc    DATETIME2(0)  NOT NULL,
    ByUserId INT           NULL,
    Note     NVARCHAR(300) NULL
);
CREATE INDEX IX_OnlineOrderHistory_Order ON dbo.OnlineOrderHistory (OrderId, Id);
-- #endregion

-- #region Hospital inpatient pharmacy (BRD 8.13)
-- HSP-01: wards of a hospital branch (Branches.Type = 3) and their beds.
CREATE TABLE dbo.Wards
(
    Id       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Wards PRIMARY KEY,
    TenantId INT           NOT NULL,
    BranchId INT           NOT NULL CONSTRAINT FK_Wards_Branches REFERENCES dbo.Branches (Id),
    Code     NVARCHAR(20)  NOT NULL,
    Name     NVARCHAR(100) NOT NULL,
    IsActive BIT           NOT NULL,
    CONSTRAINT UQ_Wards_Code UNIQUE (TenantId, BranchId, Code)
);

CREATE TABLE dbo.WardBeds
(
    Id       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WardBeds PRIMARY KEY,
    TenantId INT          NOT NULL,
    WardId   INT          NOT NULL CONSTRAINT FK_WardBeds_Wards REFERENCES dbo.Wards (Id),
    Room     NVARCHAR(20) NOT NULL,
    Code     NVARCHAR(20) NOT NULL,
    CONSTRAINT UQ_WardBeds_Code UNIQUE (WardId, Code)
);

-- Key data "Admission".
CREATE TABLE dbo.Admissions
(
    Id              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Admissions PRIMARY KEY,
    TenantId        INT           NOT NULL,
    PatientId       INT           NOT NULL CONSTRAINT FK_Admissions_Patients REFERENCES dbo.Patients (Id),
    BranchId        INT           NOT NULL CONSTRAINT FK_Admissions_Branches REFERENCES dbo.Branches (Id),
    Mrn             NVARCHAR(30)  NOT NULL,
    WardId          INT           NOT NULL CONSTRAINT FK_Admissions_Wards REFERENCES dbo.Wards (Id),
    BedId           INT           NOT NULL CONSTRAINT FK_Admissions_Beds REFERENCES dbo.WardBeds (Id),
    AdmittedAtUtc   DATETIME2(0)  NOT NULL,
    DischargedAtUtc DATETIME2(0)  NULL,
    Status          TINYINT       NOT NULL,  -- 1 Admitted, 2 Discharged
    Payer           TINYINT       NOT NULL,  -- 1 SelfPay, 2 Insurance, 3 HisAccount
    InsuranceCardId INT           NULL CONSTRAINT FK_Admissions_Cards REFERENCES dbo.InsuranceCards (Id),
    PayerReference  NVARCHAR(100) NULL,
    ExternalId      NVARCHAR(50)  NULL       -- the HIS visit number (HL7 PV1-19)
);
-- One patient per bed, one stay per patient at a time, and one admission per HIS visit.
CREATE UNIQUE INDEX UX_Admissions_Bed ON dbo.Admissions (BedId) WHERE Status = 1;
CREATE UNIQUE INDEX UX_Admissions_Patient ON dbo.Admissions (TenantId, PatientId) WHERE Status = 1;
CREATE UNIQUE INDEX UX_Admissions_External ON dbo.Admissions (TenantId, BranchId, ExternalId) WHERE ExternalId IS NOT NULL;
CREATE INDEX IX_Admissions_Ward ON dbo.Admissions (TenantId, WardId, Status);

-- Key data "Medication order".
CREATE TABLE dbo.MedicationOrders
(
    Id                    INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MedicationOrders PRIMARY KEY,
    TenantId              INT           NOT NULL,
    AdmissionId           INT           NOT NULL CONSTRAINT FK_MedicationOrders_Admissions REFERENCES dbo.Admissions (Id),
    BranchId              INT           NOT NULL,
    PatientId             INT           NOT NULL,
    ItemId                INT           NOT NULL CONSTRAINT FK_MedicationOrders_Items REFERENCES dbo.Items (Id),
    ItemName              NVARCHAR(200) NOT NULL,
    DoseUnits             DECIMAL(9,3)  NOT NULL CONSTRAINT CK_MedicationOrders_Dose CHECK (DoseUnits > 0),
    Route                 TINYINT       NOT NULL,
    FrequencyHours        INT           NULL CONSTRAINT CK_MedicationOrders_Frequency CHECK (FrequencyHours BETWEEN 1 AND 72),
    IsStat                BIT           NOT NULL,
    IsPrn                 BIT           NOT NULL,
    IsDischargeMedication BIT           NOT NULL,
    StartAtUtc            DATETIME2(0)  NOT NULL,
    StopAtUtc             DATETIME2(0)  NULL,
    PrescriberId          INT           NULL CONSTRAINT FK_MedicationOrders_Prescribers REFERENCES dbo.Prescribers (Id),
    PrescriberName        NVARCHAR(150) NOT NULL,
    Instructions          NVARCHAR(300) NULL,
    Status                TINYINT       NOT NULL,  -- 1 PendingVerification, 2 Verified, 3 Rejected, 4 Stopped
    EnteredBy             INT           NOT NULL CONSTRAINT FK_MedicationOrders_EnteredBy REFERENCES dbo.Users (Id),
    EnteredAtUtc          DATETIME2(0)  NOT NULL,
    VerifiedBy            INT           NULL CONSTRAINT FK_MedicationOrders_VerifiedBy REFERENCES dbo.Users (Id),
    VerifiedAtUtc         DATETIME2(0)  NULL,
    RejectionReason       NVARCHAR(300) NULL
);
CREATE INDEX IX_MedicationOrders_Admission ON dbo.MedicationOrders (TenantId, AdmissionId, Status);
CREATE INDEX IX_MedicationOrders_Pending ON dbo.MedicationOrders (TenantId, BranchId, EnteredAtUtc) WHERE Status = 1;

-- HSP-03 / BR-RX-2: the pharmacist's reason for each major alert overridden at verification.
CREATE TABLE dbo.MedicationOrderOverrides
(
    OrderId   INT           NOT NULL CONSTRAINT FK_MedicationOrderOverrides_Orders REFERENCES dbo.MedicationOrders (Id),
    TenantId  INT           NOT NULL,
    AlertCode NVARCHAR(100) NOT NULL,
    Reason    NVARCHAR(300) NOT NULL,
    CONSTRAINT PK_MedicationOrderOverrides PRIMARY KEY (OrderId, AlertCode)
);

-- Key data "Administration": one unit dose, from the cart to the MAR (or back to the pharmacy).
CREATE TABLE dbo.Doses
(
    Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Doses PRIMARY KEY,
    TenantId          INT           NOT NULL,
    OrderId           INT           NOT NULL CONSTRAINT FK_Doses_Orders REFERENCES dbo.MedicationOrders (Id),
    AdmissionId       INT           NOT NULL CONSTRAINT FK_Doses_Admissions REFERENCES dbo.Admissions (Id),
    BranchId          INT           NOT NULL,
    ItemId            INT           NOT NULL,
    ScheduledAtUtc    DATETIME2(0)  NOT NULL,
    Quantity          INT           NOT NULL CONSTRAINT CK_Doses_Quantity CHECK (Quantity > 0),
    UnitPrice         DECIMAL(18,4) NOT NULL,
    Status            TINYINT       NOT NULL,  -- 1 Issued, 2 Given, 3 Held, 4 Refused, 5 Returned
    IssuedBy          INT           NOT NULL CONSTRAINT FK_Doses_IssuedBy REFERENCES dbo.Users (Id),
    IssuedAtUtc       DATETIME2(0)  NOT NULL,
    RecordedBy        INT           NULL CONSTRAINT FK_Doses_RecordedBy REFERENCES dbo.Users (Id),
    AdministeredAtUtc DATETIME2(0)  NULL,
    Reason            NVARCHAR(300) NULL,
    ReturnedAtUtc     DATETIME2(0)  NULL,
    CONSTRAINT UQ_Doses_Time UNIQUE (OrderId, ScheduledAtUtc)   -- a dose time is never issued twice
);
CREATE INDEX IX_Doses_Admission ON dbo.Doses (TenantId, AdmissionId, Status);
CREATE INDEX IX_Doses_Scheduled ON dbo.Doses (TenantId, ScheduledAtUtc);

CREATE TABLE dbo.DoseAllocations
(
    DoseId   BIGINT        NOT NULL CONSTRAINT FK_DoseAllocations_Doses REFERENCES dbo.Doses (Id),
    BatchId  INT           NOT NULL CONSTRAINT FK_DoseAllocations_Batches REFERENCES dbo.Batches (Id),
    TenantId INT           NOT NULL,
    Quantity INT           NOT NULL,
    UnitCost DECIMAL(18,6) NOT NULL,
    CONSTRAINT PK_DoseAllocations PRIMARY KEY (DoseId, BatchId)
);
-- #endregion

-- #region Reports (BRD 8.14)
-- REP-08: a report sent on a schedule to staff (AC-REP-1: the daily summary at 8:00 to the owner).
CREATE TABLE dbo.ReportSchedules
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ReportSchedules PRIMARY KEY,
    TenantId     INT           NOT NULL CONSTRAINT FK_ReportSchedules_Tenants REFERENCES dbo.Tenants (Id),
    Name         NVARCHAR(100) NOT NULL,
    Report       TINYINT       NOT NULL,  -- 1 Summary
    Frequency    TINYINT       NOT NULL,  -- 1 Daily, 2 Weekly, 3 Monthly
    LocalMinutes INT           NOT NULL CONSTRAINT CK_ReportSchedules_Minutes CHECK (LocalMinutes BETWEEN 0 AND 1439),  -- Cairo time
    DayOfWeek    TINYINT       NULL CONSTRAINT CK_ReportSchedules_Weekday CHECK (DayOfWeek BETWEEN 0 AND 6),
    DayOfMonth   TINYINT       NULL CONSTRAINT CK_ReportSchedules_Monthday CHECK (DayOfMonth BETWEEN 1 AND 28),
    BranchId     INT           NULL CONSTRAINT FK_ReportSchedules_Branches REFERENCES dbo.Branches (Id),  -- NULL: every branch
    Channel      TINYINT       NOT NULL,  -- 1 WhatsApp, 2 Sms
    IsActive     BIT           NOT NULL,
    CreatedBy    INT           NOT NULL CONSTRAINT FK_ReportSchedules_Users REFERENCES dbo.Users (Id),
    CreatedAtUtc DATETIME2(0)  NOT NULL,
    NextRunAtUtc DATETIME2(0)  NOT NULL,
    LastRunAtUtc DATETIME2(0)  NULL
);
CREATE INDEX IX_ReportSchedules_Due ON dbo.ReportSchedules (NextRunAtUtc) WHERE IsActive = 1;

CREATE TABLE dbo.ReportScheduleRecipients
(
    ScheduleId INT          NOT NULL CONSTRAINT FK_ReportScheduleRecipients_Schedules REFERENCES dbo.ReportSchedules (Id),
    TenantId   INT          NOT NULL,
    Mobile     NVARCHAR(20) NOT NULL,
    CONSTRAINT PK_ReportScheduleRecipients PRIMARY KEY (ScheduleId, Mobile)
);

-- Report queries filter sales by time and branch.
CREATE INDEX IX_Sales_Report ON dbo.Sales (TenantId, SoldAtUtc, BranchId);
CREATE INDEX IX_SaleReturns_Report ON dbo.SaleReturns (TenantId, ReturnedAtUtc, BranchId);
-- #endregion

-- #region Demand forecasting (BRD 8.15)
-- AI-03: a supplier's lead time and minimum order for an item, and the preferred source.
CREATE TABLE dbo.SupplierItemTerms
(
    TenantId      INT NOT NULL,
    SupplierId    INT NOT NULL CONSTRAINT FK_SupplierItemTerms_Suppliers REFERENCES dbo.Suppliers (Id),
    ItemId        INT NOT NULL CONSTRAINT FK_SupplierItemTerms_Items REFERENCES dbo.Items (Id),
    LeadTimeDays  INT NOT NULL CONSTRAINT CK_SupplierItemTerms_LeadTime CHECK (LeadTimeDays BETWEEN 0 AND 90),
    MinOrderBoxes INT NOT NULL CONSTRAINT CK_SupplierItemTerms_Minimum CHECK (MinOrderBoxes >= 1),
    IsPreferred   BIT NOT NULL,
    CONSTRAINT PK_SupplierItemTerms PRIMARY KEY (SupplierId, ItemId)
);
-- One preferred supplier per item.
CREATE UNIQUE INDEX UX_SupplierItemTerms_Preferred ON dbo.SupplierItemTerms (TenantId, ItemId) WHERE IsPreferred = 1;

CREATE TABLE dbo.ForecastRuns
(
    Id             INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ForecastRuns PRIMARY KEY,
    TenantId       INT          NOT NULL,
    BranchId       INT          NOT NULL CONSTRAINT FK_ForecastRuns_Branches REFERENCES dbo.Branches (Id),
    RunAtUtc       DATETIME2(0) NOT NULL,
    ModelVersion   NVARCHAR(30) NOT NULL,
    Basis          TINYINT      NOT NULL,  -- 1 Forecast, 2 MinMax (BR-AI-1)
    WeeksOfHistory INT          NOT NULL,
    HorizonWeeks   INT          NOT NULL,
    ItemsForecast  INT          NOT NULL,
    Suggestions    INT          NOT NULL,
    Wape           DECIMAL(9,1) NULL       -- AI-05, weighted by sales value
);
CREATE INDEX IX_ForecastRuns_Branch ON dbo.ForecastRuns (TenantId, BranchId, RunAtUtc DESC);

-- Key data "Forecast": item, branch, week, forecast quantity, confidence range, model version. The latest run only.
CREATE TABLE dbo.Forecasts
(
    TenantId       INT           NOT NULL,
    BranchId       INT           NOT NULL,
    ItemId         INT           NOT NULL CONSTRAINT FK_Forecasts_Items REFERENCES dbo.Items (Id),
    WeekStart      DATE          NOT NULL,  -- Saturday
    Quantity       DECIMAL(18,2) NOT NULL,  -- smallest units
    Low            DECIMAL(18,2) NOT NULL,  -- 80% range
    High           DECIMAL(18,2) NOT NULL,
    SeasonalFactor DECIMAL(9,3)  NOT NULL,
    Events         NVARCHAR(100) NOT NULL,  -- Ramadan, EidAlFitr, EidAlAdha, PublicHoliday
    Method         TINYINT       NOT NULL,  -- 1 Smoothing, 2 Intermittent, 3 CategoryPattern
    ModelVersion   NVARCHAR(30)  NOT NULL,
    RunId          INT           NOT NULL CONSTRAINT FK_Forecasts_Runs REFERENCES dbo.ForecastRuns (Id),
    CONSTRAINT PK_Forecasts PRIMARY KEY (BranchId, ItemId, WeekStart)
);

-- AI-04 / AI-05: each item's classes, movement and accuracy at the branch, from the latest run.
CREATE TABLE dbo.ForecastItemStats
(
    TenantId       INT           NOT NULL,
    BranchId       INT           NOT NULL,
    ItemId         INT           NOT NULL CONSTRAINT FK_ForecastItemStats_Items REFERENCES dbo.Items (Id),
    RunId          INT           NOT NULL CONSTRAINT FK_ForecastItemStats_Runs REFERENCES dbo.ForecastRuns (Id),
    ItemName       NVARCHAR(200) NOT NULL,
    Method         TINYINT       NULL,
    WeeksOfHistory INT           NOT NULL,
    AverageWeekly  DECIMAL(18,2) NOT NULL,
    Cv             DECIMAL(9,3)  NULL,
    Mape           DECIMAL(9,1)  NULL,
    Wape           DECIMAL(9,1)  NULL,
    Abc            TINYINT       NOT NULL,  -- 1 A, 2 B, 3 C
    Xyz            TINYINT       NOT NULL,  -- 1 X, 2 Y, 3 Z
    IsDead         BIT           NOT NULL,
    IsSlow         BIT           NOT NULL,
    DaysOfCover    DECIMAL(18,1) NULL,
    OnHandUnits    INT           NOT NULL,
    StockValue     DECIMAL(18,2) NOT NULL,
    SalesValue     DECIMAL(18,2) NOT NULL,
    LastSoldAtUtc  DATETIME2(0)  NULL,
    CONSTRAINT PK_ForecastItemStats PRIMARY KEY (BranchId, ItemId)
);

-- AI-03 / AI-06 / BR-AI-2: a suggested purchase and the user's decision.
CREATE TABLE dbo.ReorderSuggestions
(
    Id               INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ReorderSuggestions PRIMARY KEY,
    TenantId         INT           NOT NULL,
    BranchId         INT           NOT NULL CONSTRAINT FK_ReorderSuggestions_Branches REFERENCES dbo.Branches (Id),
    ItemId           INT           NOT NULL CONSTRAINT FK_ReorderSuggestions_Items REFERENCES dbo.Items (Id),
    ItemName         NVARCHAR(200) NOT NULL,
    SupplierId       INT           NULL CONSTRAINT FK_ReorderSuggestions_Suppliers REFERENCES dbo.Suppliers (Id),
    Basis            TINYINT       NOT NULL,  -- 1 Forecast, 2 MinMax
    ForecastUnits    DECIMAL(18,2) NOT NULL,
    SafetyStockUnits DECIMAL(18,2) NOT NULL,
    OnHandUnits      INT           NOT NULL,
    OnOrderUnits     INT           NOT NULL,
    UnitsPerBox      INT           NOT NULL,
    SuggestedBoxes   INT           NOT NULL CONSTRAINT CK_ReorderSuggestions_Boxes CHECK (SuggestedBoxes >= 1),
    UnitCost         DECIMAL(18,2) NOT NULL,  -- last cost of a box
    ReasonEn         NVARCHAR(600) NOT NULL,
    ReasonAr         NVARCHAR(600) NOT NULL,
    ModelVersion     NVARCHAR(30)  NOT NULL,
    Status           TINYINT       NOT NULL,  -- 1 Pending, 2 Accepted, 3 Edited, 4 Rejected, 5 Ordered, 6 Expired
    FinalBoxes       INT           NULL,
    DecidedBy        INT           NULL CONSTRAINT FK_ReorderSuggestions_Users REFERENCES dbo.Users (Id),
    DecidedAtUtc     DATETIME2(0)  NULL,
    DecisionNote     NVARCHAR(300) NULL,
    PurchaseOrderId  INT           NULL CONSTRAINT FK_ReorderSuggestions_Orders REFERENCES dbo.PurchaseOrders (Id),
    CreatedAtUtc     DATETIME2(0)  NOT NULL
);
CREATE INDEX IX_ReorderSuggestions_Open ON dbo.ReorderSuggestions (TenantId, BranchId, Status) WHERE Status IN (1, 2, 3);
CREATE INDEX IX_ReorderSuggestions_Decided ON dbo.ReorderSuggestions (TenantId, BranchId, ItemId, DecidedAtUtc) WHERE DecidedAtUtc IS NOT NULL;
-- #endregion

-- #region Notifications and integrations (BRD 8.16)
-- Key data "Notification": INT-01, one alert for one user; its channels below (BR-INT-1).
CREATE TABLE dbo.Notifications
(
    Id           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Notifications PRIMARY KEY,
    TenantId     INT            NOT NULL,
    UserId       INT            NOT NULL CONSTRAINT FK_Notifications_Users REFERENCES dbo.Users (Id),
    Type         TINYINT        NOT NULL,  -- 1 LowStock, 2 NearExpiry, 3 ShiftVariance, 4 OnlineOrder, 5 EtaRejected, 6 IntegrationFailure, 7 ImportFinished
    BranchId     INT            NULL,
    Title        NVARCHAR(150)  NOT NULL,
    Body         NVARCHAR(1000) NOT NULL,
    ReferenceId  BIGINT         NULL,
    DedupKey     NVARCHAR(100)  NULL,
    CreatedAtUtc DATETIME2(0)   NOT NULL,
    ReadAtUtc    DATETIME2(0)   NULL
);
CREATE INDEX IX_Notifications_User ON dbo.Notifications (TenantId, UserId, Id DESC) INCLUDE (ReadAtUtc);
CREATE INDEX IX_Notifications_Dedup ON dbo.Notifications (TenantId, Type, DedupKey) WHERE DedupKey IS NOT NULL;
CREATE INDEX IX_Notifications_Time ON dbo.Notifications (TenantId, CreatedAtUtc);

CREATE TABLE dbo.NotificationDeliveries
(
    NotificationId BIGINT        NOT NULL CONSTRAINT FK_NotificationDeliveries_Notifications REFERENCES dbo.Notifications (Id),
    Channel        TINYINT       NOT NULL,  -- 1 InApp, 2 Push, 4 Email, 8 Sms, 16 WhatsApp
    TenantId       INT           NOT NULL,
    Status         TINYINT       NOT NULL,  -- 1 Shown, 2 Queued (see OutboundMessages, Purpose 5), 3 NoProvider, 4 NoContact
    Detail         NVARCHAR(200) NULL,
    CONSTRAINT PK_NotificationDeliveries PRIMARY KEY (NotificationId, Channel)
);

-- US-INT-1: a user's channels per alert type (no row = the default).
CREATE TABLE dbo.NotificationPreferences
(
    UserId   INT     NOT NULL CONSTRAINT FK_NotificationPreferences_Users REFERENCES dbo.Users (Id),
    Type     TINYINT NOT NULL,
    TenantId INT     NOT NULL,
    Channels TINYINT NOT NULL,  -- flags: 1 InApp, 2 Push, 4 Email, 8 Sms, 16 WhatsApp; 0 = off
    CONSTRAINT PK_NotificationPreferences PRIMARY KEY (UserId, Type)
);

-- Key data "Integration": INT-11, a provider the tenant connects; credentials encrypted by the application.
CREATE TABLE dbo.Integrations
(
    TenantId             INT            NOT NULL,
    Type                 TINYINT        NOT NULL,  -- 1 WhatsApp, 2 Sms, 3 Email, 4 Push, 5 Eta, 6 Paymob, 7 Fawry, 8 Webhooks, 9 His
    Provider             NVARCHAR(50)   NOT NULL,
    ProtectedCredentials NVARCHAR(MAX)  NULL,
    CredentialKeys       NVARCHAR(300)  NOT NULL,
    ExternalId           NVARCHAR(100)  NULL,  -- the provider's id for the account (WhatsApp phone number id): routes its webhooks
    IsEnabled            BIT            NOT NULL,
    Status               TINYINT        NOT NULL,  -- 0 NotConfigured, 1 Healthy, 2 Degraded, 3 Down, 4 Disabled
    LastSuccessAtUtc     DATETIME2(0)   NULL,
    LastFailureAtUtc     DATETIME2(0)   NULL,
    LastError            NVARCHAR(300)  NULL,
    ConsecutiveFailures  INT            NOT NULL,
    UpdatedAtUtc         DATETIME2(0)   NOT NULL,
    CONSTRAINT PK_Integrations PRIMARY KEY (TenantId, Type)
);
-- One pharmacy per WhatsApp number: an incoming message must reach exactly one tenant.
CREATE UNIQUE INDEX UX_Integrations_External ON dbo.Integrations (Type, ExternalId) WHERE ExternalId IS NOT NULL;

-- INT-09: API clients (OAuth2 client credentials). Only the SHA-256 of the secret is kept.
CREATE TABLE dbo.ApiClients
(
    Id            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ApiClients PRIMARY KEY,
    TenantId      INT           NOT NULL,
    Name          NVARCHAR(100) NOT NULL,
    ClientId      NVARCHAR(40)  NOT NULL CONSTRAINT UQ_ApiClients_ClientId UNIQUE,
    SecretHash    CHAR(64)      NOT NULL,
    Scopes        NVARCHAR(200) NOT NULL,  -- space-separated
    IsActive      BIT           NOT NULL,
    CreatedBy     INT           NOT NULL CONSTRAINT FK_ApiClients_Users REFERENCES dbo.Users (Id),
    CreatedAtUtc  DATETIME2(0)  NOT NULL,
    LastUsedAtUtc DATETIME2(0)  NULL
);

CREATE TABLE dbo.WebhookSubscriptions
(
    Id                  INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebhookSubscriptions PRIMARY KEY,
    TenantId            INT            NOT NULL,
    Url                 NVARCHAR(500)  NOT NULL,
    Events              NVARCHAR(300)  NOT NULL,  -- comma-separated
    ProtectedSecret     NVARCHAR(MAX)  NOT NULL,
    IsActive            BIT            NOT NULL,
    ConsecutiveFailures INT            NOT NULL,
    DisabledReason      NVARCHAR(200)  NULL,
    CreatedAtUtc        DATETIME2(0)   NOT NULL
);
CREATE INDEX IX_WebhookSubscriptions_Tenant ON dbo.WebhookSubscriptions (TenantId, IsActive);

-- INT-11: the webhook retry queue and delivery log.
CREATE TABLE dbo.WebhookDeliveries
(
    Id               BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_WebhookDeliveries PRIMARY KEY,
    TenantId         INT           NOT NULL,
    SubscriptionId   INT           NOT NULL CONSTRAINT FK_WebhookDeliveries_Subscriptions REFERENCES dbo.WebhookSubscriptions (Id),
    Event            NVARCHAR(50)  NOT NULL,
    Payload          NVARCHAR(MAX) NOT NULL,
    Status           TINYINT       NOT NULL,  -- 1 Pending, 2 Delivered, 3 Failed
    Attempts         INT           NOT NULL,
    NextAttemptAtUtc DATETIME2(0)  NOT NULL,
    LastStatusCode   INT           NULL,
    LastError        NVARCHAR(300) NULL,
    CreatedAtUtc     DATETIME2(0)  NOT NULL,
    DeliveredAtUtc   DATETIME2(0)  NULL
);
CREATE INDEX IX_WebhookDeliveries_Due ON dbo.WebhookDeliveries (NextAttemptAtUtc) WHERE Status = 1;
CREATE INDEX IX_WebhookDeliveries_Log ON dbo.WebhookDeliveries (TenantId, SubscriptionId, Id DESC);

-- INT-10: each import (or dry run) and its file of rejected rows (AC-INT-1).
CREATE TABLE dbo.ImportJobs
(
    Id           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ImportJobs PRIMARY KEY,
    TenantId     INT            NOT NULL,
    Kind         TINYINT        NOT NULL,  -- 1 Items, 2 OpeningStock, 3 Customers, 4 Suppliers, 5 Prices
    FileName     NVARCHAR(200)  NOT NULL,
    BranchId     INT            NULL,
    DryRun       BIT            NOT NULL,
    TotalRows    INT            NOT NULL,
    ValidRows    INT            NOT NULL,
    InvalidRows  INT            NOT NULL,
    Imported     INT            NOT NULL,
    ErrorFile    VARBINARY(MAX) NULL,
    CreatedBy    INT            NOT NULL CONSTRAINT FK_ImportJobs_Users REFERENCES dbo.Users (Id),
    CreatedAtUtc DATETIME2(0)   NOT NULL
);
CREATE INDEX IX_ImportJobs_Tenant ON dbo.ImportJobs (TenantId, Id DESC);
-- #endregion
