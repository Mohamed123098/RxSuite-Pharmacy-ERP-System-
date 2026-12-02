using RxSuite.Domain.Common;

namespace RxSuite.Domain.Forecasting;

// DOMAIN SERVICE for BRD 8.15 AI-01, AI-02, AI-05: weekly demand per item and branch for the next 4 to
// 12 weeks. Pure and deterministic (same history, same forecast), so it is tested without a database.
//
//  * Seasonality is learned per category (month of the year, Ramadan, the Eids, public holidays) from all
//    the items of that category in the branch, and shrunk toward "no effect" while there is little data.
//  * Each item's history is divided by its season, then a damped-trend exponential smoothing model (or
//    Croston's method when most weeks have no sale) gives the underlying weekly demand.
//  * The forecast multiplies it back by the season of each future week; the range comes from the
//    one-week-ahead errors of the last weeks, which also give MAPE and WAPE (AI-05).

#region Models

public enum ForecastMethod : byte
{
    /// <summary>Damped-trend exponential smoothing on de-seasonalised weekly demand.</summary>
    Smoothing = 1,
    /// <summary>Croston (SBA) for items sold in few weeks.</summary>
    Intermittent = 2,
    /// <summary>Fewer than the minimum weeks for the item: its average with the category's season (AI-02).</summary>
    CategoryPattern = 3
}

/// <summary>A category's seasonal pattern: index per month (1-12) and lift per calendar event; 1 = no effect.</summary>
public sealed record SeasonalProfile(IReadOnlyDictionary<int, double> MonthIndex, IReadOnlyDictionary<CalendarEvent, double> EventLift)
{
    public static readonly SeasonalProfile None = new(new Dictionary<int, double>(), new Dictionary<CalendarEvent, double>());

    public double FactorFor(DateOnly weekStart, IReadOnlyList<CalendarEvent> events)
    {
        var factor = MonthIndex.GetValueOrDefault(ForecastWeek.Middle(weekStart).Month, 1.0);
        foreach (var e in events) factor *= EventLift.GetValueOrDefault(e, 1.0);
        return Math.Clamp(factor, 0.3, 3.0);
    }
}

public sealed record WeekForecast(DateOnly WeekStart, double Quantity, double Low, double High, double SeasonalFactor,
    IReadOnlyList<CalendarEvent> Events);

/// <param name="WeeklyStdDev">Spread of the one-week-ahead errors (units), for the range and the safety stock.</param>
/// <param name="Mape">Mean absolute percentage error of the last weeks' one-week-ahead forecasts (weeks with sales).</param>
/// <param name="Wape">Weighted absolute percentage error over the same weeks (robust when sales are small).</param>
public sealed record ItemForecast(int ItemId, ForecastMethod Method, IReadOnlyList<WeekForecast> Weeks, double Level, double TrendPerWeek,
    double WeeklyStdDev, double? Mape, double? Wape, int WeeksOfHistory)
{
    /// <summary>Expected demand over the next <paramref name="days"/> days, counting a part week pro rata.</summary>
    public double DemandOver(int days)
    {
        double total = 0;
        var left = (double)days;
        foreach (var w in Weeks)
        {
            if (left <= 0) break;
            total += w.Quantity * Math.Min(1.0, left / 7.0);
            left -= 7;
        }
        if (left > 0 && Weeks.Count > 0) total += Weeks[^1].Quantity * left / 7.0;
        return total;
    }
}

public sealed record ForecastOptions(int HorizonWeeks = 12, int MinHistoryWeeks = 8, double Alpha = 0.3, double Beta = 0.1, double Phi = 0.9,
    double CrostonAlpha = 0.1, double IntermittentShare = 0.4, int BacktestWeeks = 12, double RangeZ = 1.28);

#endregion

#region Forecaster

public static class DemandForecaster
{
    public const string ModelVersion = "rx-forecast-1.0";

    #region Seasonal profile (per category)

