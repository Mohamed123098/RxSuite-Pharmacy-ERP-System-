using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RxSuite.Application.Abstractions;

namespace RxSuite.Infrastructure.Messaging;

// ADAPTER to Meta's WhatsApp Cloud API (INT-02): sends an approved template with its values, and fetches a
// photo a customer sent (ONL-03). One HttpClient (typed client); the account comes with each call, since
// every pharmacy has its own number and token.

#region Phone numbers

/// <summary>WhatsApp and the SMS gateways want the number with its country code and no "+": 01xxxxxxxxx becomes 201xxxxxxxxx.</summary>
internal static class PhoneNumbers
{
    public static string ToInternational(string mobile)
    {
        var digits = new string(mobile.Select(ch => ch is >= '٠' and <= '٩' ? (char)('0' + (ch - '٠')) : ch).Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) return digits[2..];
        if (digits.Length == 11 && digits.StartsWith("01", StringComparison.Ordinal)) return "2" + digits;   // Egyptian mobile
        return digits;
    }
}

#endregion

#region Client

internal sealed partial class WhatsAppCloudClient(HttpClient http, MessagingOptions options)
{
    /// <summary>Meta's limit for a template body is 1,024 characters; the fixed words take some of it.</summary>
    private const int MaxValuesLength = 900;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    #region Send a template

    public async Task<MessageSendResult> SendTemplateAsync(WhatsAppAccount account, string mobile, string template,
        IReadOnlyList<string> values, CancellationToken ct)
    {
        var payload = new
        {
            messaging_product = "whatsapp",
            recipient_type = "individual",
            to = PhoneNumbers.ToInternational(mobile),
            type = "template",
            template = new
            {
                name = template,
                language = new { code = account.Language },
                components = values.Count == 0
                    ? Array.Empty<object>()
                    : [new { type = "body", parameters = Clean(values).Select(v => new { type = "text", text = v }).ToArray() }]
            }
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Url($"{account.PhoneNumberId}/messages"))
            {
                Content = JsonContent.Create(payload, options: Json)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode) return new MessageSendResult(MessageOutcome.Failed, Error: MetaError(body, (int)response.StatusCode));
            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0
                ? messages[0].GetProperty("id").GetString()
                : null;
            return id is null
                ? new MessageSendResult(MessageOutcome.Failed, Error: "WhatsApp accepted the call but returned no message id.")
                : new MessageSendResult(MessageOutcome.Sent, id);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new MessageSendResult(MessageOutcome.Failed, Error: "WhatsApp could not be reached: " + e.Message);
        }
    }

    /// <summary>
    /// Meta refuses a value with a line break or a tab, or more than four spaces in a row, and the whole
    /// body has a length limit: line breaks become " - ", spaces are squeezed, and long values are cut.
    /// </summary>
    internal static IReadOnlyList<string> Clean(IReadOnlyList<string> values)
    {
        var cleaned = values.Select(v => Spaces().Replace(LineBreaks().Replace(v ?? string.Empty, " - "), " ").Trim())
            .Select(v => v.Length == 0 ? "-" : v)
            .ToList();
        while (cleaned.Sum(v => v.Length) > MaxValuesLength)
        {
            var longest = cleaned.IndexOf(cleaned.MaxBy(v => v.Length)!);
            var over = cleaned.Sum(v => v.Length) - MaxValuesLength;
            var keep = Math.Max(1, cleaned[longest].Length - over - 1);
            cleaned[longest] = cleaned[longest][..keep] + "…";
        }
        return cleaned;
    }

    [GeneratedRegex(@"[\r\n\t]+")]
    private static partial Regex LineBreaks();

    [GeneratedRegex(@" {2,}")]
    private static partial Regex Spaces();

    #endregion

    #region Fetch a customer's photo

    /// <summary>Two calls: the media id gives a short-lived URL, which is then fetched with the same token.</summary>
    public async Task<(string ContentType, byte[] Content)?> DownloadMediaAsync(WhatsAppAccount account, string mediaId, int maxBytes,
        CancellationToken ct)
    {
        try
        {
            using var info = new HttpRequestMessage(HttpMethod.Get, Url(Uri.EscapeDataString(mediaId)));
            info.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
            using var infoResponse = await http.SendAsync(info, ct);
            if (!infoResponse.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await infoResponse.Content.ReadAsStringAsync(ct));
            var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
            var size = doc.RootElement.TryGetProperty("file_size", out var s) && s.TryGetInt64(out var n) ? n : 0;
            var mime = doc.RootElement.TryGetProperty("mime_type", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            if (url is null || size > maxBytes || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            // The file is served from Meta's own host only; never follow a URL elsewhere with the token.
            if (!Uri.TryCreate(url, UriKind.Absolute, out var fileUri) || fileUri.Scheme != Uri.UriSchemeHttps || !IsMetaHost(fileUri.Host)) return null;

            using var file = new HttpRequestMessage(HttpMethod.Get, fileUri);
            file.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
            using var fileResponse = await http.SendAsync(file, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!fileResponse.IsSuccessStatusCode || fileResponse.Content.Headers.ContentLength > maxBytes) return null;
            var bytes = await fileResponse.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length > maxBytes ? null : (mime, bytes);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    #endregion

    /// <summary>Meta serves media from lookaside.fbsbx.com; its other content hosts are allowed too.</summary>
    internal static bool IsMetaHost(string host) =>
        new[] { "fbsbx.com", "facebook.com", "fbcdn.net", "whatsapp.net" }
            .Any(d => host.Equals(d, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));

    private Uri Url(string path) => new($"{options.WhatsApp.GraphBaseUrl.TrimEnd('/')}/{options.WhatsApp.GraphVersion}/{path}");

    /// <summary>Meta's error body: { "error": { "message", "code", "error_data": { "details" } } }.</summary>
    internal static string MetaError(string body, int httpStatus)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                var code = e.TryGetProperty("code", out var c) ? c.ToString() : httpStatus.ToString(CultureInfo.InvariantCulture);
                var message = e.TryGetProperty("message", out var m) ? m.GetString() : null;
                var details = e.TryGetProperty("error_data", out var d) && d.TryGetProperty("details", out var dd) ? dd.GetString() : null;
                return new StringBuilder("WhatsApp ").Append(code).Append(": ").Append(message ?? "error")
                    .Append(details is null ? string.Empty : " (" + details + ")").ToString();
            }
        }
        catch (JsonException)
        {
        }
        return $"WhatsApp HTTP {httpStatus}";
    }
}

#endregion
