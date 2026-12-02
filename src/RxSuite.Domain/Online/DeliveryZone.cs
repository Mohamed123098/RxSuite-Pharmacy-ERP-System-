using RxSuite.Domain.Common;

namespace RxSuite.Domain.Online;

// BRD 8.12 ONL-06 "Delivery zones with fees, minimum order and estimated time", key data "Delivery
// zone": branch, area list, fee, minimum order, ETA. A zone is a list of area names (districts,
// streets); drawing a polygon on a map is not built.

/// <summary>AGGREGATE ROOT. The areas one branch delivers to, and on what terms.</summary>
public sealed class DeliveryZone : TenantEntity<int>
{
    private readonly List<string> _areas = [];

    public int BranchId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public decimal Fee { get; private set; }
    public decimal MinOrder { get; private set; }
    public int EtaMinutes { get; private set; }
    public bool IsActive { get; private set; }

    /// <summary>Area names as typed by staff; matching ignores case and extra spaces.</summary>
    public IReadOnlyList<string> Areas => _areas;

    private DeliveryZone() { }

    public static DeliveryZone Create(int tenantId, int branchId, string name, IEnumerable<string> areas, decimal fee, decimal minOrder,
        int etaMinutes)
    {
        var zone = new DeliveryZone { TenantId = tenantId, BranchId = branchId, IsActive = true };
        zone.Update(name, areas, fee, minOrder, etaMinutes, true);
        return zone;
    }

    public void Update(string name, IEnumerable<string> areas, decimal fee, decimal minOrder, int etaMinutes, bool isActive)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("The zone needs a name.");
        if (fee < 0 || minOrder < 0) throw new DomainException("Fee and minimum order cannot be negative.");
        if (etaMinutes is <= 0 or > 24 * 60) throw new DomainException("The estimated time is between 1 minute and 24 hours.");

        var list = areas.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).DistinctBy(Normalise).ToList();
        if (list.Count == 0) throw new DomainException("A zone needs at least one area.");

        Name = name.Trim();
        Fee = Money.Round(fee);
        MinOrder = Money.Round(minOrder);
        EtaMinutes = etaMinutes;
        IsActive = isActive;
        _areas.Clear();
        _areas.AddRange(list);
    }

    public void LoadAreas(IEnumerable<string> areas) => _areas.AddRange(areas);

    public bool Covers(string? area) => IsActive && area is not null && _areas.Any(a => Normalise(a) == Normalise(area));

    /// <summary>"  Nasr   City " and "nasr city" are the same area.</summary>
    public static string Normalise(string area) => string.Join(' ', area.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>
/// DOMAIN SERVICE. ONL-05: an order goes to the branch that covers its area and has every item in
/// stock; among those, the quickest zone. When none has everything, the quickest covering zone.
/// </summary>
public static class OrderRouter
{
    public static DeliveryZone? Choose(IEnumerable<DeliveryZone> zones, string area, Func<int, bool> branchHasStock) =>
        zones.Where(z => z.Covers(area))
            .OrderByDescending(z => branchHasStock(z.BranchId))
            .ThenBy(z => z.EtaMinutes)
            .ThenBy(z => z.Fee)
            .FirstOrDefault();
}
