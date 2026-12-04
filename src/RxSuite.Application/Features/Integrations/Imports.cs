using System.Globalization;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Common;
using RxSuite.Application.Features.Controlled;
using RxSuite.Application.Features.Customers;
using RxSuite.Application.Features.Reports;
using RxSuite.Domain.Catalog;
using RxSuite.Domain.Clinical;
using RxSuite.Domain.Common;
using RxSuite.Domain.Identity;
using RxSuite.Domain.Integrations;
using RxSuite.Domain.Purchasing;
using RxSuite.Domain.Rules;

namespace RxSuite.Application.Features.Integrations;

// USE CASES (BRD 8.16 INT-10, US-INT-3, AC-INT-1): the import wizard. Download the template, upload the
// filled file to check it (dry run), then import: valid rows go in, and the rejected rows come back as
// an Excel file with the reason next to each.

#region Columns per kind

internal static class ImportColumns
{
    /// <summary>The columns of each kind; required ones end with *. The template and the checks both come from here.</summary>
    public static readonly IReadOnlyDictionary<ImportKind, (string Name, bool Required)[]> Of = new Dictionary<ImportKind, (string, bool)[]>
    {
        [ImportKind.Items] =
        [
            ("Code", true), ("NameEn", false), ("NameAr", false), ("Barcodes", false), ("ScientificName", false), ("Strength", false),
            ("DosageForm", false), ("StripsPerBox", false), ("UnitsPerStrip", false), ("SellingPrice", true), ("OfficialPrice", false),
            ("VatRate", false), ("RxOnly", false), ("ReorderLevel", false)
        ],
        [ImportKind.OpeningStock] = [("ItemCode", true), ("BatchNumber", true), ("ExpiryDate", true), ("Quantity", true), ("UnitCost", true)],
        [ImportKind.Customers] = [("FullName", true), ("Mobile", false), ("NationalId", false), ("BirthDate", false)],
        [ImportKind.Suppliers] =
            [("NameEn", false), ("NameAr", false), ("Type", false), ("TaxNumber", false), ("Phone", false), ("PaymentTermDays", false), ("CreditLimit", false)],
        [ImportKind.Prices] = [("ItemCode", true), ("SellingPrice", true)]
    };

    public static string Hint(ImportKind kind) => kind switch
    {
        ImportKind.Items => "Barcodes: several separated by ';'. VatRate: 0 or 14. RxOnly: yes/no. Prices in EGP per box.",
        ImportKind.OpeningStock => "Quantity in the smallest unit (tablet, ampoule...). UnitCost per smallest unit. ExpiryDate as yyyy-mm-dd.",
        ImportKind.Customers => "Mobile: 01xxxxxxxxx. BirthDate as yyyy-mm-dd.",
        ImportKind.Suppliers => "Type: Distributor, Manufacturer or Other. NameEn or NameAr is required.",
        _ => "SellingPrice in EGP per box."
    };
}

#endregion

#region Query: template

[RequiresPermission(Permissions.DataImport)]
public sealed record GetImportTemplateQuery(ImportKind Kind) : IQuery<ExportedFile>;

internal sealed class GetImportTemplateHandler(IReportFileWriter writer, IClock clock) : IRequestHandler<GetImportTemplateQuery, ExportedFile>
{
    public Task<Result<ExportedFile>> HandleAsync(GetImportTemplateQuery q, CancellationToken ct)
    {
        if (!ImportColumns.Of.TryGetValue(q.Kind, out var columns))
            return Task.FromResult<Result<ExportedFile>>(Error.Validation("Import.Kind", "Unknown import."));
        var table = new ReportTable($"template-{q.Kind.ToString().ToLowerInvariant()}", $"{q.Kind} import", $"استيراد {q.Kind}",
            ImportColumns.Hint(q.Kind) + " Columns marked * are required.",
            columns.Select(c => new ReportColumn(c.Name, c.Name + (c.Required ? " *" : string.Empty), c.Name, ColumnKind.Text)).ToList(), [], null, clock.UtcNow);
        return Task.FromResult<Result<ExportedFile>>(writer.Write(table, ReportFormat.Xlsx, arabic: false));
    }
}

#endregion

#region Command: check or import a file

/// <param name="DryRun">Check only: nothing is saved but the job and its error file.</param>
/// <param name="BranchId">Opening stock: the branch it goes to.</param>
[RequiresPermission(Permissions.DataImport)]
public sealed record ImportCommand(ImportKind Kind, string FileName, byte[] Content, int? BranchId = null, bool DryRun = true) : ICommand<ImportResultDto>;

