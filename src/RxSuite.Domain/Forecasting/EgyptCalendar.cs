using System.Globalization;

namespace RxSuite.Domain.Forecasting;

// The calendar demand follows in Egypt (AI-01): the business week runs Saturday to Friday, Ramadan and
// the two Eids move eleven days a year with the Hijri calendar, and public holidays close or slow shops.

#region Weeks

/// <summary>Forecast weeks start on Saturday, the first working day of the Egyptian week.</summary>
public static class ForecastWeek
{
    public static DateOnly StartOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 1) % 7));

    /// <summary>The middle of the week (Tuesday), used to pick the week's month.</summary>
    public static DateOnly Middle(DateOnly weekStart) => weekStart.AddDays(3);
}

#endregion

#region Events

public enum CalendarEvent : byte { Ramadan = 1, EidAlFitr = 2, EidAlAdha = 3, PublicHoliday = 4 }

/// <summary>
/// Ramadan and the Eids from the Umm al-Qura calendar (the date in Egypt follows the moon sighting and
/// can differ by a day, which a weekly forecast does not feel), and Egypt's public holidays.
/// </summary>
public static class EgyptCalendar
{
    private static readonly UmAlQuraCalendar Hijri = new();

    /// <summary>Fixed Gregorian holidays: Coptic Christmas, 25 January, Sinai, Labour Day, 30 June, Revolution Day, Armed Forces Day.</summary>
    private static readonly (int Month, int Day)[] Fixed = [(1, 7), (1, 25), (4, 25), (5, 1), (6, 30), (7, 23), (10, 6)];

    /// <summary>The events that fall on any day of a week (Saturday to Friday).</summary>
    public static IReadOnlyList<CalendarEvent> EventsIn(DateOnly weekStart)
    {
        var events = new SortedSet<CalendarEvent>();
        for (var i = 0; i < 7; i++)
        {
            var day = weekStart.AddDays(i);
            if (HijriEvent(day) is { } e) events.Add(e);
            if (IsPublicHoliday(day)) events.Add(CalendarEvent.PublicHoliday);
        }
        return events.ToList();
    }

    public static CalendarEvent? HijriEvent(DateOnly day)
    {
        var date = day.ToDateTime(TimeOnly.MinValue);
        if (date < Hijri.MinSupportedDateTime || date > Hijri.MaxSupportedDateTime) return null;
        var (month, dayOfMonth) = (Hijri.GetMonth(date), Hijri.GetDayOfMonth(date));
        return month switch
        {
            9 => CalendarEvent.Ramadan,
            10 when dayOfMonth <= 3 => CalendarEvent.EidAlFitr,
            12 when dayOfMonth is >= 10 and <= 13 => CalendarEvent.EidAlAdha,
            _ => null
        };
    }

    public static bool IsPublicHoliday(DateOnly day)
    {
        if (Fixed.Any(f => f.Month == day.Month && f.Day == day.Day)) return true;
        var shamElNessim = OrthodoxEaster(day.Year).AddDays(1);   // the Monday after Coptic Easter
        return day == shamElNessim;
    }

    /// <summary>Coptic (Orthodox) Easter Sunday: the Julian computus, moved to the Gregorian calendar.</summary>
    public static DateOnly OrthodoxEaster(int year)
    {
        var a = year % 4;
        var b = year % 7;
        var c = year % 19;
        var d = (19 * c + 15) % 30;
        var e = (2 * a + 4 * b - d + 34) % 7;
        var month = (d + e + 114) / 31;
        var dayOfMonth = (d + e + 114) % 31 + 1;
        return new DateOnly(year, month, dayOfMonth).AddDays(13);   // Julian to Gregorian (1900-2099)
    }
}

#endregion
