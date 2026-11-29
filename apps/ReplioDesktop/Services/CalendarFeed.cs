using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReplioDesktop.Services;

/// <summary>A person invited to a calendar event: the address (lower case) and the name the calendar shows.</summary>
public sealed record CalendarPerson(string Email, string Name)
{
    /// <summary>The name, else the part of the address before «@».</summary>
    public string Display => Name.Length > 0 ? Name : Email.Split('@')[0];
}

/// <summary>One meeting of a calendar, in local time (one occurrence of a repeating event).</summary>
public sealed record CalendarEvent(
    string Uid,
    string Title,
    DateTime Start,
    DateTime End,
    IReadOnlyList<CalendarPerson> People,
    string JoinUrl,
    string Calendar)
{
    /// <summary>Other people or a call link: a meeting, not «Обед» or a reminder to oneself.</summary>
    public bool IsMeeting => People.Count > 0 || JoinUrl.Length > 0;
}

/// <summary>What a calendar link gave: its name and the meetings around now.</summary>
public sealed record CalendarFeedResult(string Name, IReadOnlyList<CalendarEvent> Events);

/// <summary>
/// The ICS format that Яндекс Календарь and Google Календарь give by a private link: the events between two
/// moments, repeating events unrolled (every day, week, month or year, with exceptions and moved occurrences),
/// all in local time. Whole-day events and cancelled ones are left out: they are not meetings to record.
/// </summary>
public static class CalendarFeed
{
    private const int MaxOccurrencesPerEvent = 5000;

    private static readonly Regex JoinLink = new(
        @"https://(?:telemost\.yandex\.[a-z]+|telemost\.360\.yandex\.[a-z]+|[\w.-]*zoom\.us|meet\.google\.com|teams\.microsoft\.com|teams\.live\.com|[\w.-]*webex\.com|[\w.-]*ktalk\.ru|[\w.-]*sferum\.ru|[\w.-]*salutejazz\.ru|jazz\.sber\.ru|[\w.-]*mts-link\.ru|[\w.-]*webinar\.ru|[\w.-]*trueconf\.[a-z]+|vk\.com/call)[^\s""'<>\\]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] DayNames = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    public static CalendarFeedResult Parse(string ics, DateTime from, DateTime to, string fallbackName = "")
    {
        string name = string.Empty;
        var masters = new List<RawEvent>();
        var overrides = new List<RawEvent>();
        RawEvent? current = null;
        int depth = 0;   // inside VALARM or another block of the event
        foreach (ContentLine line in Lines(ics))
        {
            if (line.Name == "BEGIN")
            {
                if (line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase) && current == null)
                {
                    current = new RawEvent();
                }
                else if (current != null)
                {
                    depth++;
                }

                continue;
            }

            if (line.Name == "END")
            {
                if (current != null && depth > 0)
                {
                    depth--;
                }
                else if (current != null && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    (current.RecurrenceId != null ? overrides : masters).Add(current);
                    current = null;
                }

                continue;
            }

            if (current == null)
            {
                if (line.Name == "X-WR-CALNAME" && name.Length == 0)
                {
                    name = Unescape(line.Value).Trim();
                }

                continue;
            }

            if (depth == 0)
            {
                current.Read(line);
            }
        }

        var events = new List<CalendarEvent>();
        string calendar = name.Length > 0 ? name : fallbackName;
        foreach (RawEvent master in masters)
        {
            if (master.Start is not { } start || master.Cancelled)
            {
                continue;
            }

            TimeSpan length = master.Length(start);
            List<RawEvent> moved = overrides.Where(o => o.Uid == master.Uid).ToList();
            foreach (DateTime occurrence in Occurrences(master, start, from - length, to))
            {
                DateTime local = master.ToLocal(occurrence);
                if (master.ExDates.Any(x => SameMinute(x, local)) || moved.Any(o => o.RecurrenceLocal is { } r && SameMinute(r, local)))
                {
                    continue;
                }

                DateTime end = master.ToLocal(occurrence + length);
                if (end > from && local < to)
                {
                    events.Add(master.ToEvent(local, end, calendar));
                }
            }
        }

        foreach (RawEvent moved in overrides)
        {
            if (moved.Start is not { } start || moved.Cancelled)
            {
                continue;
            }

            DateTime local = moved.ToLocal(start);
            DateTime end = moved.ToLocal(start + moved.Length(start));
            if (end > from && local < to)
            {
                // A moved occurrence keeps what it does not say itself from its series.
                RawEvent? master = masters.FirstOrDefault(m => m.Uid == moved.Uid);
                events.Add(moved.ToEvent(local, end, calendar, master));
            }
        }

        return new CalendarFeedResult(calendar, events.OrderBy(e => e.Start).ToList());
    }