    /// <summary>
    /// Learns month indices and event lifts from the category's weekly totals, then shrinks each toward 1 by
    /// how many weeks support it. A month is compared with the year around it (a centred 52-week average,
    /// shorter at the ends), so a two-month winter season stands out; an event is compared with the
    /// 13 weeks around it, so Ramadan is measured against its own season.
    /// </summary>
    public static SeasonalProfile LearnProfile(IReadOnlyList<double> categoryTotals, DateOnly firstWeek)
    {
        var n = categoryTotals.Count;
        if (n < 26) return SeasonalProfile.None;   // half a year at least before seasons mean anything

        var byMonth = new Dictionary<int, List<double>>();
        var byEvent = new Dictionary<CalendarEvent, List<double>>();
        for (var t = 0; t < n; t++)
        {
            var week = firstWeek.AddDays(7 * t);
            var events = EgyptCalendar.EventsIn(week);

            var from = Math.Max(0, t - 26);
            var year = categoryTotals.Skip(from).Take(Math.Min(n, t + 26) - from).Average();
            if (events.Count == 0 && year > 0) Add(byMonth, ForecastWeek.Middle(week).Month, categoryTotals[t] / year);

            if (t < 6 || t >= n - 6) continue;
            var around = categoryTotals.Skip(t - 6).Take(13).Average();
            if (around > 0) foreach (var e in events) Add(byEvent, e, categoryTotals[t] / around);
        }

        // A month is only seen once a year: ~4 weeks per year of history. Events are rarer still.
        var months = n >= 52
            ? byMonth.ToDictionary(kv => kv.Key, kv => Shrink(kv.Value, 4))
            : new Dictionary<int, double>();
        var lifts = byEvent.ToDictionary(kv => kv.Key, kv => Shrink(kv.Value, 2));
        return new SeasonalProfile(months, lifts);

        static void Add<TKey>(Dictionary<TKey, List<double>> map, TKey key, double v) where TKey : notnull
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(v);
        }

