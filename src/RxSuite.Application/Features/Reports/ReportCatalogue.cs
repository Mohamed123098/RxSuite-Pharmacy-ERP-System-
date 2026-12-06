using RxSuite.Domain.Identity;

namespace RxSuite.Application.Features.Reports;

// THE REPORT LIBRARY (BRD 8.14 REP-03 to REP-06). Each report is a definition: its code, titles in
// English and Arabic, the permission it needs, the stored procedure behind it, the filters it accepts and
// its columns. One viewer and one exporter (REP-07) serve them all. The procedure name only ever comes
// from this list, never from the caller.

#region Models

public enum ReportCategory : byte { Sales = 1, Inventory = 2, Purchasing = 3, Financial = 4 }

public enum ColumnKind : byte { Text = 1, Integer = 2, Number = 3, Money = 4, Percent = 5, Date = 6, DateTime = 7, YesNo = 8 }

public enum ReportFormat : byte { Xlsx = 1, Csv = 2 }

/// <summary>What a report can be filtered by; every report is limited to the user's branches (BR-REP-1).</summary>
[Flags]
public enum ReportFilters
{
    None = 0,
    Period = 1,        // a past period of Cairo days (From, To)
    FutureDates = 2,   // a range of dates that may be in the future (expiry)
    Days = 4,          // a look-back window in days (dead stock, slow movers)
    GroupBy = 8,
    Item = 16,
    Supplier = 32,
    Cashier = 64
}

/// <param name="Key">The column name the procedure returns.</param>
/// <param name="Total">Summed in the totals row.</param>
public sealed record ReportColumn(string Key, string TitleEn, string TitleAr, ColumnKind Kind, bool Total = false);

public sealed record GroupOption(string Key, string TitleEn, string TitleAr);

/// <param name="Procedure">Empty for a report served by another module, at <paramref name="Link"/>.</param>
/// <param name="TenantWide">The figures belong to the whole chain (supplier balances): only for users who see every branch.</param>
public sealed record ReportDefinition(string Code, ReportCategory Category, string TitleEn, string TitleAr, string Permission, string? Procedure,
    ReportFilters Filters, IReadOnlyList<ReportColumn> Columns, IReadOnlyList<GroupOption>? GroupBy = null, int DefaultDays = 0,
    bool TenantWide = false, string? Link = null);

/// <summary>The arguments every library procedure receives (it uses the ones it needs).</summary>
public sealed record ReportArguments(IReadOnlyList<int> BranchIds, DateTime? FromUtc, DateTime? ToUtc, DateOnly? FromDate, DateOnly? ToDate,
    DateOnly Today, string? GroupBy, int? ItemId, int? SupplierId, int? CashierId, int? Days);

/// <summary>A report run: the columns (in order), the rows (values in column order) and the totals.</summary>
public sealed record ReportTable(string Code, string TitleEn, string TitleAr, string Subtitle, IReadOnlyList<ReportColumn> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows, IReadOnlyList<object?>? Totals, DateTime GeneratedAtUtc);

public sealed record ReportListItem(string Code, ReportCategory Category, string TitleEn, string TitleAr, ReportFilters Filters,
    IReadOnlyList<GroupOption>? GroupBy, int DefaultDays, string? Link);

#endregion

#region The catalogue

public static class ReportCatalogue
{
    private static ReportColumn T(string key, string en, string ar) => new(key, en, ar, ColumnKind.Text);
    private static ReportColumn I(string key, string en, string ar, bool total = true) => new(key, en, ar, ColumnKind.Integer, total);
    private static ReportColumn M(string key, string en, string ar, bool total = true) => new(key, en, ar, ColumnKind.Money, total);
    private static ReportColumn N(string key, string en, string ar) => new(key, en, ar, ColumnKind.Number);
    private static ReportColumn P(string key, string en, string ar) => new(key, en, ar, ColumnKind.Percent);
    private static ReportColumn D(string key, string en, string ar) => new(key, en, ar, ColumnKind.Date);
    private static ReportColumn DT(string key, string en, string ar) => new(key, en, ar, ColumnKind.DateTime);

    private static readonly ReportColumn Branch = T("BranchName", "Branch", "الفرع");
    private static readonly ReportColumn Item = T("ItemName", "Item", "الصنف");
    private static readonly ReportColumn Code = T("Code", "Code", "الكود");

