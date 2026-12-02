using RxSuite.Domain.Catalog;
using RxSuite.Domain.Common;

namespace RxSuite.Domain.Customers;

// BRD 8.11 CRM-04 "Loyalty": points per EGP spent (by category, some items excluded), points as a
// payment, expiry and tiers. Points live in "lots": each earning is a lot with its own expiry date,
// and redemptions use the oldest lots first, so expiry is exact.

#region Program settings

/// <summary>A tier such as Silver or Gold, reached by the points earned in the last 12 months.</summary>
public sealed record LoyaltyTier(string Name, int MinPointsPerYear, decimal EarnMultiplier);

/// <summary>One sale line as loyalty sees it: what the customer paid for which kind of item.</summary>
public sealed record LoyaltyLine(int ItemId, ItemCategory Category, decimal Amount);

/// <summary>
/// AGGREGATE ROOT. The tenant's points programme. Disabled until the owner sets it up.
/// </summary>
public sealed class LoyaltyProgram : TenantEntity<int>
{
    private readonly List<LoyaltyTier> _tiers = [];
    private readonly HashSet<int> _excludedItemIds = [];

    public bool IsEnabled { get; private set; }

    /// <summary>Points for each EGP the customer pays, before the category and tier multipliers.</summary>
    public decimal PointsPerEgp { get; private set; }
    public decimal PrescriptionMultiplier { get; private set; } = 1;
    public decimal OverTheCounterMultiplier { get; private set; } = 1;

    /// <summary>Controlled medicines earn nothing by default.</summary>
    public decimal ControlledMultiplier { get; private set; }

    /// <summary>What one point is worth when it is spent, in EGP.</summary>
    public decimal PointValue { get; private set; }
    public int MinRedeemPoints { get; private set; }

    /// <summary>Months a point lives after it is earned; 0 means points never expire.</summary>
    public int ExpiryMonths { get; private set; }

    public IReadOnlyList<LoyaltyTier> Tiers => _tiers;
    public IReadOnlySet<int> ExcludedItemIds => _excludedItemIds;

    private LoyaltyProgram() { }

    public static LoyaltyProgram Disabled(int tenantId) => new() { TenantId = tenantId };

    /// <summary>The owner's settings (loyalty settings screen).</summary>
    public void Configure(bool isEnabled, decimal pointsPerEgp, decimal prescriptionMultiplier, decimal overTheCounterMultiplier,
        decimal controlledMultiplier, decimal pointValue, int minRedeemPoints, int expiryMonths, IEnumerable<LoyaltyTier> tiers,
        IEnumerable<int> excludedItemIds)
    {
        if (pointsPerEgp < 0 || prescriptionMultiplier < 0 || overTheCounterMultiplier < 0 || controlledMultiplier < 0)
            throw new DomainException("Points and multipliers cannot be negative.");
        if (pointValue < 0 || minRedeemPoints < 0 || expiryMonths < 0)
            throw new DomainException("Point value, minimum and expiry cannot be negative.");
        if (isEnabled && (pointsPerEgp == 0 || pointValue == 0))
            throw new DomainException("An active programme needs points per EGP and a point value.");

        var tierList = tiers.ToList();
        if (tierList.Any(t => string.IsNullOrWhiteSpace(t.Name) || t.MinPointsPerYear <= 0 || t.EarnMultiplier < 1))
            throw new DomainException("A tier needs a name, a yearly threshold above 0 and a multiplier of at least 1.");
        if (tierList.GroupBy(t => t.MinPointsPerYear).Any(g => g.Count() > 1) || tierList.GroupBy(t => t.Name.Trim()).Any(g => g.Count() > 1))
            throw new DomainException("Each tier needs its own name and threshold.");

        IsEnabled = isEnabled;
        PointsPerEgp = pointsPerEgp;
        PrescriptionMultiplier = prescriptionMultiplier;
        OverTheCounterMultiplier = overTheCounterMultiplier;
        ControlledMultiplier = controlledMultiplier;
        PointValue = pointValue;
        MinRedeemPoints = minRedeemPoints;
        ExpiryMonths = expiryMonths;
        _tiers.Clear();
        _tiers.AddRange(tierList.Select(t => t with { Name = t.Name.Trim() }).OrderBy(t => t.MinPointsPerYear));
        _excludedItemIds.Clear();
        _excludedItemIds.UnionWith(excludedItemIds);
    }

    public void Load(IEnumerable<LoyaltyTier> tiers, IEnumerable<int> excludedItemIds)
    {
        _tiers.AddRange(tiers.OrderBy(t => t.MinPointsPerYear));
        _excludedItemIds.UnionWith(excludedItemIds);
    }

    /// <summary>The highest tier the yearly points reach, or none.</summary>
    public LoyaltyTier? TierFor(int pointsEarnedLastYear) => _tiers.LastOrDefault(t => pointsEarnedLastYear >= t.MinPointsPerYear);

    /// <summary>
    /// CRM-04: points for a receipt. Only the part the customer pays earns points: what the insurer
    /// pays and what is paid with points do not (paidShare is that fraction of the total).
    /// </summary>
    public int PointsFor(IEnumerable<LoyaltyLine> lines, decimal paidShare, LoyaltyTier? tier)
    {
        if (!IsEnabled || paidShare <= 0) return 0;

        var weighted = lines.Where(l => !_excludedItemIds.Contains(l.ItemId)).Sum(l => l.Amount * MultiplierFor(l.Category));
        var points = weighted * Math.Min(paidShare, 1) * PointsPerEgp * (tier?.EarnMultiplier ?? 1);
        return (int)Math.Floor(points);
    }

    public decimal ValueOf(int points) => Money.Round(points * PointValue);

