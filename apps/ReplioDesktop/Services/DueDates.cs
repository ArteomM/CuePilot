using System.Globalization;
using System.Text.RegularExpressions;

namespace ReplioDesktop.Services;

/// <summary>
/// A task's «Срок» as the summary wrote it («до 15 декабря», «12.12», «в пятницу», «к концу недели») read as a date, so
/// the report can say what is overdue. What it cannot read stays text: such a task is never called overdue.
/// </summary>
public static class DueDates
{
    private static readonly string[] MonthStems =
    [
        "январ", "феврал", "март", "апрел", "ма", "июн", "июл", "август", "сентябр", "октябр", "ноябр", "декабр"
    ];

    private static readonly string[] EnglishMonths =
    [
        "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"
    ];

    private static readonly (string Stem, DayOfWeek Day)[] Weekdays =
    [
        ("понедельник", DayOfWeek.Monday), ("вторник", DayOfWeek.Tuesday), ("сред", DayOfWeek.Wednesday),
        ("четверг", DayOfWeek.Thursday), ("пятниц", DayOfWeek.Friday), ("суббот", DayOfWeek.Saturday),
        ("воскресень", DayOfWeek.Sunday), ("monday", DayOfWeek.Monday), ("tuesday", DayOfWeek.Tuesday),
        ("wednesday", DayOfWeek.Wednesday), ("thursday", DayOfWeek.Thursday), ("friday", DayOfWeek.Friday),
        ("saturday", DayOfWeek.Saturday), ("sunday", DayOfWeek.Sunday)
    ];