    public static readonly IReadOnlyList<ReportDefinition> All =
    [
        // ---- Sales (REP-03)
        new("sales", ReportCategory.Sales, "Sales", "المبيعات", Permissions.ReportsSales, "dbo.usp_Report_Lib_Sales",
            ReportFilters.Period | ReportFilters.GroupBy | ReportFilters.Item | ReportFilters.Cashier,
            [T("GroupName", "Group", "البند"), I("Transactions", "Receipts", "الفواتير", total: false), I("Units", "Units", "الوحدات"),
             M("Sales", "Sales (incl. VAT)", "المبيعات شامل الضريبة"), M("Discount", "Discounts", "الخصومات"), M("Returns", "Returns", "المرتجعات"),
             M("NetSales", "Net sales (excl. VAT)", "صافي المبيعات بدون الضريبة"), M("Cost", "Cost", "التكلفة"), M("Profit", "Gross profit", "مجمل الربح"),
             P("MarginPercent", "Margin %", "هامش الربح %")],
            [new("item", "Item", "الصنف"), new("category", "Category", "الفئة"), new("cashier", "Cashier", "الكاشير"), new("branch", "Branch", "الفرع"),
             new("hour", "Hour", "الساعة"), new("day", "Day", "اليوم"), new("customer", "Customer", "العميل")]),
        new("payments", ReportCategory.Sales, "Takings by payment method", "التحصيل حسب طريقة الدفع", Permissions.ReportsSales,
            "dbo.usp_Report_Lib_Payments", ReportFilters.Period | ReportFilters.Cashier,
            [T("Method", "Method", "طريقة الدفع"), I("Transactions", "Receipts", "الفواتير", total: false), M("Amount", "Amount", "المبلغ")]),
        new("returns", ReportCategory.Sales, "Returns", "المرتجعات", Permissions.ReportsSales, "dbo.usp_Report_Lib_Returns",
            ReportFilters.Period | ReportFilters.Item | ReportFilters.Cashier,
            [DT("ReturnedAt", "Returned at", "وقت الإرجاع"), I("Receipt", "Receipt", "رقم الفاتورة", total: false), Branch,
             T("CashierName", "Cashier", "الكاشير"), Item, I("Units", "Units", "الوحدات"), M("Refund", "Refund", "المبلغ المرتجع"),
             T("Reason", "Reason", "السبب"), new("IsResaleable", "Back to stock", "رجع للمخزون", ColumnKind.YesNo)]),
        new("discounts", ReportCategory.Sales, "Discounts", "الخصومات", Permissions.ReportsSales, "dbo.usp_Report_Lib_Discounts",
            ReportFilters.Period | ReportFilters.Item | ReportFilters.Cashier,
            [DT("SoldAt", "Sold at", "وقت البيع"), I("Receipt", "Receipt", "رقم الفاتورة", total: false), Branch,
             T("CashierName", "Cashier", "الكاشير"), Item, M("ListValue", "Shelf value", "القيمة قبل الخصم"), M("Discount", "Discount", "الخصم"),
             P("DiscountPercent", "Discount %", "نسبة الخصم %")]),

        // ---- Inventory (REP-04)
        new("stock-on-hand", ReportCategory.Inventory, "Stock on hand and value", "المخزون الحالي وقيمته", Permissions.ReportsInventory,
            "dbo.usp_Report_Lib_StockOnHand", ReportFilters.Item,
            [Branch, Code, Item, I("Units", "Units", "الوحدات"), D("NearestExpiry", "Nearest expiry", "أقرب انتهاء"),
             M("CostValue", "Value at cost", "القيمة بالتكلفة"), M("RetailValue", "Value at shelf price", "القيمة بسعر البيع")]),
        new("expiry", ReportCategory.Inventory, "Expiry by period", "الصلاحية حسب الفترة", Permissions.ReportsInventory,
            "dbo.usp_Report_Lib_Expiry", ReportFilters.FutureDates | ReportFilters.Item,
            [Branch, Item, T("BatchNumber", "Batch", "التشغيلة"), D("ExpiryDate", "Expiry", "تاريخ الانتهاء"), I("DaysLeft", "Days left", "الأيام المتبقية", total: false),
             I("Units", "Units", "الوحدات"), M("CostValue", "Value at cost", "القيمة بالتكلفة")]),
        new("dead-stock", ReportCategory.Inventory, "Dead stock", "المخزون الراكد", Permissions.ReportsInventory, "dbo.usp_Report_Lib_DeadStock",
            ReportFilters.Days,
            [Branch, Code, Item, I("Units", "Units", "الوحدات"), M("CostValue", "Value at cost", "القيمة بالتكلفة"), D("LastSold", "Last sold", "آخر بيع"),
             I("DaysWithoutSale", "Days without a sale", "أيام بلا بيع", total: false)], DefaultDays: 90),
        new("slow-movers", ReportCategory.Inventory, "Slow movers and days of cover", "بطيء الحركة وأيام التغطية", Permissions.ReportsInventory,
            "dbo.usp_Report_Lib_SlowMovers", ReportFilters.Days | ReportFilters.Item,
            [Branch, Code, Item, I("Units", "On hand", "الرصيد"), I("UnitsSold", "Sold in the window", "المباع في الفترة"),
             N("PerDay", "Sold per day", "المباع يوميًا"), N("DaysOfCover", "Days of cover", "أيام التغطية"), M("CostValue", "Value at cost", "القيمة بالتكلفة")],
            DefaultDays: 90),
        new("adjustments", ReportCategory.Inventory, "Stock adjustments", "تسويات المخزون", Permissions.ReportsInventory,
            "dbo.usp_Report_Lib_Adjustments", ReportFilters.Period | ReportFilters.Item,
            [DT("AdjustedAt", "Adjusted at", "وقت التسوية"), Branch, Item, T("BatchNumber", "Batch", "التشغيلة"), I("Units", "Units (+/-)", "الوحدات (+/-)"),
             M("CostValue", "Value at cost", "القيمة بالتكلفة"), T("Reason", "Reason", "السبب"), T("UserName", "By", "بواسطة")]),

        // ---- Purchasing (REP-05)
        new("purchases", ReportCategory.Purchasing, "Purchases", "المشتريات", Permissions.ReportsPurchasing, "dbo.usp_Report_Lib_Purchases",
            ReportFilters.Period | ReportFilters.GroupBy | ReportFilters.Item | ReportFilters.Supplier,
            [T("GroupName", "Group", "البند"), I("Receipts", "Receipts", "الاستلامات", total: false), I("Boxes", "Boxes", "العلب"),
             I("BonusBoxes", "Bonus boxes", "علب البونص"), M("NetCost", "Net cost", "صافي التكلفة"), M("Vat", "VAT", "الضريبة"), M("Total", "Total", "الإجمالي")],
            [new("supplier", "Supplier", "المورد"), new("item", "Item", "الصنف"), new("branch", "Branch", "الفرع")]),
        new("price-changes", ReportCategory.Purchasing, "Purchase price changes", "تغير أسعار الشراء", Permissions.ReportsPurchasing,
            "dbo.usp_Report_Lib_PriceChanges", ReportFilters.Period | ReportFilters.Item | ReportFilters.Supplier,
            [DT("ReceivedAt", "Received at", "وقت الاستلام"), Item, T("SupplierName", "Supplier", "المورد"), Branch,
             M("PreviousCost", "Previous cost per box", "التكلفة السابقة للعلبة", total: false), M("NewCost", "New cost per box", "التكلفة الجديدة للعلبة", total: false),
             P("ChangePercent", "Change %", "نسبة التغير %")]),
        new("bonus", ReportCategory.Purchasing, "Bonus received", "البونص المستلم", Permissions.ReportsPurchasing, "dbo.usp_Report_Lib_Bonus",
            ReportFilters.Period | ReportFilters.Item | ReportFilters.Supplier,
            [T("SupplierName", "Supplier", "المورد"), Item, I("Receipts", "Receipts", "الاستلامات", total: false), I("Boxes", "Boxes bought", "العلب المشتراة"),
             I("BonusBoxes", "Bonus boxes", "علب البونص"), M("BonusValue", "Bonus value at cost", "قيمة البونص بالتكلفة")]),
        new("supplier-ageing", ReportCategory.Purchasing, "Supplier ageing", "أعمار أرصدة الموردين", Permissions.ReportsPurchasing,
            "dbo.usp_Report_Lib_SupplierAgeing", ReportFilters.Supplier,
            [T("SupplierName", "Supplier", "المورد"), M("Balance", "Balance", "الرصيد"), M("NotDue", "Not due", "غير مستحق"),
             M("Days1To30", "1-30 days", "1-30 يوم"), M("Days31To60", "31-60 days", "31-60 يوم"), M("Days61To90", "61-90 days", "61-90 يوم"),
             M("Over90", "Over 90 days", "أكثر من 90 يوم")], TenantWide: true),

        // ---- Served by their own modules (REP-06 and others)
        new("insurance-claims", ReportCategory.Financial, "Insurance claims by insurer", "مطالبات التأمين حسب الشركة", Permissions.InsuranceClaims,
            null, ReportFilters.Period, [], Link: "/api/insurance/claims/report"),
        new("insurance-ageing", ReportCategory.Financial, "Insurance receivables ageing", "أعمار مستحقات التأمين", Permissions.InsuranceClaims,
            null, ReportFilters.None, [], Link: "/api/insurance/claims/ageing"),
        new("credit-balances", ReportCategory.Financial, "Customer credit balances", "أرصدة آجل العملاء", Permissions.CreditManage,
            null, ReportFilters.None, [], Link: "/api/customers/credit-balances"),
        new("controlled-register", ReportCategory.Financial, "Controlled drugs register", "سجل الأدوية المخدرة", Permissions.ControlledView,
            null, ReportFilters.Period, [], Link: "/api/controlled-register"),
        new("controlled-monthly", ReportCategory.Financial, "Controlled drugs monthly summary", "الملخص الشهري للمخدرات", Permissions.ControlledView,
            null, ReportFilters.None, [], Link: "/api/controlled-register/monthly-summary"),
        new("branch-performance", ReportCategory.Sales, "Branch comparison", "مقارنة الفروع", Permissions.BranchReports,
            null, ReportFilters.Period, [], Link: "/api/hq/branch-performance"),
        new("eta-documents", ReportCategory.Financial, "e-Receipts and e-invoices", "الإيصالات والفواتير الإلكترونية", Permissions.EtaManage,
            null, ReportFilters.None, [], Link: "/api/eta-documents")
    ];

    public static ReportDefinition? Find(string? code) => All.FirstOrDefault(r => string.Equals(r.Code, code?.Trim(), StringComparison.OrdinalIgnoreCase));
}

#endregion
