using RxSuite.Domain.Common;

namespace RxSuite.Domain.Clinical;

// BRD 8.11 "Customers and loyalty": the patient of BRD 8.6 is also the pharmacy's customer. One
// record per person, so prescriptions, insurance cards, the register and purchases share it.
//   CRM-01  profile: mobile (unique), gender, birth date, address, national ID, conditions, notes
//   CRM-02  consents with date and channel, kept as a history
//   CRM-06  the credit limit of the customer's account
//   CRM-08 / BR-CRM-3  anonymisation: personal fields go, the sales history stays

#region Enums and value types

public enum Gender : byte { Unspecified = 0, Male = 1, Female = 2 }

/// <summary>CRM-02: data processing and marketing are asked separately; refill reminders have their own consent.</summary>
public enum ConsentType : byte { DataProcessing = 1, Marketing = 2, RefillReminders = 3 }

/// <summary>Where the customer gave or withdrew the consent.</summary>
public enum ConsentChannel : byte { InPerson = 1, Phone = 2, WhatsApp = 3, Sms = 4, App = 5 }

/// <summary>CRM-02: one consent decision. The history keeps every decision; the latest one per type applies.</summary>
public sealed record PatientConsent(ConsentType Type, bool Granted, ConsentChannel Channel, DateTime RecordedAtUtc, int RecordedBy);

/// <summary>A long-term condition (DIABETES, HYPERTENSION). Health data: BR-CRM-2.</summary>
public sealed record PatientCondition(string ConditionCode, string? Note);

#endregion

public sealed partial class Patient
{
    #region Customer state

    private readonly List<PatientCondition> _conditions = [];
    private readonly List<PatientConsent> _consents = [];

    public Gender Gender { get; private set; }
    public string? Address { get; private set; }
    public string? Notes { get; private set; }

    /// <summary>CRM-06: the most the customer may owe. Null means no credit account.</summary>
    public decimal? CreditLimit { get; private set; }

    /// <summary>CRM-08 / BR-CRM-3: personal fields were removed on the customer's request.</summary>
    public bool IsAnonymised { get; private set; }
    public DateTime? AnonymisedAtUtc { get; private set; }

    public IReadOnlyList<PatientCondition> Conditions => _conditions;

    /// <summary>The latest decision per consent type.</summary>
    public IReadOnlyList<PatientConsent> Consents => _consents;

    #endregion

    #region Profile (CRM-01)

    /// <summary>Changes the profile. Health data (allergies, conditions) is changed separately (BR-CRM-2).</summary>
    public void UpdateProfile(string fullName, string? mobile, Gender gender, DateOnly? birthDate, string? nationalId,
        string? address, string? notes, DateOnly today)
    {
        EnsureNotAnonymised();
        if (string.IsNullOrWhiteSpace(fullName)) throw new DomainException("The customer's name is required.");
        if (nationalId is { Length: > 0 } id && (id.Trim().Length != 14 || !id.Trim().All(char.IsAsciiDigit)))
            throw new DomainException("An Egyptian national ID has 14 digits.");
        if (birthDate > today) throw new DomainException("The birth date cannot be in the future.");
        if (!Enum.IsDefined(gender)) throw new DomainException("The gender is not valid.");

        FullName = fullName.Trim();
        Mobile = NormaliseMobile(mobile);
        Gender = gender;
        BirthDate = birthDate;
        NationalId = Clean(nationalId);
        Address = Clean(address);
        Notes = Clean(notes);
    }

    /// <summary>
    /// US-CRM-1: the cashier finds customers by mobile, so one format is stored: 11 digits starting
    /// with 01. "+20 100 123 4567", "00201001234567" and "0100-123-4567" become "01001234567".
    /// </summary>
    public static string? NormaliseMobile(string? mobile)
    {
        if (string.IsNullOrWhiteSpace(mobile)) return null;

        var digits = new string(mobile.Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("0020")) digits = "0" + digits[4..];
        else if (digits.StartsWith("20") && digits.Length == 12) digits = "0" + digits[2..];

        if (digits.Length != 11 || !digits.StartsWith("01"))
            throw new DomainException("An Egyptian mobile number has 11 digits and starts with 01.");
        return digits;
    }

