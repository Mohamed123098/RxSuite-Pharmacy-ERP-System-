using RxSuite.Domain.Forecasting;

namespace RxSuite.Application.Features.Forecasting;

// MODELS for BRD 8.15: what the repository reads for a run, what a run saves, and what the screens show
// (forecast view per item, reorder suggestions, ABC/XYZ analysis, dead and slow stock).

#region Read for a run

/// <summary>Units sold in a Saturday-to-Friday week, net of returns.</summary>
public sealed class WeeklySales
{
    public int ItemId { get; set; }
    public DateTime WeekStart { get; set; }
    public decimal Units { get; set; }
}

/// <summary>Everything about one item at the branch that a suggestion needs.</summary>
public sealed class ForecastItemContext
{
    public int ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;

    /// <summary>AI-02: the group whose seasons the item shares (ATC therapeutic group, else OTC/Rx).</summary>
    public string CategoryKey { get; set; } = string.Empty;
    public int UnitsPerBox { get; set; }
    public int OnHandUnits { get; set; }
    public int OnOrderUnits { get; set; }
    public decimal StockValue { get; set; }
    public int? MinStock { get; set; }
    public int? MaxStock { get; set; }

    /// <summary>Sales value of the last 52 weeks (ABC).</summary>
    public decimal SalesValue { get; set; }
    public DateTime? LastSoldAtUtc { get; set; }

    /// <summary>The preferred supplier of the item, else the last one it was received from.</summary>
    public int? SupplierId { get; set; }
    public int? LeadTimeDays { get; set; }
    public int? MinOrderBoxes { get; set; }
    public decimal? LastCostPerBox { get; set; }
}

public sealed class SuggestionDecisionRow
{
    public int ItemId { get; set; }
    public int SuggestedBoxes { get; set; }
    public int? FinalBoxes { get; set; }
    public SuggestionStatus Status { get; set; }
    public DateTime DecidedAtUtc { get; set; }
}

#endregion

#region Saved by a run

/// <param name="Basis">BR-AI-1: Forecast when the branch has the weeks of history, else MinMax.</param>
/// <param name="Wape">The branch's weighted error over the items forecast (AI-05).</param>
public sealed record ForecastRun(int TenantId, int BranchId, DateTime RunAtUtc, string ModelVersion, SuggestionBasis Basis, int WeeksOfHistory,
    int HorizonWeeks, int ItemsForecast, int Suggestions, double? Wape);

/// <summary>The analysis of one item at the branch (AI-04, AI-05); saved by a run and read by the screens.</summary>
public sealed class ItemStats
{
    public int ItemId { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public ForecastMethod? Method { get; set; }
    public int WeeksOfHistory { get; set; }
    public decimal AverageWeekly { get; set; }
    public decimal? Cv { get; set; }
    public decimal? Mape { get; set; }
    public decimal? Wape { get; set; }
    public AbcClass Abc { get; set; }
    public XyzClass Xyz { get; set; }
    public bool IsDead { get; set; }
    public bool IsSlow { get; set; }
    public decimal? DaysOfCover { get; set; }
    public int OnHandUnits { get; set; }
    public decimal StockValue { get; set; }
    public decimal SalesValue { get; set; }
    public DateTime? LastSoldAtUtc { get; set; }
}

#endregion

#region Screens

public sealed class ForecastRunRow
{
    public int Id { get; set; }
    public DateTime RunAtUtc { get; set; }
    public string ModelVersion { get; set; } = string.Empty;
    public SuggestionBasis Basis { get; set; }
    public int WeeksOfHistory { get; set; }
    public int HorizonWeeks { get; set; }
    public int ItemsForecast { get; set; }
    public int Suggestions { get; set; }
    public decimal? Wape { get; set; }
}

public sealed class ForecastWeekRow
{
    public DateTime WeekStart { get; set; }
    public decimal Quantity { get; set; }
    public decimal Low { get; set; }
    public decimal High { get; set; }
    public decimal SeasonalFactor { get; set; }
    public string Events { get; set; } = string.Empty;
}

public sealed record ActualWeek(DateOnly WeekStart, decimal Units);

/// <summary>The forecast view of an item: the past weeks, the forecast with its range, and the analysis.</summary>
public sealed record ItemForecastDto(int BranchId, int ItemId, string ItemName, ForecastRunRow? Run, ItemStats? Stats, IReadOnlyList<ActualWeek> History,
    IReadOnlyList<ForecastWeekRow> Forecast);

/// <summary>AC-AI-1: each suggestion with forecast demand, current stock, suggested quantity and reason.</summary>
public sealed record SuggestionDto(int Id, int ItemId, string ItemName, int? SupplierId, SuggestionBasis Basis, decimal ForecastUnits,
    decimal SafetyStockUnits, int OnHandUnits, int OnOrderUnits, int UnitsPerBox, int SuggestedBoxes, decimal UnitCost, decimal Value, string Reason,
    SuggestionStatus Status, int? FinalBoxes, string? DecisionNote, int? PurchaseOrderId, DateTime CreatedAtUtc)
{
    public static SuggestionDto From(ReorderSuggestion s, bool arabic) => new(s.Id, s.ItemId, s.ItemName, s.SupplierId, s.Basis, s.ForecastUnits,
        s.SafetyStockUnits, s.OnHandUnits, s.OnOrderUnits, s.UnitsPerBox, s.SuggestedBoxes, s.UnitCost, (s.FinalBoxes ?? s.SuggestedBoxes) * s.UnitCost,
        arabic ? s.ReasonAr : s.ReasonEn, s.Status, s.FinalBoxes, s.DecisionNote, s.PurchaseOrderId, s.CreatedAtUtc);
}

public sealed record SuggestionListDto(int BranchId, ForecastRunRow? Run, IReadOnlyList<SuggestionDto> Suggestions, decimal PendingValue);

public sealed record AbcXyzCell(AbcClass Abc, XyzClass Xyz, int Items, decimal SalesValue, decimal StockValue);

public sealed record StockAnalysisDto(int BranchId, ForecastRunRow? Run, IReadOnlyList<AbcXyzCell> Matrix, int DeadItems, decimal DeadStockValue,
    int SlowItems, decimal SlowStockValue, IReadOnlyList<ItemStats> Items);

#endregion