    /// <summary>Whether the text is a calendar at all (a link to a page or a sign-in form is not).</summary>
    public static bool LooksLikeCalendar(string text) =>
        text.AsSpan().TrimStart().StartsWith("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase);

    // ---------- the lines of the file ----------

    private sealed record ContentLine(string Name, Dictionary<string, string> Parameters, string Value);

    /// <summary>Folded lines joined (a line that starts with a space or a tab continues the one before).</summary>
    private static IEnumerable<ContentLine> Lines(string ics)
    {
        var buffer = new StringBuilder();
        foreach (string raw in ics.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t'))
            {
                buffer.Append(raw, 1, raw.Length - 1);
                continue;
            }

            if (buffer.Length > 0 && ParseLine(buffer.ToString()) is { } line)
            {
                yield return line;
            }

            buffer.Clear().Append(raw);
        }

        if (buffer.Length > 0 && ParseLine(buffer.ToString()) is { } last)
        {
            yield return last;
        }
    }

    private static ContentLine? ParseLine(string text)
    {
        // NAME;PARAM=VALUE;PARAM="VA:LUE":value — the first colon outside quotes ends the name and the parameters.
        bool quoted = false;
        int colon = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                quoted = !quoted;
            }
            else if (text[i] == ':' && !quoted)
            {
                colon = i;
                break;
            }
        }

        if (colon <= 0)
        {
            return null;
        }