    #endregion

    #region Health data (BR-CRM-2)

    /// <summary>Records a long-term condition once; codes are stored in upper case so segments can find them.</summary>
    public bool AddCondition(string conditionCode, string? note)
    {
        EnsureNotAnonymised();
        if (string.IsNullOrWhiteSpace(conditionCode)) throw new DomainException("The condition code is required.");
        var code = conditionCode.Trim().ToUpperInvariant();
        if (_conditions.Any(c => c.ConditionCode == code)) return false;

        _conditions.Add(new PatientCondition(code, Clean(note)));
        return true;
    }

    public bool RemoveCondition(string conditionCode) =>
        _conditions.RemoveAll(c => c.ConditionCode == conditionCode.Trim().ToUpperInvariant()) > 0;

    public void LoadConditions(IEnumerable<PatientCondition> conditions) => _conditions.AddRange(conditions);

    #endregion

    #region Consents (CRM-02, BR-CRM-1)

    /// <summary>Records a decision; returns it so the history can be appended. The same decision twice changes nothing.</summary>
    public PatientConsent? RecordConsent(ConsentType type, bool granted, ConsentChannel channel, int recordedBy, DateTime nowUtc)
    {
        if (!Enum.IsDefined(type) || !Enum.IsDefined(channel)) throw new DomainException("The consent type or channel is not valid.");
        if (granted) EnsureNotAnonymised();
        if (HasConsent(type) == granted && _consents.Any(c => c.Type == type)) return null;

        var consent = new PatientConsent(type, granted, channel, nowUtc, recordedBy);
        _consents.RemoveAll(c => c.Type == type);
        _consents.Add(consent);
        return consent;
    }

    /// <summary>Nothing is assumed: no decision recorded means no consent.</summary>
    public bool HasConsent(ConsentType type) => !IsAnonymised && _consents.Any(c => c.Type == type && c.Granted);

    /// <summary>Attaches the latest decision of each type, as read from the history.</summary>
    public void LoadConsents(IEnumerable<PatientConsent> latest) => _consents.AddRange(latest);

    #endregion

    #region Credit limit (CRM-06)

    public void SetCreditLimit(decimal? limit)
    {
        EnsureNotAnonymised();
        if (limit < 0) throw new DomainException("The credit limit cannot be negative.");
        CreditLimit = limit is null ? null : Money.Round(limit.Value);
    }

    #endregion

    #region Anonymisation (CRM-08, BR-CRM-3)

    /// <summary>
    /// Removes every personal field and the health data. The record stays, under a neutral name, so
    /// sales, prescriptions and the accounts still add up. Returns the consents it withdrew.
    /// </summary>
    public IReadOnlyList<PatientConsent> Anonymise(int byUserId, DateTime nowUtc)
    {
        if (IsAnonymised) throw new DomainException("This customer is already anonymised.");

        var withdrawn = Enum.GetValues<ConsentType>()
            .Where(HasConsent)
            .Select(t => new PatientConsent(t, false, ConsentChannel.InPerson, nowUtc, byUserId))
            .ToList();

        FullName = $"Anonymised customer {Id}";
        Mobile = NationalId = Address = Notes = null;
        BirthDate = null;
        Gender = Gender.Unspecified;
        CreditLimit = null;
        _allergies.Clear();
        _conditions.Clear();
        _consents.Clear();
        _consents.AddRange(withdrawn);
        IsAnonymised = true;
        AnonymisedAtUtc = nowUtc;
        return withdrawn;
    }

    private void EnsureNotAnonymised()
    {
        if (IsAnonymised) throw new DomainException("This customer was anonymised; their profile can no longer be changed.");
    }

    #endregion
}
