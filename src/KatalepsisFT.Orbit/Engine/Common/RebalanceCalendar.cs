// Copied from Katalepsis Horizen.Ria/Engine/Common/RebalanceCalendar.cs at commit 9847e4f.
namespace KatalepsisFT.Orbit.Engine.Common;

/// <summary>
/// Calendar part of the rebalance policy. A period is due when the account has not rebalanced since the most recent
/// scheduled date on or before <c>asOf</c>:
/// daily = every UTC day; weekly = Monday; monthly = first trading day (Mon–Fri) of the month;
/// quarterly = first trading day of January, April, July and October.
/// Unknown calendar names are treated as monthly.
/// </summary>
public static class RebalanceCalendar
{
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";
    public const string Quarterly = "quarterly";

    public static bool IsDue(string? calendar, DateTime asOf, DateTime? lastRebalanceAt)
    {
        if (lastRebalanceAt is null || asOf == default)
        {
            return true;
        }

        return lastRebalanceAt.Value.Date < LastScheduledDate(calendar, asOf);
    }

    /// <summary>The most recent scheduled rebalance date on or before <paramref name="asOf"/> (a UTC date).</summary>
    public static DateTime LastScheduledDate(string? calendar, DateTime asOf)
    {
        DateTime day = asOf.Date;
        switch (Normalize(calendar))
        {
            case Daily:
                return day;
            case Weekly:
                int sinceMonday = ((int)day.DayOfWeek + 6) % 7;
                return day.AddDays(-sinceMonday);
            case Quarterly:
                DateTime quarter = new(day.Year, (day.Month - 1) / 3 * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc);
                DateTime quarterDate = FirstTradingDay(quarter);
                return day >= quarterDate ? quarterDate : FirstTradingDay(quarter.AddMonths(-3));
            default:
                DateTime month = new(day.Year, day.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                DateTime monthDate = FirstTradingDay(month);
                return day >= monthDate ? monthDate : FirstTradingDay(month.AddMonths(-1));
        }
    }

    public static string Normalize(string? calendar) =>
        (calendar ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            Daily => Daily,
            Weekly => Weekly,
            Quarterly => Quarterly,
            _ => Monthly,
        };

    private static DateTime FirstTradingDay(DateTime firstOfMonth)
    {
        DateTime day = firstOfMonth;
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            day = day.AddDays(1);
        }

        return day;
    }
}
