using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Controlled;
using RxSuite.Application.Features.Reports;

namespace RxSuite.Infrastructure.Services;

// ADAPTER for REP-07: writes a report as an Excel workbook (.xlsx, Office Open XML written directly, no
// library) or a CSV that Excel opens with Arabic intact (UTF-8 with a byte-order mark). Text is never
// written as a formula, so a value such as "=HYPERLINK(...)" stays text.

internal sealed class ReportFileWriter : IReportFileWriter
{
    #region Entry

    public ExportedFile Write(ReportTable table, ReportFormat format, bool arabic)
    {
        var name = $"{table.Code}-{table.GeneratedAtUtc:yyyyMMdd-HHmm}";
        return format == ReportFormat.Csv
            ? new ExportedFile(name + ".csv", "text/csv", Csv(table, arabic))
            : new ExportedFile(name + ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Xlsx(table, arabic));
    }

    private static string Title(ReportColumn c, bool arabic) => arabic ? c.TitleAr : c.TitleEn;

    #endregion

    #region CSV

    private static byte[] Csv(ReportTable t, bool arabic)
    {
        var text = new StringBuilder();
        text.AppendLine(Row([arabic ? t.TitleAr : t.TitleEn]));
        text.AppendLine(Row([t.Subtitle]));
        text.AppendLine(Row(t.Columns.Select(c => Title(c, arabic))));
        foreach (var row in t.Rows) text.AppendLine(Row(row.Select((v, i) => Format(v, t.Columns[i].Kind, arabic))));
        if (t.Totals is { } totals)
            text.AppendLine(Row(totals.Select((v, i) => i == 0 && v is null ? (arabic ? "الإجمالي" : "Total") : Format(v, t.Columns[i].Kind, arabic))));
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())];
    }

    /// <summary>Every value quoted; text that would start a formula is prefixed with an apostrophe.</summary>
    private static string Row(IEnumerable<string?> values) => string.Join(",", values.Select(v =>
    {
        var text = v ?? string.Empty;
        if (text.Length > 0 && "=+-@".Contains(text[0]) && !decimal.TryParse(text, CultureInfo.InvariantCulture, out _)) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }));

    private static string? Format(object? v, ColumnKind kind, bool arabic) => v switch
    {
        null => null,
        bool b => kind == ColumnKind.YesNo ? (b ? (arabic ? "نعم" : "Yes") : (arabic ? "لا" : "No")) : b.ToString(),
        DateTime d => kind == ColumnKind.Date ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal m when kind == ColumnKind.Money => m.ToString("0.00", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString()
    };

    #endregion

    #region XLSX

    // Styles (cellXfs index): 0 normal, 1 header, 2 money, 3 integer, 4 number/percent, 5 date, 6 date-time, 7 bold money, 8 title, 9 bold.
    private const string Styles = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
          <numFmts count="3"><numFmt numFmtId="164" formatCode="#,##0.00"/><numFmt numFmtId="165" formatCode="yyyy-mm-dd"/><numFmt numFmtId="166" formatCode="yyyy-mm-dd hh:mm"/></numFmts>
          <fonts count="3"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="14"/><name val="Calibri"/></font></fonts>
          <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFDDEBF7"/></patternFill></fill></fills>
          <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
          <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
          <cellXfs count="10">
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
            <xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>
            <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="3" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="4" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="166" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="164" fontId="1" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyFont="1"/>
            <xf numFmtId="0" fontId="2" fillId="0" borderId="0" xfId="0" applyFont="1"/>
            <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/>
          </cellXfs>
          <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
        </styleSheet>
        """;

    private static byte[] Xlsx(ReportTable t, bool arabic)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """);
            Add(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Add(zip, "xl/workbook.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="{Escape(SheetName(t.Code))}" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Add(zip, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Add(zip, "xl/styles.xml", Styles);
            Add(zip, "xl/worksheets/sheet1.xml", Sheet(t, arabic));
        }
        return stream.ToArray();
    }

    private static string Sheet(ReportTable t, bool arabic)
    {
        var x = new StringBuilder();
        x.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        x.Append($"""<sheetViews><sheetView workbookViewId="0"{(arabic ? " rightToLeft=\"1\"" : "")}><pane ySplit="4" topLeftCell="A5" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>""");

        x.Append("<cols>");
        for (var i = 0; i < t.Columns.Count; i++)
        {
            var c = t.Columns[i];
            var width = c.Kind switch { ColumnKind.Text => 28, ColumnKind.DateTime => 18, ColumnKind.Date => 12, _ => 14 };
            x.Append($"""<col min="{i + 1}" max="{i + 1}" width="{Math.Max(width, Title(c, arabic).Length + 2)}" customWidth="1"/>""");
        }
        x.Append("</cols><sheetData>");

        var r = 1;
        x.Append($"<row r=\"{r}\">{Text(r, 0, arabic ? t.TitleAr : t.TitleEn, 8)}</row>"); r++;
        x.Append($"<row r=\"{r}\">{Text(r, 0, t.Subtitle, 0)}</row>"); r += 2;
        x.Append($"<row r=\"{r}\">{string.Concat(t.Columns.Select((c, i) => Text(r, i, Title(c, arabic), 1)))}</row>"); r++;

        foreach (var row in t.Rows)
        {
            x.Append($"<row r=\"{r}\">{string.Concat(row.Select((v, i) => Cell(r, i, v, t.Columns[i].Kind, arabic, bold: false)))}</row>");
            r++;
        }

        if (t.Totals is { } totals)
            x.Append($"<row r=\"{r}\">{string.Concat(totals.Select((v, i) => i == 0 && v is null
                ? Text(r, 0, arabic ? "الإجمالي" : "Total", 9)
                : Cell(r, i, v, t.Columns[i].Kind, arabic, bold: true)))}</row>");

        x.Append("</sheetData></worksheet>");
        return x.ToString();
    }

    private static string Cell(int row, int col, object? v, ColumnKind kind, bool arabic, bool bold)
    {
        var at = Ref(row, col);
        switch (v)
        {
            case null: return string.Empty;
            case bool b: return Text(row, col, b ? (arabic ? "نعم" : "Yes") : (arabic ? "لا" : "No"), 0);
            case DateTime d: return $"<c r=\"{at}\" s=\"{(kind == ColumnKind.Date ? 5 : 6)}\"><v>{d.ToOADate().ToString(CultureInfo.InvariantCulture)}</v></c>";
            case DateOnly d: return $"<c r=\"{at}\" s=\"5\"><v>{d.ToDateTime(TimeOnly.MinValue).ToOADate().ToString(CultureInfo.InvariantCulture)}</v></c>";
            case string s: return Text(row, col, s, 0);
        }
        if (v is IConvertible && decimal.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var n))
        {
            var style = kind switch { ColumnKind.Money => bold ? 7 : 2, ColumnKind.Integer => 3, ColumnKind.Number or ColumnKind.Percent => 4, _ => 0 };
            return $"<c r=\"{at}\" s=\"{style}\"><v>{n.ToString(CultureInfo.InvariantCulture)}</v></c>";
        }
        return Text(row, col, v.ToString() ?? string.Empty, 0);
    }

    private static string Text(int row, int col, string text, int style) =>
        $"<c r=\"{Ref(row, col)}\" t=\"inlineStr\" s=\"{style}\"><is><t xml:space=\"preserve\">{Escape(text)}</t></is></c>";

    private static string Ref(int row, int col)
    {
        var letters = string.Empty;
        for (var n = col + 1; n > 0; n = (n - 1) / 26) letters = (char)('A' + (n - 1) % 26) + letters;
        return letters + row.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>XML-escaped, without characters XML 1.0 forbids.</summary>
    private static string Escape(string text) =>
        SecurityElement.Escape(new string(text.Where(ch => ch is '\t' or '\n' or '\r' || ch >= ' ').ToArray())) ?? string.Empty;

    private static string SheetName(string code) => new(code.Where(ch => !"[]:*?/\\".Contains(ch)).Take(31).ToArray());

    private static void Add(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content.TrimStart());
    }

    #endregion
}
