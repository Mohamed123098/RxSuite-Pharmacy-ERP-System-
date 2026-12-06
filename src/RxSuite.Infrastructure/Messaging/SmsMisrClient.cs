using System.Text.Json;
using RxSuite.Application.Abstractions;

namespace RxSuite.Infrastructure.Messaging;

// ADAPTER to SMS Misr (INT-03): one form POST per message. Code 1901 means accepted; any other code is
// reported as it came, for the health screen and the message log.

#region Client

internal sealed class SmsMisrClient(HttpClient http, MessagingOptions options)
{
    public const string Accepted = "1901";

    public async Task<MessageSendResult> SendAsync(SmsAccount account, string mobile, string text, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["environment"] = account.Environment,
            ["username"] = account.Username,
            ["password"] = account.Password,
            ["sender"] = account.Sender,
            ["mobile"] = PhoneNumbers.ToInternational(mobile),
            ["language"] = HasArabic(text) ? options.Sms.SmsMisrArabicCode : options.Sms.SmsMisrEnglishCode,
            ["message"] = text
        };

        try
        {
            using var response = await http.PostAsync(options.Sms.SmsMisrUrl, new FormUrlEncodedContent(form), ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) return new MessageSendResult(MessageOutcome.Failed, Error: $"SMS Misr HTTP {(int)response.StatusCode}");

            using var doc = JsonDocument.Parse(body);
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.ToString() : null;
            var id = doc.RootElement.TryGetProperty("SMSID", out var s) ? s.ToString() : null;
            return code == Accepted
                ? new MessageSendResult(MessageOutcome.Sent, id)
                : new MessageSendResult(MessageOutcome.Failed, Error: $"SMS Misr code {code ?? "?"}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new MessageSendResult(MessageOutcome.Failed, Error: "SMS Misr could not be reached: " + e.Message);
        }
    }

    /// <summary>Arabic letters need SMS Misr's Arabic (Unicode) language code; Latin text goes as English.</summary>
    internal static bool HasArabic(string text) => text.Any(ch => ch is >= '؀' and <= 'ۿ');
}

#endregion