internal sealed class ImportHandler(IImportFileReader reader, IImportRepository imports, IItemRepository items, IStockRepository stock,
    IPatientRepository patients, ICustomerRepository customers, ISupplierRepository suppliers, IReportFileWriter writer, INotifier notifier,
    ICurrentUser currentUser, IClock clock, BusinessRules rules, IAuditTrail audit) : IRequestHandler<ImportCommand, ImportResultDto>
{
    private const int MaxBytes = 5 * 1024 * 1024;

    public async Task<Result<ImportResultDto>> HandleAsync(ImportCommand c, CancellationToken ct)
    {
        if (!ImportColumns.Of.TryGetValue(c.Kind, out var columns)) return Error.Validation("Import.Kind", "Unknown import.");
        if (c.Content is not { Length: > 0 } || c.Content.Length > MaxBytes) return Error.Validation("Import.File", "Upload an Excel or CSV file of up to 5 MB.");
        if (c.Kind == ImportKind.OpeningStock && (c.BranchId is not { } b || !currentUser.CanAccessBranch(b)))
            return Error.Validation("Import.Branch", "Choose the branch the opening stock goes to.");

        ImportSheet sheet;
        try { sheet = reader.Read(c.Content, c.FileName ?? string.Empty); }
        catch (DomainException e) { return Error.Validation("Import.Unreadable", e.Message); }

        var missing = columns.Where(col => col.Required && !sheet.Headers.Contains(col.Name, StringComparer.OrdinalIgnoreCase)).Select(col => col.Name).ToList();
        if (missing.Count > 0) return Error.Validation("Import.Columns", $"Missing column(s): {string.Join(", ", missing)}. Start from the template.");
        if (sheet.Rows.Count == 0) return Error.Validation("Import.Empty", "The file has no rows.");
        if (sheet.Rows.Count > rules.Integrations.MaxImportRows)
            return Error.Validation("Import.TooLarge", $"Import at most {rules.Integrations.MaxImportRows:N0} rows at a time.");

        var checkedRows = c.Kind switch
        {
            ImportKind.Items => await ItemsAsync(sheet, ct),
            ImportKind.OpeningStock => await OpeningStockAsync(sheet, c.BranchId!.Value, ct),
            ImportKind.Customers => await CustomersAsync(sheet, ct),
            ImportKind.Suppliers => Suppliers(sheet),
            _ => await PricesAsync(sheet, ct)
        };

        var invalid = checkedRows.Where(r => r.Errors.Count > 0).ToList();
        var valid = checkedRows.Where(r => r.Errors.Count == 0).ToList();
        var errorFile = invalid.Count == 0 ? null : ErrorFile(c.Kind, sheet, invalid);
        var jobId = await imports.AddJobAsync(c.Kind, c.FileName ?? "upload", c.BranchId, c.DryRun, checkedRows.Count, valid.Count, invalid.Count,
            c.DryRun ? 0 : valid.Count, errorFile, clock.UtcNow, ct);

        if (!c.DryRun)
        {
            foreach (var row in valid) await row.Apply!(jobId);
            await audit.RecordAsync("Import", $"{c.Kind}Imported", jobId, newValue: $"{valid.Count} row(s) imported, {invalid.Count} rejected",
                branchId: c.BranchId, ct: ct);
            await notifier.NotifyAsync(currentUser.TenantId, NotificationType.ImportFinished, c.BranchId, $"Import of {c.Kind} finished",
                $"{valid.Count} row(s) imported, {invalid.Count} rejected.", jobId, onlyUserId: currentUser.UserId, ct: ct);
        }

        return new ImportResultDto(jobId, c.Kind, c.DryRun, checkedRows.Count, valid.Count, invalid.Count, c.DryRun ? 0 : valid.Count,
            invalid.Take(200).Select(r => new ImportRowError(r.Row.Number, string.Join("; ", r.Errors))).ToList(), errorFile is not null);
    }

    #region Kinds

    private sealed record Checked(ImportRow Row, List<string> Errors, Func<int, Task>? Apply);

    private async Task<List<Checked>> ItemsAsync(ImportSheet sheet, CancellationToken ct)
    {
        var codes = sheet.Rows.Select(r => r.Get("Code")).Where(x => x.Length > 0).ToList();
        var existingCodes = (await imports.GetItemsByCodeAsync(codes, ct)).Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allBarcodes = sheet.Rows.SelectMany(r => Split(r.Get("Barcodes"))).ToList();
        var existingBarcodes = (await imports.GetExistingBarcodesAsync(allBarcodes, ct)).ToHashSet();
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenBarcodes = new HashSet<string>();
        var allowAbove = currentUser.Has(Permissions.PricesAboveOfficial);

        return sheet.Rows.Select(row =>
        {
            var errors = new List<string>();
            var code = row.Get("Code");
            if (existingCodes.Contains(code)) errors.Add($"Code {code} already exists");
            else if (code.Length > 0 && !seenCodes.Add(code)) errors.Add($"Code {code} is twice in the file");

            var barcodes = Split(row.Get("Barcodes")).ToList();
            foreach (var bc in barcodes)
            {
                if (!Gtin.IsValid(bc)) errors.Add($"Invalid barcode {bc} (8, 12, 13 or 14 digits with a valid check digit)");
                else if (existingBarcodes.Contains(bc)) errors.Add($"Barcode {bc} belongs to another item");
                else if (!seenBarcodes.Add(bc)) errors.Add($"Barcode {bc} is twice in the file");
            }

            var strips = Int(row, "StripsPerBox", 1, errors);
            var units = Int(row, "UnitsPerStrip", 1, errors);
            var price = Dec(row, "SellingPrice", null, errors);
            var official = Dec(row, "OfficialPrice", null, errors, optional: true);
            var vat = Dec(row, "VatRate", 0, errors);
            var rx = Bool(row, "RxOnly", false, errors);
            var reorder = Int(row, "ReorderLevel", 0, errors);
            if (vat > 1) vat /= 100;   // 14 means 14%

            Item? item = null;
            if (errors.Count == 0)
                try
                {
                    item = Item.Create(currentUser.TenantId, code, row.Get("NameEn"), row.Get("NameAr"), row.Get("ScientificName"), row.Get("Strength"),
                        row.Get("DosageForm"), strips ?? 1, units ?? 1, official, price ?? 0, vat ?? 0, null, rx, ControlSchedule.None, reorder ?? 0,
                        allowAboveOfficialPrice: allowAbove);
                }
                catch (DomainException e) { errors.Add(e.Message); }

            return new Checked(row, errors, item is null ? null : async _ => await items.AddAsync(item, barcodes, ct));
        }).ToList();
    }

    private async Task<List<Checked>> OpeningStockAsync(ImportSheet sheet, int branchId, CancellationToken ct)
    {
        var byCode = (await imports.GetItemsByCodeAsync(sheet.Rows.Select(r => r.Get("ItemCode")), ct))
            .ToDictionary(x => x.Code, x => x.ItemId, StringComparer.OrdinalIgnoreCase);
        var today = CairoTime.DateOf(clock.UtcNow);
        var seen = new HashSet<(int, string, DateOnly)>();

        return sheet.Rows.Select(row =>
        {
            var errors = new List<string>();
            var code = row.Get("ItemCode");
            if (!byCode.TryGetValue(code, out var itemId)) errors.Add($"No item with code {code}");
            var batch = row.Get("BatchNumber");
            if (batch.Length is 0 or > 50) errors.Add("BatchNumber is required (up to 50 characters)");
            var expiry = Date(row, "ExpiryDate", errors);
            if (expiry is { } e && e <= today) errors.Add($"ExpiryDate {e:yyyy-MM-dd} has passed: expired stock is not opened as sellable");
            var quantity = Int(row, "Quantity", null, errors);
            if (quantity is <= 0) errors.Add("Quantity must be more than zero");
            var cost = Dec(row, "UnitCost", null, errors);
            if (cost is < 0) errors.Add("UnitCost cannot be negative");
            if (errors.Count == 0 && !seen.Add((itemId, batch, expiry!.Value))) errors.Add($"Batch {batch} of {code} is twice in the file");

            return new Checked(row, errors, errors.Count > 0 ? null
                : async jobId => await stock.ReceiveOpeningStockAsync(branchId, itemId, batch, expiry!.Value, quantity!.Value, cost!.Value, jobId, ct));
        }).ToList();
    }

    private async Task<List<Checked>> CustomersAsync(ImportSheet sheet, CancellationToken ct)
    {
        var today = CairoTime.DateOf(clock.UtcNow);
        var seenMobiles = new HashSet<string>();
        var seenIds = new HashSet<string>();
        var result = new List<Checked>();
        foreach (var row in sheet.Rows)
        {
            var errors = new List<string>();
            var birth = row.Get("BirthDate").Length == 0 ? null : Date(row, "BirthDate", errors);
            Patient? patient = null;
            if (errors.Count == 0)
                try
                {
                    patient = Patient.Create(currentUser.TenantId, row.Get("FullName"), NullIfEmpty(Latin(row.Get("NationalId"))), NullIfEmpty(Latin(row.Get("Mobile"))), birth, [],
                        today);
                    if (patient.Mobile is { } m && !seenMobiles.Add(m)) errors.Add($"Mobile {m} is twice in the file");
                    if (patient.NationalId is { } n && !seenIds.Add(n)) errors.Add("National ID is twice in the file");
                    if (errors.Count == 0 && await CustomerChecks.DuplicateAsync(patient, null, patients, customers, ct) is { } duplicate)
                        errors.Add(duplicate.Message);
                }
                catch (DomainException e) { errors.Add(e.Message); }

            var p = patient;
            result.Add(new Checked(row, errors, errors.Count > 0 || p is null ? null : async _ => await patients.AddAsync(p, ct)));
        }
        return result;
    }

    private List<Checked> Suppliers(ImportSheet sheet)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return sheet.Rows.Select(row =>
        {
            var errors = new List<string>();
            var typeText = row.Get("Type");
            var type = SupplierType.Distributor;
            if (typeText.Length > 0 && !Enum.TryParse(typeText, true, out type)) errors.Add($"Type {typeText}: use Distributor, Manufacturer or Other");
            var terms = Int(row, "PaymentTermDays", 0, errors);
            var credit = Dec(row, "CreditLimit", 0, errors);
            var name = row.Get("NameEn").Length > 0 ? row.Get("NameEn") : row.Get("NameAr");
            if (name.Length > 0 && !seen.Add(name)) errors.Add($"Supplier {name} is twice in the file");

            Supplier? supplier = null;
            if (errors.Count == 0)
                try
                {
                    supplier = Supplier.Create(currentUser.TenantId, row.Get("NameEn"), row.Get("NameAr"), type, Latin(row.Get("TaxNumber")), Latin(row.Get("Phone")),
                        terms ?? 0, credit ?? 0);
                }
                catch (DomainException e) { errors.Add(e.Message); }

            return new Checked(row, errors, supplier is null ? null : async _ => await suppliers.AddAsync(supplier, CancellationToken.None));
        }).ToList();
    }

    private async Task<List<Checked>> PricesAsync(ImportSheet sheet, CancellationToken ct)
    {
        var byCode = (await imports.GetItemsByCodeAsync(sheet.Rows.Select(r => r.Get("ItemCode")), ct))
            .ToDictionary(x => x.Code, x => x.ItemId, StringComparer.OrdinalIgnoreCase);
        var loaded = (await items.GetByIdsAsync(byCode.Values, ct)).ToDictionary(i => i.Id);
        var allowAbove = currentUser.Has(Permissions.PricesAboveOfficial);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return sheet.Rows.Select(row =>
        {
            var errors = new List<string>();
            var code = row.Get("ItemCode");
            Item? item = null;
            if (!byCode.TryGetValue(code, out var id) || !loaded.TryGetValue(id, out item)) errors.Add($"No item with code {code}");
            else if (!seen.Add(code)) errors.Add($"Item {code} is twice in the file");
            var price = Dec(row, "SellingPrice", null, errors);
            if (errors.Count == 0)
                try { item!.ChangePrice(price!.Value, allowAbove); }   // checked on the loaded item; saved only on import
                catch (DomainException e) { errors.Add(e.Message); }

            var target = item;
            return new Checked(row, errors, errors.Count > 0 ? null : async _ => await items.UpdatePriceAsync(target!, ct));
        }).ToList();
    }

    #endregion

    #region Cells

    private static IEnumerable<string> Split(string text) => text.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    /// <summary>Arabic-Indic digits (٠-٩) are read as 0-9, and the Arabic decimal sign as a point.</summary>
    private static string Latin(string text) =>
        new(text.Select(ch => ch is >= '٠' and <= '٩' ? (char)('0' + (ch - '٠')) : ch == '٫' ? '.' : ch).ToArray());

    private static int? Int(ImportRow row, string column, int? fallback, List<string> errors)
    {
        var text = Latin(row.Get(column));
        if (text.Length == 0)
        {
            if (fallback is null) errors.Add($"{column} is required");
            return fallback;
        }
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d == Math.Floor(d) && d is >= 0 and <= int.MaxValue)
            return (int)d;
        errors.Add($"{column} must be a whole number ({text})");
        return null;
    }

    private static decimal? Dec(ImportRow row, string column, decimal? fallback, List<string> errors, bool optional = false)
    {
        var text = Latin(row.Get(column)).Replace(",", string.Empty);
        if (text.Length == 0)
        {
            if (fallback is null && !optional) errors.Add($"{column} is required");
            return fallback;
        }
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        errors.Add($"{column} must be a number ({text})");
        return null;
    }

    private static bool Bool(ImportRow row, string column, bool fallback, List<string> errors)
    {
        var text = row.Get(column).ToLowerInvariant();
        if (text.Length == 0) return fallback;
        if (text is "yes" or "y" or "true" or "1" or "نعم") return true;
        if (text is "no" or "n" or "false" or "0" or "لا") return false;
        errors.Add($"{column} must be yes or no ({text})");
        return fallback;
    }

    /// <summary>yyyy-mm-dd, dd/mm/yyyy, or an Excel date number.</summary>
    private static DateOnly? Date(ImportRow row, string column, List<string> errors)
    {
        var text = Latin(row.Get(column));
        if (text.Length == 0) { errors.Add($"{column} is required"); return null; }
        if (DateOnly.TryParseExact(text, ["yyyy-MM-dd", "yyyy/MM/dd", "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-ddTHH:mm:ss"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var d)) return d;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is > 20000 and < 80000)
            return DateOnly.FromDateTime(DateTime.FromOADate(serial));
        errors.Add($"{column} is not a date ({text}); use yyyy-mm-dd");
        return null;
    }

    #endregion

    /// <summary>AC-INT-1: the rejected rows as they were, with the row number and the reasons.</summary>
    private byte[] ErrorFile(ImportKind kind, ImportSheet sheet, IReadOnlyList<Checked> invalid)
    {
        var columns = new List<ReportColumn> { new("Row", "Row", "الصف", ColumnKind.Integer) };
        columns.AddRange(sheet.Headers.Select(h => new ReportColumn(h, h, h, ColumnKind.Text)));
        columns.Add(new ReportColumn("Errors", "Errors", "الأخطاء", ColumnKind.Text));
        var rows = invalid.Select(r => (IReadOnlyList<object?>)new object?[] { r.Row.Number }
            .Concat(sheet.Headers.Select(h => (object?)r.Row.Get(h)))
            .Append(string.Join("; ", r.Errors)).ToList()).ToList();
        var table = new ReportTable($"import-errors-{kind.ToString().ToLowerInvariant()}", $"{kind} import: rejected rows", $"صفوف مرفوضة: {kind}",
            "Fix these rows and import this file again; the Row column is ignored.", columns, rows, null, clock.UtcNow);
        return writer.Write(table, ReportFormat.Xlsx, arabic: false).Content;
    }
}

