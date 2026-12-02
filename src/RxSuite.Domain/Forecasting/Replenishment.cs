using System.Globalization;
using RxSuite.Domain.Common;

namespace RxSuite.Domain.Forecasting;

// DOMAIN for BRD 8.15 AI-03, AI-04, AI-06: ABC/XYZ classes, dead and slow stock, and reorder suggestions
// that say why, which a user accepts, edits or rejects (BR-AI-2: nothing is ordered automatically).

#region Classification (AI-04)

public enum AbcClass : byte { A = 1, B = 2, C = 3 }

public enum XyzClass : byte { X = 1, Y = 2, Z = 3 }

public static class StockClassifier
{
    /// <summary>ABC by sales value: the items making the first 80% of value are A, the next 15% B, the rest C.</summary>
    public static IReadOnlyDictionary<int, AbcClass> Abc(IEnumerable<(int ItemId, decimal Value)> items)
    {
        var list = items.OrderByDescending(i => i.Value).ThenBy(i => i.ItemId).ToList();
        var total = list.Sum(i => Math.Max(0, i.Value));
        var result = new Dictionary<int, AbcClass>();
        decimal before = 0;
        foreach (var (id, value) in list)
        {
            // An item belongs to the band where its value starts, so the top seller is always A.
            var share = total == 0 ? 1 : before / total;
            result[id] = value <= 0 ? AbcClass.C : share < 0.80m ? AbcClass.A : share < 0.95m ? AbcClass.B : AbcClass.C;
            before += Math.Max(0, value);
        }
        return result;
    }

    /// <summary>XYZ by the coefficient of variation of weekly demand: X steady (≤ 0.5), Y variable (≤ 1.0), Z erratic.</summary>
    public static (XyzClass Class, double? Cv) Xyz(IReadOnlyList<double> weeklyDemand)
    {
        if (weeklyDemand.Count < 4) return (XyzClass.Z, null);
        var mean = weeklyDemand.Average();
        if (mean <= 0) return (XyzClass.Z, null);
        var cv = Math.Sqrt(weeklyDemand.Average(v => Math.Pow(v - mean, 2))) / mean;
        return (cv <= 0.5 ? XyzClass.X : cv <= 1.0 ? XyzClass.Y : XyzClass.Z, Math.Round(cv, 3));
    }

    /// <summary>Dead: stock and no sale for the given days. Slow: more stock than the given days of demand.</summary>
    public static (bool Dead, bool Slow, double? DaysOfCover) Movement(int onHandUnits, DateTime? lastSoldUtc, double averageWeeklyDemand,
        DateTime nowUtc, int deadDays, int slowCoverDays)
    {
        if (onHandUnits <= 0) return (false, false, null);
        var dead = lastSoldUtc is null || (nowUtc - lastSoldUtc.Value).TotalDays > deadDays;
        double? cover = averageWeeklyDemand > 0 ? Math.Round(onHandUnits / (averageWeeklyDemand / 7), 1) : null;
        return (dead, !dead && (cover is null || cover > slowCoverDays), cover);
    }
}

#endregion

#region Reorder planning (AI-03, BR-AI-1)

public enum SuggestionBasis : byte
{
    /// <summary>Forecast for lead time and review period + safety stock − on hand − on order.</summary>
    Forecast = 1,
    /// <summary>BR-AI-1: under 8 weeks of branch history, the item's min/max levels.</summary>
    MinMax = 2
}

/// <param name="UnitsPerBox">Smallest units in a box; suggestions are whole boxes.</param>
/// <param name="MinStock">Branch minimum (units), else the item's reorder level.</param>
/// <param name="FeedbackBias">AI-06: how the users' decisions scaled recent suggestions (1 = as suggested).</param>
public sealed record ReorderInput(int ItemId, string ItemName, int UnitsPerBox, int OnHandUnits, int OnOrderUnits, int? MinStock, int? MaxStock,
    int LeadTimeDays, int ReviewDays, int MinOrderBoxes, ItemForecast? Forecast, double FeedbackBias = 1, int FeedbackCount = 0);

public sealed record ReorderPlan(int ItemId, SuggestionBasis Basis, double ForecastUnits, double SafetyStockUnits, int NeedUnits, int SuggestedBoxes,
    string ReasonEn, string ReasonAr);

public static class ReorderPlanner
{
    private static readonly CultureInfo Ar = CultureInfo.GetCultureInfo("ar-EG");

