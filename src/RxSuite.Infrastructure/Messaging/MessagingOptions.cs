namespace RxSuite.Infrastructure.Messaging;

// SETTINGS for the WhatsApp and SMS adapters (section "Messaging"). Each pharmacy normally connects its own
// accounts on the Integrations screen (INT-11); the "Shared" accounts here are RxSuite's own, used by a
// pharmacy that has not connected one (leave them empty to send nothing for such pharmacies).

#region Options

public sealed class MessagingOptions
{
    public const string SectionName = "Messaging";

    public WhatsAppPlatformOptions WhatsApp { get; init; } = new();
    public SmsPlatformOptions Sms { get; init; } = new();
}

/// <summary>RxSuite's Meta app: every pharmacy's WhatsApp number is connected to it, so its webhook is one for all.</summary>
public sealed class WhatsAppPlatformOptions
{
    public string GraphBaseUrl { get; init; } = "https://graph.facebook.com";

    /// <summary>The Graph API version every call uses. Meta supports each version for about two years.</summary>
    public string GraphVersion { get; init; } = "v26.0";

    /// <summary>The Meta app secret: Meta signs each webhook with it (X-Hub-Signature-256). Keep it out of source control.</summary>
    public string AppSecret { get; init; } = string.Empty;

    /// <summary>Any string; entered in the Meta app's webhook settings, and echoed back by Meta when it verifies the address.</summary>
    public string VerifyToken { get; init; } = string.Empty;

    /// <summary>Template language when the pharmacy did not choose one: "ar" or "en".</summary>
    public string DefaultLanguage { get; init; } = "ar";

    /// <summary>RxSuite's own WhatsApp number, for pharmacies without one. Empty: none.</summary>
    public string SharedPhoneNumberId { get; init; } = string.Empty;
    public string SharedAccessToken { get; init; } = string.Empty;
}

public sealed class SmsPlatformOptions
{
    public string SmsMisrUrl { get; init; } = "https://smsmisr.com/api/SMS/";

    /// <summary>SMS Misr's language codes. Its page shows 1 and 2 without naming them; confirm with the account manager.</summary>
    public string SmsMisrEnglishCode { get; init; } = "1";
    public string SmsMisrArabicCode { get; init; } = "2";

    /// <summary>RxSuite's own SMS Misr account, for pharmacies without one. Empty: none.</summary>
    public string SharedUsername { get; init; } = string.Empty;
    public string SharedPassword { get; init; } = string.Empty;
    public string SharedSender { get; init; } = string.Empty;

    /// <summary>"1" live, "2" SMS Misr's test environment.</summary>
    public string SharedEnvironment { get; init; } = "1";
}

#endregion
