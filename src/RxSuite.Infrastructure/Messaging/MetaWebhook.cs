using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RxSuite.Application.Features.Integrations;
using RxSuite.Domain.Customers;

namespace RxSuite.Infrastructure.Messaging;

// Meta's WhatsApp webhook: checks that Meta sent it (HMAC-SHA256 of the raw body with the app secret, in
// X-Hub-Signature-256) and reads it into the facts the use cases need. Kept apart from the controller so
// both can be checked without HTTP.
//
//   { "object": "whatsapp_business_account",
//     "entry": [ { "changes": [ { "field": "messages", "value": {
//         "metadata": { "phone_number_id": "..." },
//         "contacts": [ { "wa_id": "...", "profile": { "name": "..." } } ],
//         "messages": [ { "from", "id", "timestamp", "type": "text" | "image" | ..., "text": { "body" }, "image": { "id", "caption" } } ],
//         "statuses": [ { "id": "wamid...", "status": "sent" | "delivered" | "read" | "failed", "timestamp",
//                         "errors": [ { "code", "title", "error_data": { "details" } } ] } ] } } ] } ] }

#region Model

/// <summary>A message a customer sent to a pharmacy's WhatsApp number.</summary>
public sealed record IncomingWhatsAppMessage(string PhoneNumberId, string From, string? Name, string? Text, string? MediaId);

public sealed record MetaWebhookBatch(IReadOnlyList<ProviderStatusReport> Statuses, IReadOnlyList<IncomingWhatsAppMessage> Messages);

#endregion

#region Reader

public static class MetaWebhook
{
    public const string SignatureHeader = "X-Hub-Signature-256";

    /// <summary>True when the header is "sha256=" + the HMAC-SHA256 of the exact bytes received, keyed with the app secret.</summary>
    public static bool IsSignatureValid(byte[] body, string? header, string appSecret)
    {
        if (string.IsNullOrEmpty(appSecret) || header is null || !header.StartsWith("sha256=", StringComparison.Ordinal)) return false;
        byte[] given;
        try
        {
            given = Convert.FromHexString(header["sha256=".Length..]);
        }
        catch (FormatException)
        {
            return false;
        }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), body);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    public static string Sign(byte[] body, string appSecret) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), body)).ToLowerInvariant();

    /// <summary>Reads what RxSuite acts on and skips the rest (other fields, unknown statuses).</summary>
    public static MetaWebhookBatch Parse(byte[] body)
    {
        var statuses = new List<ProviderStatusReport>();
        var messages = new List<IncomingWhatsAppMessage>();
        using var doc = JsonDocument.Parse(body);

        foreach (var entry in Array(doc.RootElement, "entry"))
        foreach (var change in Array(entry, "changes"))
        {
            if (Text(change, "field") != "messages" || !change.TryGetProperty("value", out var value)) continue;
            var phoneNumberId = value.TryGetProperty("metadata", out var meta) ? Text(meta, "phone_number_id") : null;

            foreach (var s in Array(value, "statuses"))
            {
                var status = Text(s, "status") switch
                {
                    "sent" => ProviderStatus.Sent,
                    "delivered" => ProviderStatus.Delivered,
                    "read" => ProviderStatus.Read,
                    "failed" => ProviderStatus.Failed,
                    _ => (ProviderStatus?)null
                };
                var id = Text(s, "id");
                if (status is null || id is null) continue;
                statuses.Add(new ProviderStatusReport(id, status.Value, Time(Text(s, "timestamp")), Error(s)));
            }

            if (phoneNumberId is null) continue;
            var names = Array(value, "contacts").Where(c => Text(c, "wa_id") is not null)
                .GroupBy(c => Text(c, "wa_id")!).ToDictionary(g => g.Key, g => g.First().TryGetProperty("profile", out var p) ? Text(p, "name") : null);
            foreach (var m in Array(value, "messages"))
            {
                var from = Text(m, "from");
                if (from is null) continue;
                var type = Text(m, "type") ?? "unknown";
                var (text, mediaId) = type switch
                {
                    "text" => (m.TryGetProperty("text", out var t) ? Text(t, "body") : null, (string?)null),
                    "image" => (m.TryGetProperty("image", out var i) ? Text(i, "caption") : null, m.TryGetProperty("image", out var i2) ? Text(i2, "id") : null),
                    // A prescription sent as a file: only images are taken (a PDF waits for the pharmacist on WhatsApp).
                    "document" when m.TryGetProperty("document", out var d) && (Text(d, "mime_type") ?? string.Empty).StartsWith("image/", StringComparison.Ordinal) =>
                        (Text(d, "caption"), Text(d, "id")),
                    "button" => (m.TryGetProperty("button", out var b) ? Text(b, "text") : null, null),
                    "interactive" => (Interactive(m), null),
                    // A voice note, a location, a PDF...: the pharmacist is told something arrived and answers on WhatsApp.
                    _ => ($"[{type} message: open WhatsApp to see it]", null)
                };
                if (string.IsNullOrWhiteSpace(text) && mediaId is null) continue;
                messages.Add(new IncomingWhatsAppMessage(phoneNumberId, from, names.GetValueOrDefault(from), text, mediaId));
            }
        }
        return new MetaWebhookBatch(statuses, messages);
    }

    #region JSON helpers

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? v.ToString()
            : null;

    private static DateTime Time(string? unixSeconds) =>
        long.TryParse(unixSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t)
            ? DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime
            : DateTime.UtcNow;

    /// <summary>"131026: Message undeliverable (the details)" from the first error, if any.</summary>
    private static string? Error(JsonElement status)
    {
        var first = Array(status, "errors").FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object) return null;
        var details = first.TryGetProperty("error_data", out var d) ? Text(d, "details") : null;
        return $"{Text(first, "code")}: {Text(first, "title") ?? Text(first, "message")}" + (details is null ? string.Empty : $" ({details})");
    }

    private static string? Interactive(JsonElement m)
    {
        if (!m.TryGetProperty("interactive", out var i)) return null;
        foreach (var kind in new[] { "button_reply", "list_reply" })
            if (i.TryGetProperty(kind, out var reply)) return Text(reply, "title");
        return null;
    }

    #endregion
}

#endregion