    /// <summary>The suggestion for one item, or nothing when the stock covers the period.</summary>
    /// <param name="serviceZ">Safety factor for the service level (1.65 ≈ 95%).</param>
    public static ReorderPlan? Plan(ReorderInput i, double serviceZ, bool branchHasHistory)
    {
        if (i.UnitsPerBox < 1) throw new DomainException("An item has at least one unit per box.");
        var position = i.OnHandUnits + i.OnOrderUnits;

        if (branchHasHistory && i.Forecast is { } f && f.Weeks.Count > 0)
        {
            var days = i.LeadTimeDays + i.ReviewDays;
            var bias = Math.Clamp(i.FeedbackBias, 0.5, 1.5);
            var demand = f.DemandOver(days) * bias;
            var safety = serviceZ * f.WeeklyStdDev * Math.Sqrt(Math.Max(1, i.LeadTimeDays) / 7.0);
            var need = (int)Math.Ceiling(demand + safety - position);
            if (need <= 0) return null;
            var boxes = Math.Max(i.MinOrderBoxes, (int)Math.Ceiling(need / (double)i.UnitsPerBox));

            var season = f.Weeks.Take(Math.Max(1, (int)Math.Ceiling(days / 7.0))).ToList();
            var factor = season.Average(w => w.SeasonalFactor);
            var events = season.SelectMany(w => w.Events).Distinct().ToList();

            var en = $"Forecast {demand:0} units over the next {days} days (lead time {i.LeadTimeDays} + review {i.ReviewDays})";
            var ar = $"المتوقع {demand.ToString("0", Ar)} وحدة خلال {days} يوم (مدة التوريد {i.LeadTimeDays} + المراجعة {i.ReviewDays})";
            if (Math.Abs(factor - 1) >= 0.05)
            {
                en += $"; season ×{factor:0.00}";
                ar += $"؛ أثر الموسم ×{factor.ToString("0.00", CultureInfo.InvariantCulture)}";
            }
            if (events.Count > 0)
            {
                en += $" ({string.Join(", ", events.Select(EventEn))})";
                ar += $" ({string.Join("، ", events.Select(EventAr))})";
            }
            if (Math.Abs(bias - 1) >= 0.05)
            {
                en += $"; adjusted ×{bias:0.00} from your last {i.FeedbackCount} decisions";
                ar += $"؛ معدّل ×{bias.ToString("0.00", CultureInfo.InvariantCulture)} حسب آخر {i.FeedbackCount} قرارات لكم";
            }
            en += $"; safety stock {safety:0}; on hand {i.OnHandUnits}, on order {i.OnOrderUnits} → need {need} units = {Boxes(boxes, i, false)}.";
            ar += $"؛ مخزون أمان {safety.ToString("0", Ar)}؛ الرصيد {i.OnHandUnits} وتحت الطلب {i.OnOrderUnits} ← نحتاج {need} وحدة = {Boxes(boxes, i, true)}.";
            return new ReorderPlan(i.ItemId, SuggestionBasis.Forecast, Math.Round(demand, 2), Math.Round(safety, 2), need, boxes, en, ar);
        }

        // BR-AI-1: not enough history, so the min/max levels decide.
        if (i.MinStock is not { } min || min <= 0 || position > min) return null;
        var max = i.MaxStock is { } m && m > min ? m : 2 * min;
        var short_ = max - position;
        var orderBoxes = Math.Max(i.MinOrderBoxes, (int)Math.Ceiling(short_ / (double)i.UnitsPerBox));
        return new ReorderPlan(i.ItemId, SuggestionBasis.MinMax, 0, 0, short_, orderBoxes,
            $"Under 8 weeks of sales history: stock {position} (on hand {i.OnHandUnits} + on order {i.OnOrderUnits}) is at or below the minimum {min}; " +
            $"order up to the maximum {max} = {Boxes(orderBoxes, i, false)}.",
            $"سجل المبيعات أقل من 8 أسابيع: الرصيد {position} (الموجود {i.OnHandUnits} + تحت الطلب {i.OnOrderUnits}) وصل للحد الأدنى {min}؛ " +
            $"نطلب حتى الحد الأقصى {max} = {Boxes(orderBoxes, i, true)}.");
    }

    private static string Boxes(int boxes, ReorderInput i, bool arabic)
    {
        var text = arabic ? $"{boxes} علبة ({i.UnitsPerBox} وحدة في العلبة)" : $"{boxes} box(es) of {i.UnitsPerBox}";
        if (i.MinOrderBoxes > 1 && boxes == i.MinOrderBoxes) text += arabic ? $"، الحد الأدنى للمورد {i.MinOrderBoxes}" : $", the supplier's minimum";
        return text;
    }

    private static string EventEn(CalendarEvent e) => e switch
    {
        CalendarEvent.Ramadan => "Ramadan", CalendarEvent.EidAlFitr => "Eid al-Fitr", CalendarEvent.EidAlAdha => "Eid al-Adha", _ => "public holiday"
    };

    private static string EventAr(CalendarEvent e) => e switch
    {
        CalendarEvent.Ramadan => "رمضان", CalendarEvent.EidAlFitr => "عيد الفطر", CalendarEvent.EidAlAdha => "عيد الأضحى", _ => "إجازة رسمية"
    };
}

#endregion

#region Aggregate: ReorderSuggestion (AI-03, AI-06, BR-AI-2)

public enum SuggestionStatus : byte { Pending = 1, Accepted = 2, Edited = 3, Rejected = 4, Ordered = 5, Expired = 6 }