#endregion

#region Queries: jobs and error files

[RequiresPermission(Permissions.DataImport)]
public sealed record GetImportJobsQuery(int Max = 50) : IQuery<IReadOnlyList<ImportJobRow>>;

internal sealed class GetImportJobsHandler(IImportRepository imports) : IRequestHandler<GetImportJobsQuery, IReadOnlyList<ImportJobRow>>
{
    public async Task<Result<IReadOnlyList<ImportJobRow>>> HandleAsync(GetImportJobsQuery q, CancellationToken ct) =>
        Result<IReadOnlyList<ImportJobRow>>.Success(await imports.GetJobsAsync(Math.Clamp(q.Max, 1, 200), ct));
}

[RequiresPermission(Permissions.DataImport)]
public sealed record GetImportErrorFileQuery(int JobId) : IQuery<ExportedFile>;

internal sealed class GetImportErrorFileHandler(IImportRepository imports) : IRequestHandler<GetImportErrorFileQuery, ExportedFile>
{
    public async Task<Result<ExportedFile>> HandleAsync(GetImportErrorFileQuery q, CancellationToken ct) =>
        await imports.GetErrorFileAsync(q.JobId, ct) is { } f
            ? new ExportedFile(f.FileName, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", f.Content)
            : Errors.NotFound("ImportErrors", q.JobId);
}

#endregion