    private static readonly Regex Numeric = new(@"(?<!\d)(\d{1,2})[./](\d{1,2})(?:[./](\d{2,4}))?(?!\d)", RegexOptions.Compiled);
    private static readonly Regex Iso = new(@"(?<!\d)(\d{4})-(\d{2})-(\d{2})(?!\d)", RegexOptions.Compiled);
    private static readonly Regex DayMonth = new(@"(?<!\d)(\d{1,2})(?:-?го)?\s+([а-яёa-z]{3,})\.?(?:\s+(\d{4}))?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex In = new(@"(?:через|in)\s+(?:(\d{1,2})\s+)?(дн[еяй]|день|недел[юиь]|месяц[а]?|days?|weeks?|months?)", RegexOptions.Compiled);
    private static readonly Regex MonthDay = new(@"\b([a-z]{3,})\.?\s+(\d{1,2})(?:st|nd|rd|th)?\b(?:,?\s+(\d{4}))?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The date the text names, counted from the day of the meeting it was said in; null when it names none.</summary>
    public static DateTime? Parse(string? due, DateTime said)
    {
        if (string.IsNullOrWhiteSpace(due))
        {
            return null;
        }

        string text = due.Trim().ToLowerInvariant().Replace('ё', 'е');
        DateTime day = said.Date;

        Match iso = Iso.Match(text);
        if (iso.Success && TryDate(int.Parse(iso.Groups[1].Value), int.Parse(iso.Groups[2].Value), int.Parse(iso.Groups[3].Value), out DateTime isoDate))
        {
            return isoDate;
        }

        Match numeric = Numeric.Match(text);
        if (numeric.Success)
        {
            int d = int.Parse(numeric.Groups[1].Value, CultureInfo.InvariantCulture);
            int m = int.Parse(numeric.Groups[2].Value, CultureInfo.InvariantCulture);
            int? y = numeric.Groups[3].Success ? Year(numeric.Groups[3].Value) : null;
            if (Resolve(d, m, y, day) is { } date)
            {
                return date;
            }
        }

        foreach (Match match in DayMonth.Matches(text))
        {
            int month = MonthOf(match.Groups[2].Value);
            if (month > 0 && Resolve(int.Parse(match.Groups[1].Value), month, match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : null, day) is { } date)
            {
                return date;
            }
        }

        foreach (Match match in MonthDay.Matches(text))
        {
            int month = MonthOf(match.Groups[1].Value);
            if (month > 0 && Resolve(int.Parse(match.Groups[2].Value), month, match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : null, day) is { } date)
            {
                return date;
            }
        }

        if (text.Contains("послезавтра"))
        {
            return day.AddDays(2);
        }

        if (text.Contains("завтра") || text.Contains("tomorrow"))
        {
            return day.AddDays(1);
        }

        if (text.Contains("сегодня") || text.Contains("today") || text.Contains("end of day") || text.Contains("конца дня"))
        {
            return day;
        }

        if (text.Contains("вчера") || text.Contains("yesterday"))
        {
            return day.AddDays(-1);
        }

        bool nextWeek = text.Contains("следующ") || text.Contains("next");
        bool end = text.Contains("конц") || text.Contains("конец");
        if (end && text.Contains("недел") || text.Contains("end of the week") || text.Contains("end of week"))
        {
            return FridayOf(nextWeek ? day.AddDays(7) : day);
        }

        if (end && text.Contains("месяц") || text.Contains("end of the month") || text.Contains("end of month"))
        {
            DateTime month = nextWeek ? day.AddMonths(1) : day;
            return new DateTime(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
        }

        if (end && text.Contains("год") || text.Contains("end of the year") || text.Contains("end of year"))
        {
            return new DateTime(day.Year, 12, 31);
        }

        foreach ((string stem, DayOfWeek weekday) in Weekdays)
        {
            if (Regex.IsMatch(text, @"(?<![а-яa-z])" + stem))
            {
                if (nextWeek)
                {
                    // «в среду на следующей неделе»: that day of the week after the meeting's.
                    DateTime monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7) + 7);
                    return monday.AddDays(((int)weekday + 6) % 7);
                }

                // «в пятницу» said on a Friday means the next one.
                int ahead = ((int)weekday - (int)day.DayOfWeek + 7) % 7;
                return day.AddDays(ahead == 0 ? 7 : ahead);
            }
        }

        Match after = In.Match(text);
        if (after.Success)
        {
            int n = after.Groups[1].Success ? int.Parse(after.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
            string unit = after.Groups[2].Value;
            return unit.StartsWith("д") || unit.StartsWith("day") ? day.AddDays(n)
                : unit.StartsWith("недел") || unit.StartsWith("week") ? day.AddDays(7 * n)
                : day.AddMonths(n);
        }

        if (nextWeek && (text.Contains("недел") || text.Contains("week")))
        {
            return FridayOf(day.AddDays(7));
        }

        return null;
    }

    /// <summary>The month a word names: «декабря», «дек.», «December»; 0 when none.</summary>
    public static int MonthOf(string word)
    {
        string w = word.ToLowerInvariant().Trim('.');
        if (w.Length < 3)
        {
            return 0;
        }

        // «ма» alone would take «марта»: May is «мая», «май».
        if (w is "мая" or "май")
        {
            return 5;
        }

        for (int i = 0; i < MonthStems.Length; i++)
        {
            if (i != 4 && w.StartsWith(MonthStems[i], StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        for (int i = 0; i < EnglishMonths.Length; i++)
        {
            if (w.StartsWith(EnglishMonths[i], StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        return 0;
    }

    /// <summary>A day and month said without a year: in the meeting's year, or the next one when that is long past.</summary>
    private static DateTime? Resolve(int d, int m, int? y, DateTime said)
    {
        if (!TryDate(y ?? said.Year, m, d, out DateTime date))
        {
            return null;
        }

        if (y == null && date < said.AddDays(-60))
        {
            date = date.AddYears(1);
        }

        return date;
    }

    private static int? Year(string text)
    {
        int y = int.Parse(text, CultureInfo.InvariantCulture);
        return y < 100 ? 2000 + y : y;
    }

    private static bool TryDate(int y, int m, int d, out DateTime date)
    {
        date = default;
        if (y < 2000 || y > 2100 || m < 1 || m > 12 || d < 1 || d > DateTime.DaysInMonth(y, m))
        {
            return false;
        }

        date = new DateTime(y, m, d);
        return true;
    }

    private static DateTime FridayOf(DateTime day)
    {
        int ahead = ((int)DayOfWeek.Friday - (int)day.DayOfWeek + 7) % 7;
        return day.AddDays(ahead);
    }
}