        string head = text[..colon];
        string value = text[(colon + 1)..];
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<string> parts = SplitOutsideQuotes(head, ';');
        foreach (string part in parts.Skip(1))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                parameters[part[..eq].Trim()] = part[(eq + 1)..].Trim().Trim('"');
            }
        }

        return new ContentLine(parts[0].Trim().ToUpperInvariant(), parameters, value);
    }

    private static List<string> SplitOutsideQuotes(string text, char separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        foreach (char c in text)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }

            if (c == separator && !quoted)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        parts.Add(current.ToString());
        return parts;
    }

    private static string Unescape(string value)
    {
        var text = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                char next = value[++i];
                text.Append(next is 'n' or 'N' ? '\n' : next);
            }
            else
            {
                text.Append(value[i]);
            }
        }

        return text.ToString();
    }

    // ---------- one event as the file says it ----------

    private sealed class RawEvent
    {
        public string Uid = string.Empty;
        public string Title = string.Empty;
        public string Description = string.Empty;
        public string Location = string.Empty;
        public string Url = string.Empty;
        public string Conference = string.Empty;
        public bool Cancelled;
        public bool AllDay;
        public DateTime? Start;
        public DateTime? EndValue;
        public TimeSpan? Duration;
        public TimeZoneInfo? Zone;
        public bool Utc;
        public string? Rule;
        public DateTime? RecurrenceId;
        public DateTime? RecurrenceLocal;
        public readonly List<DateTime> ExDates = [];
        public readonly List<CalendarPerson> People = [];
        public string Organizer = string.Empty;

        public void Read(ContentLine line)
        {
            switch (line.Name)
            {
                case "UID":
                    Uid = line.Value.Trim();
                    break;
                case "SUMMARY":
                    Title = Unescape(line.Value).Trim();
                    break;
                case "DESCRIPTION":
                    Description = Unescape(line.Value);
                    break;
                case "LOCATION":
                    Location = Unescape(line.Value);
                    break;
                case "URL":
                    Url = line.Value.Trim();
                    break;
                case "X-GOOGLE-CONFERENCE":
                case "X-TELEMOST-CONFERENCE":
                    Conference = line.Value.Trim();
                    break;
                case "STATUS":
                    Cancelled = line.Value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);
                    break;
                case "DTSTART":
                    (Start, Zone, Utc, AllDay) = ReadTime(line);
                    break;
                case "DTEND":
                    EndValue = ReadTime(line).Time;
                    break;
                case "DURATION":
                    Duration = ReadDuration(line.Value);
                    break;
                case "RRULE":
                    Rule = line.Value.Trim();
                    break;
                case "EXDATE":
                    foreach (string value in line.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        (DateTime? time, TimeZoneInfo? zone, bool utc, _) = ReadTime(line with { Value = value });
                        if (time is { } t)
                        {
                            ExDates.Add(LocalOf(t, zone, utc));
                        }
                    }

                    break;
                case "RECURRENCE-ID":
                    (DateTime? id, TimeZoneInfo? idZone, bool idUtc, _) = ReadTime(line);
                    RecurrenceId = id;
                    RecurrenceLocal = id is { } r ? LocalOf(r, idZone, idUtc) : null;
                    break;
                case "ORGANIZER":
                    Organizer = Address(line.Value);
                    AddPerson(line);
                    break;
                case "ATTENDEE":
                    if (!line.Parameters.TryGetValue("CUTYPE", out string? type) || type.Equals("INDIVIDUAL", StringComparison.OrdinalIgnoreCase))
                    {
                        AddPerson(line);
                    }

                    break;
            }
        }

        private void AddPerson(ContentLine line)
        {
            string email = Address(line.Value);
            string name = line.Parameters.TryGetValue("CN", out string? cn) ? Unescape(cn).Trim() : string.Empty;
            if (name.Contains('@'))
            {
                name = string.Empty;   // Google writes the address as the name when it has none
            }

            if (email.Length == 0 && name.Length == 0)
            {
                return;
            }

            int same = People.FindIndex(p => email.Length > 0 ? p.Email == email : p.Name == name);
            if (same < 0)
            {
                People.Add(new CalendarPerson(email, name));
            }
            else if (People[same].Name.Length == 0 && name.Length > 0)
            {
                People[same] = People[same] with { Name = name };
            }
        }

        public TimeSpan Length(DateTime start)
        {
            if (Duration is { } duration)
            {
                return duration;
            }

            if (EndValue is { } end && end > start)
            {
                return end - start;
            }

            return TimeSpan.FromHours(1);
        }

        public DateTime ToLocal(DateTime time) => LocalOf(time, Zone, Utc);

        public CalendarEvent ToEvent(DateTime start, DateTime end, string calendar, RawEvent? series = null)
        {
            string title = Title.Length > 0 ? Title : series?.Title ?? string.Empty;
            List<CalendarPerson> people = People.Count > 0 ? People : series?.People ?? [];
            string join = FindJoinUrl() ?? series?.FindJoinUrl() ?? string.Empty;
            // One person alone is the owner of the calendar: no one else is invited.
            IReadOnlyList<CalendarPerson> others = people.Count == 1 ? [] : people;
            return new CalendarEvent(Uid, title, start, end, others, join, calendar);
        }

        private string? FindJoinUrl()
        {
            foreach (string text in new[] { Conference, Url, Location, Description })
            {
                if (text.Length > 0 && JoinLink.Match(text) is { Success: true } match)
                {
                    return match.Value.TrimEnd('.', ',', ')', ';');
                }
            }

            return null;
        }
    }

    private static string Address(string value)
    {
        string text = value.Trim();
        if (text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[7..];
        }

        return text.Contains('@') ? text.Trim().ToLowerInvariant() : string.Empty;
    }

    // ---------- time ----------

    private static (DateTime? Time, TimeZoneInfo? Zone, bool Utc, bool AllDay) ReadTime(ContentLine line)
    {
        string value = line.Value.Trim();
        bool allDay = line.Parameters.TryGetValue("VALUE", out string? kind) && kind.Equals("DATE", StringComparison.OrdinalIgnoreCase) ||
                      value.Length == 8;
        if (allDay)
        {
            return DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day)
                ? (day, null, false, true)
                : (null, null, false, true);
        }

        bool utc = value.EndsWith('Z') || value.EndsWith('z');
        string digits = value.TrimEnd('Z', 'z');
        if (!DateTime.TryParseExact(digits, ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time))
        {
            return (null, null, utc, false);
        }

        TimeZoneInfo? zone = !utc && line.Parameters.TryGetValue("TZID", out string? tzid) ? FindZone(tzid) : null;
        return (time, zone, utc, false);
    }

    private static DateTime LocalOf(DateTime wall, TimeZoneInfo? zone, bool utc)
    {
        try
        {
            if (utc)
            {
                return DateTime.SpecifyKind(wall, DateTimeKind.Utc).ToLocalTime();
            }

            if (zone != null)
            {
                DateTime unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(unspecified))
                {
                    unspecified = unspecified.AddHours(1);   // the hour skipped when clocks go forward
                }

                return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone).ToLocalTime();
            }
        }
        catch (ArgumentException)
        {
        }

        return DateTime.SpecifyKind(wall, DateTimeKind.Local);   // «floating» time: as it is, where the user is
    }

    private static readonly Dictionary<string, TimeZoneInfo?> Zones = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>«Europe/Moscow», «Russian Standard Time» (Outlook), «/mozilla.org/…/Europe/Moscow»; null when unknown.</summary>
    private static TimeZoneInfo? FindZone(string tzid)
    {
        lock (Zones)
        {
            if (Zones.TryGetValue(tzid, out TimeZoneInfo? known))
            {
                return known;
            }

            TimeZoneInfo? zone = null;
            var candidates = new List<string> { tzid.Trim() };
            string[] path = tzid.Trim().Trim('/').Split('/');
            if (path.Length > 2)
            {
                candidates.Add(path[^2] + "/" + path[^1]);
            }

            foreach (string id in candidates)
            {
                try
                {
                    zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                    break;
                }
                catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
                {
                    if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out string? iana) && TryZone(iana, out zone) ||
                        TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out string? windows) && TryZone(windows, out zone))
                    {
                        break;
                    }
                }
            }

            Zones[tzid] = zone;
            return zone;
        }
    }

    private static bool TryZone(string? id, out TimeZoneInfo? zone)
    {
        zone = null;
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static TimeSpan? ReadDuration(string value)
    {
        Match match = Regex.Match(value.Trim(), @"^([+-])?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        int Part(int group) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
        var length = new TimeSpan(Part(2) * 7 + Part(3), Part(4), Part(5), Part(6));
        return length > TimeSpan.Zero ? length : null;
    }

    private static bool SameMinute(DateTime a, DateTime b) => Math.Abs((a - b).TotalSeconds) < 60;

    // ---------- repeating events ----------

    /// <summary>
    /// The starts of the occurrences (in the event's own wall time) that may fall between <paramref name="from"/> and
    /// <paramref name="to"/> (local time; the comparison is done after the conversion, with a day of margin here).
    /// </summary>
    private static IEnumerable<DateTime> Occurrences(RawEvent e, DateTime start, DateTime from, DateTime to)
    {
        if (e.AllDay)
        {
            yield break;
        }

        if (string.IsNullOrEmpty(e.Rule))
        {
            yield return start;
            yield break;
        }

        Dictionary<string, string> rule = e.Rule.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim().ToUpperInvariant())
            .ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.OrdinalIgnoreCase);
        string freq = rule.GetValueOrDefault("FREQ", string.Empty).ToUpperInvariant();
        int interval = Math.Max(1, ParseInt(rule.GetValueOrDefault("INTERVAL")) ?? 1);
        int? count = ParseInt(rule.GetValueOrDefault("COUNT"));
        DateTime? until = null;
        if (rule.TryGetValue("UNTIL", out string? untilText))
        {
            (DateTime? time, TimeZoneInfo? zone, bool utc, bool allDay) = ReadTime(new ContentLine("UNTIL", new Dictionary<string, string>(), untilText));
            if (time is { } u)
            {
                // Compared in the event's wall time: a UTC end is turned back into it, a date ends with that day.
                until = allDay ? u.AddDays(1).AddTicks(-1) : utc && e.Zone != null ? TimeZoneInfo.ConvertTimeFromUtc(u, e.Zone) : utc ? u.ToLocalTime() : u;
            }
        }

        List<(int Ordinal, DayOfWeek Day)> byDay = rule.TryGetValue("BYDAY", out string? days)
            ? days.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseDay).Where(d => d != null).Select(d => d!.Value).ToList()
            : [];
        List<int> byMonthDay = rule.TryGetValue("BYMONTHDAY", out string? monthDays)
            ? monthDays.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseInt).Where(d => d is not null and not 0).Select(d => d!.Value).ToList()
            : [];
        List<int> byMonth = rule.TryGetValue("BYMONTH", out string? months)
            ? months.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseInt).Where(m => m is >= 1 and <= 12).Select(m => m!.Value).ToList()
            : [];
        DayOfWeek weekStart = rule.TryGetValue("WKST", out string? wkst) && ParseDay(wkst) is { } ws ? ws.Day : DayOfWeek.Monday;

        DateTime limit = to.AddDays(2);
        int produced = 0;
        foreach (DateTime candidate in Candidates(freq, start, interval, byDay, byMonthDay, byMonth, weekStart))
        {
            if (candidate < start)
            {
                continue;
            }

            if (until is { } end && candidate > end || count is { } c && produced >= c || produced >= MaxOccurrencesPerEvent || candidate > limit)
            {
                yield break;
            }

            produced++;
            if (candidate >= from.AddDays(-2))
            {
                yield return candidate;
            }
        }
    }

    private static IEnumerable<DateTime> Candidates(
        string freq, DateTime start, int interval, List<(int Ordinal, DayOfWeek Day)> byDay, List<int> byMonthDay, List<int> byMonth, DayOfWeek weekStart)
    {
        TimeSpan time = start.TimeOfDay;
        switch (freq)
        {
            case "DAILY":
                for (DateTime day = start.Date; ; day = day.AddDays(interval))
                {
                    if ((byDay.Count == 0 || byDay.Any(d => d.Day == day.DayOfWeek)) && (byMonth.Count == 0 || byMonth.Contains(day.Month)))
                    {
                        yield return day + time;
                    }
                }

            case "WEEKLY":
            {
                List<DayOfWeek> days = byDay.Count > 0 ? byDay.Select(d => d.Day).Distinct().ToList() : [start.DayOfWeek];
                DateTime week = start.Date.AddDays(-(((int)start.DayOfWeek - (int)weekStart + 7) % 7));
                for (; ; week = week.AddDays(7 * interval))
                {
                    foreach (DateTime day in Enumerable.Range(0, 7).Select(i => week.AddDays(i)).Where(d => days.Contains(d.DayOfWeek)))
                    {
                        if (byMonth.Count == 0 || byMonth.Contains(day.Month))
                        {
                            yield return day + time;
                        }
                    }
                }
            }

            case "MONTHLY":
                for (DateTime month = new(start.Year, start.Month, 1); ; month = month.AddMonths(interval))
                {
                    if (byMonth.Count > 0 && !byMonth.Contains(month.Month))
                    {
                        continue;
                    }

                    foreach (DateTime day in DaysInMonth(month, start, byDay, byMonthDay))
                    {
                        yield return day + time;
                    }
                }

            case "YEARLY":
                for (int year = start.Year; ; year += interval)
                {
                    List<int> monthsOfYear = byMonth.Count > 0 ? byMonth.OrderBy(m => m).ToList() : [start.Month];
                    foreach (int m in monthsOfYear)
                    {
                        var month = new DateTime(year, m, 1);
                        IEnumerable<DateTime> days = byDay.Count > 0 || byMonthDay.Count > 0
                            ? DaysInMonth(month, start, byDay, byMonthDay)
                            : start.Day <= DateTime.DaysInMonth(year, m) ? [new DateTime(year, m, start.Day)] : [];
                        foreach (DateTime day in days)
                        {
                            yield return day + time;
                        }
                    }

                    if (year > 9000)
                    {
                        yield break;
                    }
                }

            default:
                yield return start;   // HOURLY and the like: not meetings, only the first one
                break;
        }
    }

    private static IEnumerable<DateTime> DaysInMonth(DateTime month, DateTime start, List<(int Ordinal, DayOfWeek Day)> byDay, List<int> byMonthDay)
    {
        int length = DateTime.DaysInMonth(month.Year, month.Month);
        var days = new SortedSet<int>();
        foreach (int d in byMonthDay)
        {
            int day = d > 0 ? d : length + d + 1;
            if (day >= 1 && day <= length)
            {
                days.Add(day);
            }
        }

        foreach ((int ordinal, DayOfWeek weekday) in byDay)
        {
            List<int> matching = Enumerable.Range(1, length).Where(d => new DateTime(month.Year, month.Month, d).DayOfWeek == weekday).ToList();
            if (ordinal == 0)
            {
                matching.ForEach(d => days.Add(d));
            }
            else
            {
                int index = ordinal > 0 ? ordinal - 1 : matching.Count + ordinal;
                if (index >= 0 && index < matching.Count)
                {
                    days.Add(matching[index]);
                }
            }
        }

        if (byMonthDay.Count == 0 && byDay.Count == 0 && start.Day <= length)
        {
            days.Add(start.Day);
        }

        return days.Select(d => new DateTime(month.Year, month.Month, d));
    }

    private static (int Ordinal, DayOfWeek Day)? ParseDay(string text)
    {
        Match match = Regex.Match(text.Trim(), @"^([+-]?\d{1,2})?(SU|MO|TU|WE|TH|FR|SA)$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        int ordinal = match.Groups[1].Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        return (ordinal, (DayOfWeek)Array.IndexOf(DayNames, match.Groups[2].Value.ToUpperInvariant()));
    }

    private static int? ParseInt(string? text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : null;
}
