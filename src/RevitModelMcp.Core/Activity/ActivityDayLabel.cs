using System.Globalization;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Activity;

/// <summary>Day group label of an activity row, from the local calendar dates of the entry and of now.</summary>
public static class ActivityDayLabel
{
    /// <summary>
    /// The culture of the interface language for dates and letter case. English uses the invariant culture,
    /// so the English pane looks the same on every Windows.
    /// </summary>
    public static CultureInfo Culture =>
        Loc.Language == "en" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(Loc.Language);

    /// <summary>The full local date and time for the tooltip of an activity row.</summary>
    public static string Moment(DateTime time) => time.ToString(Loc.Language == "en" ? "MMM d, yyyy HH:mm:ss" : "G", Culture);

    public static string For(DateTimeOffset entryTime, DateTimeOffset now) => For(entryTime, now, TimeZoneInfo.Local);

    /// <summary>
    /// "Today", "Yesterday", a weekday name within the last 6 days, then "Sep 21" in the current year or
    /// "Sep 21, 2025" in earlier years. An entry later than <paramref name="now"/> (clock skew) reads "Today".
    /// Other languages use the day and month format and the short date format of their culture.
    /// </summary>
    public static string For(DateTimeOffset entryTime, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (zone is null) throw new ArgumentNullException(nameof(zone));
        var entryDate = TimeZoneInfo.ConvertTime(entryTime, zone).Date;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        // Both are midnight dates with no offset, so the difference counts calendar days even across DST.
        var days = (today - entryDate).Days;
        if (days <= 0) return Loc.T("Today");
        if (days == 1) return Loc.T("Yesterday");
        if (days <= 6) return entryDate.ToString("dddd", Culture);
        var isThisYear = entryDate.Year == today.Year;
        if (Loc.Language == "en") return entryDate.ToString(isThisYear ? "MMM d" : "MMM d, yyyy", Culture);
        return entryDate.ToString(isThisYear ? "M" : "d", Culture);
    }
}
