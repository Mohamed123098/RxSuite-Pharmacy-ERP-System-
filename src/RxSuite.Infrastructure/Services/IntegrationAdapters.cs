using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using RxSuite.Application.Abstractions;
using RxSuite.Application.Features.Integrations;
using RxSuite.Domain.Common;

namespace RxSuite.Infrastructure.Services;

// ADAPTERS for BRD 8.16: encryption of stored secrets, the webhook HTTP sender and the import file reader.

#region Secret protector (ASP.NET data protection)

/// <summary>
/// Encrypts provider credentials and webhook signing secrets with ASP.NET data protection. In production
/// the key ring must be shared and persisted (e.g. PersistKeysToAzureBlobStorage + ProtectKeysWithAzureKeyVault),
/// or secrets saved on one server cannot be read on another.
/// </summary>
internal sealed class SecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("RxSuite.Integrations.Secrets.v1");

    public string Protect(string plain) => _protector.Protect(plain);

    public string Unprotect(string protectedText) => _protector.Unprotect(protectedText);
}

#endregion

#region Webhook sender

/// <summary>
/// Posts one event as JSON with the signature header. Only public addresses are called: the connection
/// resolves the host itself and refuses private, loopback and link-local addresses, so a webhook cannot
/// be pointed at the servers inside our network (SSRF), even through DNS tricks. No redirects; 10 seconds.
/// </summary>
internal sealed class WebhookSender : IWebhookSender
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var target = addresses.FirstOrDefault(IsPublic) ?? throw new HttpRequestException("The webhook host does not resolve to a public address.");
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }) { Timeout = TimeSpan.FromSeconds(10) };

    public async Task<WebhookSendResult> SendAsync(string url, string eventName, string payload, string signature, long deliveryId, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-RxSuite-Event", eventName);
            request.Headers.Add("X-RxSuite-Signature", signature);
            request.Headers.Add("X-RxSuite-Delivery", deliveryId.ToString(CultureInfo.InvariantCulture));   // the receiver can ignore repeats
            using var response = await Http.SendAsync(request, ct);
            var code = (int)response.StatusCode;
            return new WebhookSendResult(response.IsSuccessStatusCode, code, response.IsSuccessStatusCode ? null : $"HTTP {code}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or SocketException)
        {
            return new WebhookSendResult(false, null, e.Message);
        }
    }

    internal static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return (b[0] & 0xFE) != 0xFC;   // unique local fc00::/7
        return !(b[0] == 10 || b[0] == 0 || b[0] >= 224 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                 || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127) || b[0] == 127);
    }
}

#endregion

#region Import file reader (xlsx and CSV)

/// <summary>
/// Reads the first sheet of an .xlsx (Office Open XML, read directly: shared strings, inline strings,
/// numbers, booleans) or a CSV (comma or semicolon, UTF-8 with or without BOM). The header row is the
/// first of the first ten rows that has two or more non-empty cells, so the wizard's own templates
/// (title lines above the header) read back as they are.
/// </summary>
internal sealed class ImportFileReader : IImportFileReader
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/package/2006/relationships";

    public ImportSheet Read(byte[] content, string fileName)
    {
        var raw = fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || !(content.Length > 1 && content[0] == 'P' && content[1] == 'K')
            ? Csv(content)
            : Xlsx(content);

        var headerIndex = raw.Take(10).ToList().FindIndex(r => r.Values.Count(v => v.Length > 0) >= 2);
        if (headerIndex < 0) throw new DomainException("No header row found: the first rows should hold the column names.");
        var header = raw[headerIndex];
        var columns = header.Values.Select(h => h.Replace("*", string.Empty).Trim()).ToList();

        var rows = raw.Skip(headerIndex + 1)
            .Where(r => r.Values.Any(v => v.Length > 0))
            .Select(r => new ImportRow(r.Number, columns
                .Select((name, i) => (name, value: i < r.Values.Count ? r.Values[i] : string.Empty))
                .Where(x => x.name.Length > 0)
                .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().value, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        return new ImportSheet(columns.Where(c => c.Length > 0).ToList(), rows);
    }

    private sealed record RawRow(int Number, List<string> Values);

    private static List<RawRow> Xlsx(byte[] content)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
            XDocument Load(string path) => XDocument.Load((zip.GetEntry(path) ?? throw new DomainException($"The workbook has no {path}.")).Open());

            var shared = zip.GetEntry("xl/sharedStrings.xml") is { } ss
                ? XDocument.Load(ss.Open()).Root!.Elements(S + "si").Select(si => string.Concat(si.Descendants(S + "t").Select(t => t.Value))).ToList()
                : [];

            // The first sheet of the workbook, through its relationship.
            var firstSheet = Load("xl/workbook.xml").Root!.Element(S + "sheets")!.Elements(S + "sheet").First();
            var relId = (string)firstSheet.Attribute(R + "id")!;
            var target = (string)Load("xl/_rels/workbook.xml.rels").Root!.Elements(P + "Relationship").First(r => (string)r.Attribute("Id")! == relId)
                .Attribute("Target")!;
            var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;

            return Load(path).Root!.Descendants(S + "row").Select(row =>
            {
                var values = new List<string>();
                foreach (var c in row.Elements(S + "c"))
                {
                    var column = ColumnIndex((string?)c.Attribute("r") ?? string.Empty, values.Count);
                    while (values.Count < column) values.Add(string.Empty);
                    var v = c.Element(S + "v")?.Value ?? string.Empty;
                    values.Add((string?)c.Attribute("t") switch
                    {
                        "s" => int.TryParse(v, out var i) && i < shared.Count ? shared[i] : string.Empty,
                        "inlineStr" => string.Concat(c.Descendants(S + "t").Select(t => t.Value)),
                        "b" => v == "1" ? "yes" : "no",
                        _ => v
                    });
                }
                return new RawRow((int?)row.Attribute("r") ?? 0, values.Select(x => x.Trim()).ToList());
            }).ToList();
        }
        catch (Exception e) when (e is InvalidDataException or System.Xml.XmlException or InvalidOperationException or NullReferenceException)
        {
            throw new DomainException("The file is not a readable Excel workbook (.xlsx). Save it as .xlsx or .csv and try again.");
        }
    }

    /// <summary>"C7" is column 2 (zero-based); without a reference, the next column.</summary>
    private static int ColumnIndex(string reference, int next)
    {
        var letters = new string(reference.TakeWhile(char.IsLetter).ToArray());
        if (letters.Length == 0) return next;
        return letters.Aggregate(0, (n, ch) => n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1)) - 1;
    }

    private static List<RawRow> Csv(byte[] content)
    {
        var text = new UTF8Encoding(false).GetString(content).TrimStart('﻿');
        var firstLine = text.Split('\n')[0];
        var separator = firstLine.Count(ch => ch == ';') > firstLine.Count(ch => ch == ',') ? ';' : ',';

        var rows = new List<RawRow>();
        var values = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var number = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == separator) { values.Add(Clean(cell)); cell.Clear(); }
            else if (ch == '\n')
            {
                values.Add(Clean(cell)); cell.Clear();
                rows.Add(new RawRow(number++, values));
                values = [];
            }
            else if (ch != '\r') cell.Append(ch);
        }
        if (cell.Length > 0 || values.Count > 0) { values.Add(Clean(cell)); rows.Add(new RawRow(number, values)); }
        return rows;

        // A leading apostrophe is how our own exports keep text that looks like a formula; it is not data.
        static string Clean(StringBuilder b) { var s = b.ToString().Trim(); return s.StartsWith('\'') ? s[1..] : s; }
    }
}

#endregion