    public DateOnly? ExpiryFor(DateOnly earnedOn) => ExpiryMonths == 0 ? null : earnedOn.AddMonths(ExpiryMonths);

    private decimal MultiplierFor(ItemCategory category) => category switch
    {
        ItemCategory.Controlled => ControlledMultiplier,
        ItemCategory.Prescription => PrescriptionMultiplier,
        _ => OverTheCounterMultiplier
    };
}

#endregion

#region Account

public enum LoyaltyEntryType : byte { Earn = 1, Redeem = 2, Expire = 3, ReturnReversal = 4, Adjustment = 5 }

/// <summary>Points still available from one earning, and when they expire.</summary>
public sealed class LoyaltyLot
{
    public long EntryId { get; private set; }
    public long? SaleId { get; private set; }
    public int RemainingPoints { get; private set; }
    public DateOnly? ExpiresOn { get; private set; }
    public bool Changed { get; private set; }

    private LoyaltyLot() { }

    internal static LoyaltyLot New(long? saleId, int points, DateOnly? expiresOn) =>
        new() { SaleId = saleId, RemainingPoints = points, ExpiresOn = expiresOn };

    internal int Take(int points)
    {
        var taken = Math.Min(points, RemainingPoints);
        RemainingPoints -= taken;
        Changed = Changed || taken > 0;
        return taken;
    }

    /// <summary>Called by the repository once a new lot has its entry Id.</summary>
    public void MarkSaved(long entryId) => EntryId = entryId;
}

/// <summary>Key data "Loyalty transaction": one change of the balance. Positive entries open a lot.</summary>
public sealed record LoyaltyEntry(LoyaltyEntryType Type, int Points, long? SaleId, long? SaleReturnId, DateOnly? ExpiresOn,
    string? Note, LoyaltyLot? Lot);

/// <summary>
/// AGGREGATE ROOT. A customer's points: the open lots, the balance and the points earned in the last
/// year (for the tier). Changes are collected as new entries and changed lots, saved together.
/// </summary>
public sealed class LoyaltyAccount
{
    private readonly List<LoyaltyLot> _lots = [];
    private readonly List<LoyaltyEntry> _newEntries = [];

    public int PatientId { get; private set; }
    public int PointsEarnedLastYear { get; private set; }
    public int Balance => _lots.Sum(l => l.RemainingPoints);
    public IReadOnlyList<LoyaltyLot> Lots => _lots;
    public IReadOnlyList<LoyaltyEntry> NewEntries => _newEntries;

    private LoyaltyAccount() { }

    public static LoyaltyAccount Load(int patientId, int pointsEarnedLastYear, IEnumerable<LoyaltyLot> openLots)
    {
        var account = new LoyaltyAccount { PatientId = patientId, PointsEarnedLastYear = pointsEarnedLastYear };
        account._lots.AddRange(openLots);
        return account;
    }

    public void Earn(int points, long saleId, DateOnly? expiresOn)
    {
        if (points <= 0) return;
        var lot = LoyaltyLot.New(saleId, points, expiresOn);
        _lots.Add(lot);
        _newEntries.Add(new LoyaltyEntry(LoyaltyEntryType.Earn, points, saleId, null, expiresOn, null, lot));
        PointsEarnedLastYear += points;
    }

    /// <summary>CRM-04: points as a payment. The oldest points (the first to expire) are used first.</summary>
    public void Redeem(int points, int minimum, long? saleId)
    {
        if (points <= 0) throw new DomainException("Enter the number of points to use.");
        if (points < minimum) throw new DomainException($"At least {minimum} points must be used at a time.");
        if (points > Balance) throw new DomainException($"The customer has only {Balance} points.");

        TakeOldestFirst(points, preferSaleId: null);
        _newEntries.Add(new LoyaltyEntry(LoyaltyEntryType.Redeem, -points, saleId, null, null, null, null));
    }

    /// <summary>
    /// A return takes back the points the returned part earned, starting with that sale's own lot.
    /// Points already spent cannot be taken back, so the reversal stops at the balance.
    /// </summary>
    public int ReverseForReturn(int points, long saleId, long saleReturnId)
    {
        var taken = TakeOldestFirst(Math.Min(points, Balance), preferSaleId: saleId);
        if (taken > 0) _newEntries.Add(new LoyaltyEntry(LoyaltyEntryType.ReturnReversal, -taken, saleId, saleReturnId, null, null, null));
        return taken;
    }

    /// <summary>A manual correction by the owner, with a reason.</summary>
    public void Adjust(int points, string reason, DateOnly? expiresOn)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("The reason for the adjustment is required.");
        if (points == 0) throw new DomainException("The adjustment cannot be zero.");
        if (points < 0 && -points > Balance) throw new DomainException($"The customer has only {Balance} points.");

        LoyaltyLot? lot = null;
        if (points > 0) _lots.Add(lot = LoyaltyLot.New(null, points, expiresOn));
        else TakeOldestFirst(-points, preferSaleId: null);
        _newEntries.Add(new LoyaltyEntry(LoyaltyEntryType.Adjustment, points, null, null, points > 0 ? expiresOn : null, reason.Trim(), lot));
    }

    private int TakeOldestFirst(int points, long? preferSaleId)
    {
        var order = _lots.Where(l => l.RemainingPoints > 0)
            .OrderByDescending(l => preferSaleId is not null && l.SaleId == preferSaleId)
            .ThenBy(l => l.ExpiresOn ?? DateOnly.MaxValue)
            .ThenBy(l => l.EntryId);

        var left = points;
        foreach (var lot in order)
        {
            left -= lot.Take(left);
            if (left == 0) break;
        }
        return points - left;
    }
}

#endregion