        static double Shrink(List<double> values, double k) =>
            Math.Clamp(1 + (Median(values) - 1) * values.Count / (values.Count + k), 0.5, 2.0);
    }

    #endregion

    #region Item forecast

    /// <param name="history">Units sold per week, oldest first, from the item's first week with a sale to the last complete week.</param>
    /// <param name="firstWeek">The Saturday of history[0].</param>
    public static ItemForecast? Forecast(int itemId, IReadOnlyList<double> history, DateOnly firstWeek, SeasonalProfile profile, ForecastOptions o)
    {
        if (history.Count == 0 || history.All(h => h <= 0)) return null;
        if (o.HorizonWeeks is < 1 or > 52) throw new DomainException("Forecast 1 to 52 weeks ahead.");

        var seasons = Enumerable.Range(0, history.Count)
            .Select(t => profile.FactorFor(firstWeek.AddDays(7 * t), EgyptCalendar.EventsIn(firstWeek.AddDays(7 * t)))).ToArray();
        var adjusted = history.Select((y, t) => Math.Max(0, y) / seasons[t]).ToArray();

        ForecastMethod method;
        double level, trend;
        var oneStep = new double[history.Count];   // de-seasonalised one-week-ahead forecast made before week t

        if (history.Count < o.MinHistoryWeeks)
        {
            method = ForecastMethod.CategoryPattern;
            level = adjusted.Average();
            trend = 0;
            for (var t = 0; t < history.Count; t++) oneStep[t] = t == 0 ? adjusted[0] : adjusted.Take(t).Average();
        }
        else if (adjusted.Count(v => v <= 0) >= o.IntermittentShare * adjusted.Length)
        {
            method = ForecastMethod.Intermittent;
            (level, oneStep) = Croston(adjusted, o.CrostonAlpha);
            trend = 0;
        }
        else
        {
            method = ForecastMethod.Smoothing;
            (level, trend, oneStep) = Holt(adjusted, o.Alpha, history.Count >= 16 ? o.Beta : 0, o.Phi);
        }

        // Accuracy (AI-05) and spread from the last weeks' one-week-ahead forecasts, in real units.
        var from = Math.Max(Math.Min(4, history.Count - 1), history.Count - o.BacktestWeeks);
        var errors = new List<(double Actual, double Forecast)>();
        for (var t = from; t < history.Count; t++) errors.Add((history[t], oneStep[t] * seasons[t]));
        var sd = errors.Count >= 2 ? Math.Sqrt(errors.Average(e => Math.Pow(e.Actual - e.Forecast, 2))) : Math.Max(1, level) * 0.5;
        var withSales = errors.Where(e => e.Actual > 0).ToList();
        double? mape = withSales.Count >= 3 ? Math.Round(100 * withSales.Average(e => Math.Abs(e.Actual - e.Forecast) / e.Actual), 1) : null;
        double? wape = errors.Sum(e => e.Actual) > 0 && errors.Count >= 3
            ? Math.Round(100 * errors.Sum(e => Math.Abs(e.Actual - e.Forecast)) / errors.Sum(e => e.Actual), 1)
            : null;

        var lastWeek = firstWeek.AddDays(7 * (history.Count - 1));
        var weeks = new List<WeekForecast>();
        double damp = 0;
        for (var h = 1; h <= o.HorizonWeeks; h++)
        {
            damp += Math.Pow(o.Phi, h);
            var week = lastWeek.AddDays(7 * h);
            var events = EgyptCalendar.EventsIn(week);
            var season = profile.FactorFor(week, events);
            var q = Math.Max(0, (level + trend * damp) * season);
            var spread = o.RangeZ * sd * season * Math.Sqrt(1 + 0.1 * (h - 1));
            weeks.Add(new WeekForecast(week, Math.Round(q, 2), Math.Round(Math.Max(0, q - spread), 2), Math.Round(q + spread, 2), Math.Round(season, 3),
                events));
        }

        return new ItemForecast(itemId, method, weeks, Math.Round(level, 3), Math.Round(trend, 3), Math.Round(sd, 3), mape, wape, history.Count);
    }

    /// <summary>Holt's linear trend with damping; returns the final level and trend and each week's one-step-ahead forecast.</summary>
    private static (double Level, double Trend, double[] OneStep) Holt(double[] y, double alpha, double beta, double phi)
    {
        var oneStep = new double[y.Length];
        var level = y.Take(Math.Min(4, y.Length)).Average();
        var trend = 0.0;
        for (var t = 0; t < y.Length; t++)
        {
            oneStep[t] = Math.Max(0, level + phi * trend);
            var previous = level;
            level = alpha * y[t] + (1 - alpha) * (level + phi * trend);
            trend = beta * (level - previous) + (1 - beta) * phi * trend;
        }
        return (Math.Max(0, level), trend, oneStep);
    }

    /// <summary>Croston's method with the Syntetos-Boylan correction: demand size over interval between sales.</summary>
    private static (double Rate, double[] OneStep) Croston(double[] y, double alpha)
    {
        var oneStep = new double[y.Length];
        var firstSale = Array.FindIndex(y, v => v > 0);

        // Start from the history's own averages: the mean size of a sale and the mean gap between sales.
        var sales = Enumerable.Range(0, y.Length).Where(t => y[t] > 0).ToList();
        var gaps = sales.Zip(sales.Skip(1), (a, b) => (double)(b - a)).ToList();
        double size = sales.Average(t => y[t]), interval = gaps.Count > 0 ? gaps.Average() : y.Length, sinceLast = 0;
        for (var t = 0; t < y.Length; t++)
        {
            oneStep[t] = (1 - alpha / 2) * size / interval;
            sinceLast++;
            if (y[t] > 0 && t > firstSale)
            {
                size = alpha * y[t] + (1 - alpha) * size;
                interval = alpha * sinceLast + (1 - alpha) * interval;
                sinceLast = 0;
            }
            else if (t == firstSale) sinceLast = 0;
        }
        return ((1 - alpha / 2) * size / interval, oneStep);
    }

    #endregion

    internal static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}

#endregion