/// <summary>AGGREGATE ROOT. One suggested purchase; a user decides it, and the decision feeds later suggestions.</summary>
public sealed class ReorderSuggestion : TenantEntity<int>
{
    public int BranchId { get; private set; }
    public int ItemId { get; private set; }
    public string ItemName { get; private set; } = string.Empty;
    public int? SupplierId { get; private set; }
    public SuggestionBasis Basis { get; private set; }
    public decimal ForecastUnits { get; private set; }
    public decimal SafetyStockUnits { get; private set; }
    public int OnHandUnits { get; private set; }
    public int OnOrderUnits { get; private set; }
    public int UnitsPerBox { get; private set; }
    public int SuggestedBoxes { get; private set; }

    /// <summary>Last cost of a box from this item's receipts, for the purchase order.</summary>
    public decimal UnitCost { get; private set; }
    public string ReasonEn { get; private set; } = string.Empty;
    public string ReasonAr { get; private set; } = string.Empty;
    public string ModelVersion { get; private set; } = string.Empty;
    public SuggestionStatus Status { get; private set; }
    public int? FinalBoxes { get; private set; }
    public int? DecidedBy { get; private set; }
    public DateTime? DecidedAtUtc { get; private set; }
    public string? DecisionNote { get; private set; }
    public int? PurchaseOrderId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }

    private ReorderSuggestion() { }

    public static ReorderSuggestion Create(int tenantId, int branchId, string itemName, int? supplierId, ReorderPlan plan, ReorderInput input,
        decimal unitCost, DateTime nowUtc) => new()
    {
        TenantId = tenantId, BranchId = branchId, ItemId = plan.ItemId, ItemName = itemName, SupplierId = supplierId, Basis = plan.Basis,
        ForecastUnits = (decimal)plan.ForecastUnits, SafetyStockUnits = (decimal)plan.SafetyStockUnits, OnHandUnits = input.OnHandUnits,
        OnOrderUnits = input.OnOrderUnits, UnitsPerBox = input.UnitsPerBox, SuggestedBoxes = plan.SuggestedBoxes, UnitCost = unitCost,
        ReasonEn = plan.ReasonEn, ReasonAr = plan.ReasonAr, ModelVersion = DemandForecaster.ModelVersion, Status = SuggestionStatus.Pending,
        CreatedAtUtc = nowUtc
    };

    public bool IsPending => Status == SuggestionStatus.Pending;
    public bool IsApproved => Status is SuggestionStatus.Accepted or SuggestionStatus.Edited;

    public void Accept(int userId, DateTime nowUtc) => Decide(SuggestionStatus.Accepted, SuggestedBoxes, userId, null, nowUtc);

    public void Edit(int boxes, int userId, string? note, DateTime nowUtc)
    {
        if (boxes < 1) throw new DomainException("Order at least one box, or reject the suggestion.");
        Decide(boxes == SuggestedBoxes ? SuggestionStatus.Accepted : SuggestionStatus.Edited, boxes, userId, note, nowUtc);
    }

    public void Reject(int userId, string? note, DateTime nowUtc) => Decide(SuggestionStatus.Rejected, 0, userId, note, nowUtc);

    /// <summary>A newer run replaces suggestions nobody decided.</summary>
    public void Expire()
    {
        if (IsPending) Status = SuggestionStatus.Expired;
    }

    public void MarkOrdered(int purchaseOrderId)
    {
        if (!IsApproved) throw new DomainException($"Only an accepted suggestion goes on an order ({ItemName} is {Status}).");
        if (SupplierId is null) throw new DomainException($"Choose the supplier of {ItemName} first.");
        PurchaseOrderId = purchaseOrderId;
        Status = SuggestionStatus.Ordered;
    }

    public void ChangeSupplier(int supplierId, decimal unitCost)
    {
        if (Status is SuggestionStatus.Ordered or SuggestionStatus.Expired or SuggestionStatus.Rejected)
            throw new DomainException("This suggestion is closed.");
        SupplierId = supplierId;
        if (unitCost > 0) UnitCost = unitCost;
    }

    /// <summary>AI-06: what the user did with the suggestion, as a ratio (1 accepted, 0 rejected, edits in between or above).</summary>
    public double? FeedbackRatio => Status switch
    {
        SuggestionStatus.Accepted or SuggestionStatus.Edited or SuggestionStatus.Ordered when SuggestedBoxes > 0 => (double)FinalBoxes!.Value / SuggestedBoxes,
        SuggestionStatus.Rejected => 0,
        _ => null
    };

    private void Decide(SuggestionStatus status, int boxes, int userId, string? note, DateTime nowUtc)
    {
        if (!IsPending) throw new DomainException($"The suggestion for {ItemName} was already {Status.ToString().ToLowerInvariant()}.");
        Status = status;
        FinalBoxes = boxes;
        DecidedBy = userId;
        DecidedAtUtc = nowUtc;
        DecisionNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }

    /// <summary>
    /// AI-06: the bias for the next suggestion from the item's recent decisions: the median ratio of the last
    /// six, once there are three, kept between 0.5 and 1.5 so one decision never swings it far.
    /// </summary>
    public static (double Bias, int Count) BiasFrom(IReadOnlyList<double> recentRatios)
    {
        var last = recentRatios.TakeLast(6).ToList();
        return last.Count < 3 ? (1, last.Count) : (Math.Clamp(DemandForecaster.Median(last), 0.5, 1.5), last.Count);
    }
}

#endregion
