using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

/// <summary>A parsed material of the group for the report: the source and its Markdown.</summary>
public sealed record ReportDocument(KnowledgeSource Source, string Markdown);

/// <summary>What a report is made from: the group's meetings and materials, the report before it, today.</summary>
public sealed class GroupReportInput
{
    public required string GroupName { get; init; }

    public required string TopicId { get; init; }

    public required IReadOnlyList<SessionSummary> Meetings { get; init; }

    public required IReadOnlyList<ReportDocument> Documents { get; init; }

    public TopicReport? Previous { get; init; }

    public DateTime Now { get; init; } = DateTime.Now;

    public bool English { get; init; }
}

/// <summary>A meeting («M3») or a document («D2») the model may cite.</summary>
public sealed class ReportSource
{
    public required string Label { get; init; }

    public required string Id { get; init; }

    public required string Title { get; init; }

    public DateTime Date { get; init; }

    public SessionSummary? Session { get; init; }

    public string Markdown { get; init; } = string.Empty;

    public bool IsMeeting => Session != null;

    private NumberIndex? _numbers;

    /// <summary>Every number said or written in the source, for the check of the report's lines.</summary>
    internal NumberIndex Numbers => _numbers ??= NumberIndex.Of(FullText());

    private string FullText()
    {
        if (Session is not { } session)
        {
            return Title + "\n" + Markdown;
        }

        var text = new StringBuilder();
        text.AppendLine(session.Title).AppendLine(session.Comment).AppendLine(session.SummaryText);
        foreach (SessionSummaryVariant variant in session.ExtraSummaries ?? [])
        {
            text.AppendLine(variant.Text);
        }

        foreach (SessionTranscriptItem line in session.Transcript)
        {
            if (!line.IsMarker)
            {
                text.AppendLine(line.Text);
                if (line.HasTranslation)
                {
                    text.AppendLine(line.Translation);
                }
            }
        }

        return text.ToString();
    }
}

/// <summary>The prompt's material and how its labels map back to meetings, lines and documents.</summary>
public sealed class ReportContext
{
    public string Text { get; set; } = string.Empty;

    public string TopicId { get; init; } = string.Empty;

    public Dictionary<string, ReportSource> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>«M3 14:05» → the index of that line in the meeting's transcript.</summary>
    public Dictionary<string, int> Lines { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<TopicReportTask> Tasks { get; init; } = [];
}

/// <summary>The finished report: Markdown with links and the status read from it.</summary>
public sealed record GroupReportResult(string Markdown, string Status, string StatusReason, int Unconfirmed, int Cited);

/// <summary>
/// «Отчёт по группе» (Arteom 2026-12-07, after Sber GigaCowork's «Командный центр проекта»): the material for the model
/// with labels («[M3 14:05]» a line, «[M3]» a meeting, «[D2]» a document), and what Replio does with the answer without
/// the model: the labels become links to the minute of the meeting or the document, every number and date of a line is
/// looked for in the sources it cites («не подтверждено» when it is not there), the task table comes from the summaries'
/// «## Задачи» with the ticks of «Задачи», and the sources cited are listed at the end.
/// </summary>
public static class GroupReport
{
    public const string StatusOnTrack = "on_track";
    public const string StatusAtRisk = "at_risk";
    public const string StatusOffTrack = "off_track";

    public const string TaskDone = "done";
    public const string TaskOverdue = "overdue";
    public const string TaskOpen = "open";

    private const int SummaryBudget = 40000;
    private const int LinesBudget = 28000;
    private const int DocumentsBudget = 24000;
    private const int MaxLineChars = 240;

    private static readonly string[] RuMonths = ["янв", "фев", "мар", "апр", "мая", "июн", "июл", "авг", "сен", "окт", "ноя", "дек"];

    private static readonly string[] KeyWords =
    [
        "срок", "дедлайн", "deadline", "риск", "проблем", "задерж", "перенос", "перенес", "сдвиг", "не успе", "опазд", "бюджет",
        "стоимост", "цена", "цену", "оплат", "договор", "решил", "решени", "утверд", "соглас", "план", "этап", "запуск",
        "релиз", "сдач", "сдать", "блок", "зависи", "ждем", "ждём", "не готов", "критич", "срочн", "эскал", "млн", "тыс",
        "руб", "₽", "%", "risk", "delay", "budget", "launch", "release", "decid", "agree", "blocked"
    ];

    private static readonly Regex RefBlock = new(
        @"\[(?<body>\s*[MDМД]\d{1,3}(?:\s+\d{1,2}:\d{2})?(?:\s*[;,]\s*[MDМД]\d{1,3}(?:\s+\d{1,2}:\d{2})?)*\s*)\](?!\()",
        RegexOptions.Compiled);

    private static readonly Regex OneRef = new(@"(?<kind>[MDМД])(?<n>\d{1,3})(?:\s+(?<h>\d{1,2}):(?<m>\d{2}))?", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s+(?<text>.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex TableSeparator = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$", RegexOptions.Compiled);
    private static readonly Regex MarkdownLink = new(@"\[(?<text>[^\]\n]+)\]\((?<url>[^)\s]+)\)", RegexOptions.Compiled);
    private static readonly Regex StatusLine = new(
        @"^\s*(?:[-*•]\s*)?\**\s*(?:Статус|Status)\s*:?\s*\**\s*:?\s*(?<status>[^—–\n]+?)\s*\**\s*(?:[—–-]\s*(?<why>.*))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ===== Links =====

    public static string MeetingLink(string sessionId, int? line = null) =>
        "replio://meeting/" + Uri.EscapeDataString(sessionId) + (line is int index ? "?line=" + index.ToString(CultureInfo.InvariantCulture) : string.Empty);

    public static string SourceLink(string topicId, string sourceId) =>
        "replio://source/" + Uri.EscapeDataString(topicId) + "/" + Uri.EscapeDataString(sourceId);

    /// <summary>What a «replio://» link points to: a meeting (and a line of it) or a material of a group.</summary>
    public static (string? SessionId, int? Line, string? TopicId, string? SourceId) ParseLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !string.Equals(uri.Scheme, "replio", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null, null, null);
        }

        string[] parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (string.Equals(uri.Host, "meeting", StringComparison.OrdinalIgnoreCase) && parts.Length >= 1)
        {
            int? line = null;
            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = pair.Split('=', 2);
                if (kv.Length == 2 && kv[0] == "line" && int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                {
                    line = value;
                }
            }

            return (parts[0], line, null, null);
        }

        if (string.Equals(uri.Host, "source", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            return (null, null, parts[0], parts[1]);
        }

        return (null, null, null, null);
    }

    // ===== The material for the model =====

    public static ReportContext Prepare(GroupReportInput input)
    {
        List<SessionSummary> meetings = input.Meetings.OrderBy(s => s.StartedAt).ToList();
        var context = new ReportContext { TopicId = input.TopicId, Tasks = Tasks(meetings, input.Now) };
        for (int i = 0; i < meetings.Count; i++)
        {
            SessionSummary session = meetings[i];
            string label = "M" + (i + 1).ToString(CultureInfo.InvariantCulture);
            context.Sources[label] = new ReportSource { Label = label, Id = session.Id, Title = session.Title, Date = session.StartedAt, Session = session };
        }

        for (int i = 0; i < input.Documents.Count; i++)
        {
            ReportDocument document = input.Documents[i];
            string label = "D" + (i + 1).ToString(CultureInfo.InvariantCulture);
            context.Sources[label] = new ReportSource
            {
                Label = label,
                Id = document.Source.Id,
                Title = document.Source.Title,
                Date = document.Source.ParsedAt ?? document.Source.AddedAt,
                Markdown = document.Markdown
            };
        }

        var text = new StringBuilder();
        text.Append("Today: ").AppendLine(input.Now.ToString("yyyy-MM-dd dddd HH:mm", CultureInfo.InvariantCulture));
        text.Append("Group: «").Append(input.GroupName).AppendLine("»");
        text.Append("Meetings in the group: ").Append(meetings.Count).AppendLine(" (oldest first). A meeting is labelled [M<n>]; a line of what was said carries [M<n> HH:mm].");
        text.AppendLine();

        // The newest meetings matter most: they get the room first, older ones keep at least their name and date.
        var summaryRoom = new Dictionary<string, int>();
        int left = SummaryBudget;
        for (int i = meetings.Count - 1; i >= 0; i--)
        {
            int cap = meetings.Count - i <= 3 ? 6000 : 2500;
            int length = Math.Min(cap, Math.Max(0, meetings[i].SummaryText?.Length ?? 0));
            int room = Math.Min(length == 0 ? 1500 : length, left);
            summaryRoom[meetings[i].Id] = room;
            left -= room;
        }

        var lineRoom = new Dictionary<string, int>();
        int linesLeft = LinesBudget;
        for (int i = meetings.Count - 1; i >= 0; i--)
        {
            int room = Math.Min(meetings.Count - i <= 5 ? 7000 : 2500, linesLeft);
            lineRoom[meetings[i].Id] = room;
            linesLeft -= room;
        }

        for (int i = 0; i < meetings.Count; i++)
        {
            SessionSummary session = meetings[i];
            string label = "M" + (i + 1).ToString(CultureInfo.InvariantCulture);
            text.Append("### [").Append(label).Append("] ").Append(session.StartedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                .Append(" «").Append(session.Title).Append('»');
            if (session.Usage.SessionDurationMinutes >= 1)
            {
                text.Append(" (").Append((int)Math.Round(session.Usage.SessionDurationMinutes)).Append(" min)");
            }

            text.AppendLine();
            if (!string.IsNullOrWhiteSpace(session.Comment))
            {
                text.Append("User's note: ").AppendLine(Cap(session.Comment.Trim(), 400));
            }

            int room = summaryRoom.GetValueOrDefault(session.Id);
            if (room > 200 && !string.IsNullOrWhiteSpace(session.SummaryText))
            {
                text.AppendLine("Summary:").AppendLine(Cap(SessionScreenshots.StripLinks(session.SummaryText).Trim(), room));
            }
            else if (room <= 200)
            {
                text.AppendLine("(older meeting: only its name and date are given)");
            }

            int lineChars = lineRoom.GetValueOrDefault(session.Id);
            if (lineChars > 300)
            {
                var lines = new StringBuilder();
                foreach (int index in KeyLines(session, lineChars))
                {
                    SessionTranscriptItem line = session.Transcript[index];
                    string time = line.Timestamp.ToString("HH:mm", CultureInfo.InvariantCulture);
                    string key = label + " " + time;
                    context.Lines.TryAdd(key, index);
                    lines.Append('[').Append(key).Append("] ");
                    if (line.IsMark)
                    {
                        lines.Append("★ marked as important by the user");
                    }
                    else
                    {
                        lines.Append(Speaker(line, input.English)).Append(": ").Append(Cap(OneLine(line.Text), MaxLineChars));
                    }

                    lines.AppendLine();
                }

                if (lines.Length > 0)
                {
                    text.AppendLine("Lines:").Append(lines);
                }
            }

            text.AppendLine();
        }

        if (input.Documents.Count > 0)
        {
            text.Append("Documents of the group: ").Append(input.Documents.Count).AppendLine(". A document is labelled [D<n>].");
            int perDocument = Math.Max(1500, DocumentsBudget / input.Documents.Count);
            int used = 0;
            for (int i = 0; i < input.Documents.Count && used < DocumentsBudget; i++)
            {
                ReportDocument document = input.Documents[i];
                string body = Cap(document.Markdown.Trim(), Math.Min(perDocument, DocumentsBudget - used));
                used += body.Length;
                text.Append("### [D").Append(i + 1).Append("] ").AppendLine(document.Source.Title);
                text.AppendLine(body).AppendLine();
            }
        }
        else
        {
            text.AppendLine("Documents of the group: none.").AppendLine();
        }

        if (context.Tasks.Count > 0)
        {
            text.AppendLine("Tasks from the meetings' summaries, as of today (Replio shows them as a table itself):");
            var labelOf = context.Sources.Values.Where(s => s.IsMeeting).ToDictionary(s => s.Id, s => s.Label);
            foreach (TopicReportTask task in context.Tasks.Take(60))
            {
                text.Append("- [").Append(task.State).Append("] ").Append(Cap(OneLine(task.Text), 200));
                if (task.Owner.Length > 0)
                {
                    text.Append(" — ").Append(task.Owner);
                }

                if (task.Due.Length > 0)
                {
                    text.Append(", due: ").Append(task.Due);
                }

                if (labelOf.TryGetValue(task.SessionId, out string? label))
                {
                    text.Append(" [").Append(label).Append(']');
                }

                text.AppendLine();
            }

            text.AppendLine();
        }

        if (input.Previous is { Text.Length: > 0 } previous)
        {
            text.Append("Previous report (made ").Append(previous.MadeAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).AppendLine("), for «what changed»:");
            text.AppendLine(Cap(ForExport(previous.Text), 6000)).AppendLine();
        }

        context.Text = text.ToString();
        return context;
    }

    /// <summary>The section headings of the report, in the interface language.</summary>
    public static (string Main, string Changes, string Deadlines, string Tasks, string Risks, string Conflicts, string Questions, string Sources) Headings(bool english) => english
        ? ("Summary", "What changed", "Deadlines and milestones", "Tasks", "Risks", "Discrepancies", "Questions for the next meeting", "Sources")
        : ("Главное", "Что изменилось", "Сроки и вехи", "Задачи", "Риски", "Расхождения", "Вопросы к следующей встрече", "Источники");

    /// <summary>What the answer must look like (the system prompt is in ConversationAssistService.Report.cs).</summary>
    public static string Instructions(bool english)
    {
        var h = Headings(english);
        string statuses = english ? "On track | At risk | Off track" : "Идёт по плану | Есть риски | Отстаём";
        string riskHeader = english
            ? "| Risk | Likelihood | Impact | Owner | What to do | Source |"
            : "| Риск | Вероятность | Влияние | Кто отвечает | Что делать | Источник |";
        string levels = english ? "high / medium / low" : "высокая / средняя / низкая (вероятность), высокое / среднее / низкое (влияние)";
        return
            "Write the report in Markdown with exactly these sections, in this order:\n" +
            $"## {h.Main}\n" +
            $"The first line exactly: \"Статус: <{statuses}> — <the reason in one sentence> [refs]\" (in English: \"Status: …\"). " +
            "Then 3-5 bullets: the most important facts about where the group's work stands now.\n" +
            $"## {h.Changes}\n" +
            "2-6 bullets: what changed since the previous report (new decisions, moved dates, new people, risks closed or new). " +
            "Without a previous report: what changed in the last 14 days.\n" +
            $"## {h.Deadlines}\n" +
            "Bullets \"- <milestone or deliverable>: <date by a plan document, if any> → <what the meetings say now> [refs]\". " +
            "Say plainly when a date moved. If no dates are known, one line in italics saying so.\n" +
            $"## {h.Risks}\n" +
            $"A table with the header \"{riskHeader}\", 1-8 rows, the most important first; the levels are {levels}; " +
            "the last column holds the refs. Take risks from what was actually said or written (doubts, delays, dependencies, " +
            "disagreements, missing people or money, overdue tasks), never generic project risks. If there are none, one line in italics saying so.\n" +
            $"## {h.Conflicts}\n" +
            "Bullets: where people or documents say different things about the same matter, who said what [refs]. Omit the whole section when there are none.\n" +
            $"## {h.Questions}\n" +
            "3-7 questions that must be answered to move on (tasks without an owner or a date, open risks, discrepancies).\n\n" +
            "Sources:\n" +
            "- After every fact put its source in square brackets with the labels given: [M3 14:05] for a line, [M3] for a meeting's summary, " +
            "[D2] for a document; several as [M3 14:05; D2].\n" +
            "- Use only labels that appear in the material; never invent a label, a time, a number, a date or a name.\n" +
            "- Keep names, numbers, dates and terms exactly as in the sources.\n" +
            "- Do not write a tasks section: Replio adds the task table itself.\n" +
            "No preamble and no closing words; bullets <= 35 words.";
    }

    /// <summary>
    /// Lines of a meeting worth citing: numbers, dates, money, risks, decisions, plans, and the moments marked «Важно»,
    /// in the order they were said, within the room given.
    /// </summary>
    private static IEnumerable<int> KeyLines(SessionSummary session, int maxChars)
    {
        IReadOnlyList<SessionTranscriptItem> transcript = session.Transcript;
        var scored = new List<(int Index, int Score)>();
        var marked = new HashSet<int>();
        for (int i = 0; i < transcript.Count; i++)
        {
            SessionTranscriptItem line = transcript[i];
            if (line.IsMark)
            {
                marked.Add(i);
                for (int back = i - 1, taken = 0; back >= 0 && taken < 2; back--)
                {
                    if (!transcript[back].IsMarker)
                    {
                        marked.Add(back);
                        taken++;
                    }
                }

                continue;
            }

            if (line.IsMarker || string.IsNullOrWhiteSpace(line.Text))
            {
                continue;
            }

            string text = line.Text;
            bool digit = text.Any(char.IsDigit);
            int score = (digit ? 3 : 0) + KeyWords.Count(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)) * 2;
            if (score > 0 && (text.Length >= 25 || digit))
            {
                scored.Add((i, score));
            }
        }

        var picked = new HashSet<int>(marked);
        int used = marked.Sum(i => Math.Min(MaxLineChars, transcript[i].Text?.Length ?? 0) + 20);
        foreach ((int index, int _) in scored.OrderByDescending(s => s.Score).ThenByDescending(s => s.Index))
        {
            int cost = Math.Min(MaxLineChars, transcript[index].Text.Length) + 20;
            if (used + cost > maxChars)
            {
                continue;
            }

            picked.Add(index);
            used += cost;
        }

        return picked.OrderBy(i => i);
    }

    private static string Speaker(SessionTranscriptItem line, bool english)
    {
        if (!string.IsNullOrWhiteSpace(line.SpeakerName))
        {
            return line.SpeakerName.Trim();
        }

        return line.Source == SessionSource.Mic ? (english ? "Me" : "Я") : (english ? "Other side" : "Собеседник");
    }

    // ===== Tasks =====

    /// <summary>The group's tasks from the summaries' «## Задачи»: overdue first, then open by date, then the latest done.</summary>
    public static List<TopicReportTask> Tasks(IEnumerable<SessionSummary> meetings, DateTime now)
    {
        var all = new List<TopicReportTask>();
        foreach (SessionSummary session in meetings)
        {
            foreach (MeetingTask task in MeetingTasks.Parse(session.SummaryText))
            {
                bool done = session.DoneTasks?.Contains(task.Key) == true;
                DateTime? due = DueDates.Parse(task.Due, session.StartedAt);
                all.Add(new TopicReportTask
                {
                    Text = task.Text,
                    Owner = task.Owner,
                    Due = task.Due,
                    DueDate = due,
                    State = done ? TaskDone : due is { } date && date < now.Date ? TaskOverdue : TaskOpen,
                    SessionId = session.Id,
                    SessionTitle = session.Title,
                    SessionDate = session.StartedAt
                });
            }
        }

        return all.Where(t => t.State == TaskOverdue).OrderBy(t => t.DueDate)
            .Concat(all.Where(t => t.State == TaskOpen).OrderBy(t => t.DueDate ?? DateTime.MaxValue).ThenByDescending(t => t.SessionDate).Take(40))
            .Concat(all.Where(t => t.State == TaskDone).OrderByDescending(t => t.SessionDate).Take(10))
            .ToList();
    }

    // ===== The answer =====

    public static GroupReportResult Finish(string answer, GroupReportInput input, ReportContext context)
    {
        var h = Headings(input.English);
        string unconfirmed = input.English ? "*unconfirmed*" : "*не подтверждено*";
        string text = StripFence(answer).Replace("\r\n", "\n").Trim();
        string[] lines = text.Split('\n');
        var output = new List<string>();
        var cited = new List<ReportSource>();
        string status = string.Empty;
        string reason = string.Empty;
        int unconfirmedCount = 0;
        string section = string.Empty;
        bool tasksAdded = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd();
            Match heading = Heading.Match(line);
            if (heading.Success)
            {
                section = heading.Groups["text"].Value.Trim('*', ' ');
                // A tasks section the model wrote anyway is dropped: Replio's own table goes in its place.
                if (Same(section, h.Tasks))
                {
                    while (i + 1 < lines.Length && !Heading.IsMatch(lines[i + 1]))
                    {
                        i++;
                    }

                    continue;
                }

                if (!tasksAdded && (Same(section, h.Risks) || Same(section, h.Conflicts) || Same(section, h.Questions)))
                {
                    AddTasks(output, context.Tasks, input.English);
                    tasksAdded = true;
                }

                output.Add("## " + section);
                continue;
            }

            if (line.Trim().Length == 0 || TableSeparator.IsMatch(line) && line.Contains('-'))
            {
                output.Add(line);
                continue;
            }

            bool tableRow = line.TrimStart().StartsWith('|');
            if (tableRow && i + 1 < lines.Length && TableSeparator.IsMatch(lines[i + 1]))
            {
                output.Add(line);   // the table's header
                continue;
            }

            Match statusMatch = status.Length == 0 ? StatusLine.Match(line) : Match.Empty;
            bool isStatus = statusMatch.Success && StatusOf(statusMatch.Groups["status"].Value) is { Length: > 0 };
            if (isStatus)
            {
                status = StatusOf(statusMatch.Groups["status"].Value);
                reason = OneLine(RefBlock.Replace(statusMatch.Groups["why"].Value, string.Empty)).Trim(' ', '*', '.');
            }

            bool check = !Same(section, h.Questions);
            (string linked, List<ReportSource> sources) = LinkRefs(line, context, input.English, tableRow);
            cited.AddRange(sources);
            if (check && !Confirmed(line, sources))
            {
                unconfirmedCount++;
                linked = tableRow ? AppendToLastCell(linked, unconfirmed) : linked.TrimEnd() + " " + unconfirmed;
            }

            if (isStatus)
            {
                string word = statusMatch.Groups["status"].Value.Trim(' ', '*');
                string rest = linked[(linked.IndexOf(word, StringComparison.Ordinal) is int at && at >= 0 ? at + word.Length : 0)..].TrimStart(' ', '*');
                linked = "**" + (input.English ? "Status: " : "Статус: ") + word + "**" + (rest.Length > 0 ? " " + rest : string.Empty);
            }

            output.Add(linked);
        }

        if (!tasksAdded)
        {
            AddTasks(output, context.Tasks, input.English);
        }

        AddSources(output, cited, input);
        string markdown = string.Join("\n", output).Trim();
        markdown = Regex.Replace(markdown, @"\n{3,}", "\n\n");
        return new GroupReportResult(markdown, status, reason, unconfirmedCount, cited.Distinct().Count());
    }

    private static string StatusOf(string word)
    {
        string w = word.ToLowerInvariant().Replace('ё', 'е').Trim(' ', '*', '«', '»', '"');
        if (w.StartsWith("иде") || w.Contains("по плану") || w.Contains("on track"))
        {
            return StatusOnTrack;
        }

        if (w.StartsWith("есть риск") || w.Contains("риск") || w.Contains("at risk"))
        {
            return StatusAtRisk;
        }

        if (w.StartsWith("отста") || w.Contains("off track") || w.Contains("behind"))
        {
            return StatusOffTrack;
        }

        return string.Empty;
    }

    /// <summary>«[M3 14:05; D2]» → links; the sources a line cites.</summary>
    private static (string Text, List<ReportSource> Sources) LinkRefs(string line, ReportContext context, bool english, bool tableRow)
    {
        var sources = new List<ReportSource>();
        string linked = RefBlock.Replace(line, block =>
        {
            var links = new List<string>();
            foreach (Match one in OneRef.Matches(block.Groups["body"].Value))
            {
                string kind = one.Groups["kind"].Value is "M" or "М" ? "M" : "D";
                string label = kind + one.Groups["n"].Value;
                if (!context.Sources.TryGetValue(label, out ReportSource? source))
                {
                    continue;   // a label the material did not have: dropped, the line then counts as uncited
                }

                sources.Add(source);
                if (!source.IsMeeting)
                {
                    links.Add("[" + Short(source.Title, 40) + "](" + SourceLink(context.TopicId, source.Id) + ")");
                    continue;
                }

                int? index = null;
                string time = string.Empty;
                if (one.Groups["h"].Success)
                {
                    time = int.Parse(one.Groups["h"].Value, CultureInfo.InvariantCulture).ToString("00", CultureInfo.InvariantCulture) + ":" + one.Groups["m"].Value;
                    index = context.Lines.TryGetValue(label + " " + time, out int known) ? known : NearestLine(source.Session!, time);
                }

                string when = ShortDate(source.Date, english) + (time.Length > 0 ? ", " + time : string.Empty);
                links.Add("[" + when + "](" + MeetingLink(source.Id, index) + ")");
            }

            if (links.Count == 0)
            {
                return string.Empty;
            }

            string joined = string.Join(", ", links.Distinct());
            return tableRow ? joined : "(" + joined + ")";
        });

        return (Regex.Replace(linked, @"[ \t]{2,}", " ").Replace(" .", ".").Replace(" ,", ","), sources);
    }

    /// <summary>The line said at that minute; failing that, the line nearest to it.</summary>
    private static int? NearestLine(SessionSummary session, string time)
    {
        if (!TimeSpan.TryParseExact(time, @"hh\:mm", CultureInfo.InvariantCulture, out TimeSpan wanted))
        {
            return null;
        }

        int best = -1;
        double bestGap = double.MaxValue;
        for (int i = 0; i < session.Transcript.Count; i++)
        {
            SessionTranscriptItem line = session.Transcript[i];
            if (line.IsMarker)
            {
                continue;
            }

            double gap = Math.Abs((line.Timestamp.TimeOfDay - wanted).TotalMinutes);
            if (gap < bestGap)
            {
                best = i;
                bestGap = gap;
            }
        }

        return best >= 0 && bestGap <= 10 ? best : null;
    }

    /// <summary>
    /// Every number and date of the line is found in a source it cites. A line without numbers is fine as it is; a line
    /// with numbers and no source is not confirmed.
    /// </summary>
    private static bool Confirmed(string line, IReadOnlyList<ReportSource> sources)
    {
        string bare = RefBlock.Replace(line, " ");
        bare = MarkdownLink.Replace(bare, m => m.Groups["text"].Value);
        List<string> numbers = NumberIndex.Tokens(bare).Where(n => !IsYear(n)).ToList();
        if (numbers.Count == 0)
        {
            return true;
        }

        if (sources.Count == 0)
        {
            return false;
        }

        return numbers.All(n => sources.Any(s => s.Numbers.Has(n)));
    }

    private static bool IsYear(string token) =>
        token.Length == 4 && int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int year) && year is >= 2000 and <= 2100;

    private static string AppendToLastCell(string row, string mark)
    {
        string trimmed = row.TrimEnd();
        if (!trimmed.EndsWith('|'))
        {
            return trimmed + " " + mark;
        }

        return trimmed[..^1].TrimEnd() + " " + mark + " |";
    }

    private static void AddTasks(List<string> output, IReadOnlyList<TopicReportTask> tasks, bool english)
    {
        var h = Headings(english);
        if (output.Count > 0 && output[^1].Length > 0)
        {
            output.Add(string.Empty);
        }

        output.Add("## " + h.Tasks);
        if (tasks.Count == 0)
        {
            output.Add(english ? "*No tasks in the meetings' summaries.*" : "*В итогах встреч задач нет.*");
            output.Add(string.Empty);
            return;
        }

        int overdue = tasks.Count(t => t.State == TaskOverdue);
        int open = tasks.Count(t => t.State == TaskOpen);
        output.Add(english
            ? $"Open: {open + overdue}, overdue: {overdue}."
            : $"Открыто: {open + overdue}, из них просрочено: {overdue}.");
        output.Add(string.Empty);
        output.Add(english ? "| Task | Owner | Due | State | Meeting |" : "| Задача | Кто | Срок | Состояние | Встреча |");
        output.Add("| --- | --- | --- | --- | --- |");
        foreach (TopicReportTask task in tasks)
        {
            string state = task.State switch
            {
                TaskOverdue => english ? "**Overdue**" : "**Просрочено**",
                TaskDone => english ? "Done" : "Сделано",
                _ => english ? "Open" : "В работе"
            };
            output.Add("| " + Cell(task.Text) + " | " + Cell(task.Owner, "—") + " | " + Cell(task.Due, "—") + " | " + state + " | [" +
                ShortDate(task.SessionDate, english) + "](" + MeetingLink(task.SessionId) + ") |");
        }

        output.Add(string.Empty);
    }

    private static void AddSources(List<string> output, IReadOnlyList<ReportSource> cited, GroupReportInput input)
    {
        List<ReportSource> distinct = cited.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return;
        }

        var h = Headings(input.English);
        if (output.Count > 0 && output[^1].Length > 0)
        {
            output.Add(string.Empty);
        }

        output.Add("## " + h.Sources);
        foreach (ReportSource source in distinct.Where(s => s.IsMeeting).OrderBy(s => s.Date))
        {
            output.Add("- [" + LongDate(source.Date, input.English) + " · " + Cell(source.Title) + "](" + MeetingLink(source.Id) + ")");
        }

        foreach (ReportSource source in distinct.Where(s => !s.IsMeeting).OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            output.Add("- [" + Cell(source.Title) + "](" + SourceLink(input.TopicId, source.Id) + ")" + (input.English ? " — document" : " — материал группы"));
        }
    }

    /// <summary>
    /// The report with today's task table in place of the one it was made with: ticks in «Задачи» and passed dates show
    /// without asking the model again.
    /// </summary>
    public static string WithTasks(string markdown, IReadOnlyList<TopicReportTask> tasks, bool english)
    {
        string[] lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        int start = Array.FindIndex(lines, line => Heading.Match(line) is { Success: true } m &&
            (Same(m.Groups["text"].Value, Headings(false).Tasks) || Same(m.Groups["text"].Value, Headings(true).Tasks)));
        if (start < 0)
        {
            return markdown ?? string.Empty;
        }

        int end = start + 1;
        while (end < lines.Length && !Heading.IsMatch(lines[end]))
        {
            end++;
        }

        var table = new List<string>();
        AddTasks(table, tasks, english);
        IEnumerable<string> merged = lines.Take(start).Concat(table).Concat(lines.Skip(end));
        return Regex.Replace(string.Join("\n", merged).Trim(), @"\n{3,}", "\n\n");
    }

    /// <summary>The «replio://» addresses a report points to, in the order they first appear.</summary>
    public static IReadOnlyList<string> Links(string markdown) =>
        MarkdownLink.Matches(markdown ?? string.Empty).Select(m => m.Groups["url"].Value)
            .Where(url => url.StartsWith("replio://", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();

    // ===== Files, Telegram, copy =====

    /// <summary>
    /// The report for Word, PDF, Markdown and copying: links keep their words, tables become one line per row
    /// («**Риск** — Вероятность: высокая; …»).
    /// </summary>
    public static string ForExport(string markdown)
    {
        string[] lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        var output = new List<string>();
        string[]? header = null;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = MarkdownLink.Replace(lines[i], m => m.Groups["url"].Value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? m.Value
                : m.Groups["text"].Value);
            string trimmed = line.Trim();
            if (trimmed.StartsWith('|'))
            {
                string[] cells = trimmed.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                if (i + 1 < lines.Length && TableSeparator.IsMatch(lines[i + 1]))
                {
                    header = cells;
                    i++;
                    continue;
                }

                var parts = new List<string>();
                for (int c = 1; c < cells.Length; c++)
                {
                    if (cells[c].Length > 0 && cells[c] != "—")
                    {
                        parts.Add((header != null && c < header.Length ? header[c] + ": " : string.Empty) + cells[c]);
                    }
                }

                output.Add("- **" + (cells.Length > 0 ? cells[0].Replace("**", string.Empty) : string.Empty) + "**" + (parts.Count > 0 ? " — " + string.Join("; ", parts) : string.Empty));
                continue;
            }

            header = null;
            output.Add(line);
        }

        return string.Join("\n", output);
    }

    public static string ShortDate(DateTime date, bool english) => english
        ? date.ToString("MMM d", CultureInfo.GetCultureInfo("en-US"))
        : date.Day.ToString(CultureInfo.InvariantCulture) + " " + RuMonths[date.Month - 1];

    public static string LongDate(DateTime date, bool english) => english
        ? date.ToString("MMMM d, yyyy", CultureInfo.GetCultureInfo("en-US"))
        : date.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"));

    private static string Cell(string? text, string empty = "")
    {
        string value = OneLine(text ?? string.Empty).Replace("|", "/");
        return value.Length == 0 ? empty : value;
    }

    private static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    private static string OneLine(string text) => Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();

    private static string Cap(string text, int maxChars) => text.Length > maxChars ? text[..maxChars] + "…" : text;

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b, StringComparison.OrdinalIgnoreCase);

    private static string StripFence(string text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            int firstLine = trimmed.IndexOf('\n');
            trimmed = firstLine > 0 ? trimmed[(firstLine + 1)..] : string.Empty;
            if (trimmed.TrimEnd().EndsWith("```", StringComparison.Ordinal))
            {
                trimmed = trimmed.TrimEnd()[..^3];
            }
        }

        return trimmed;
    }
}

/// <summary>The numbers of a text, written the way the report's check compares them («1 500» = «1500», «0,5» = «0.5»).</summary>
internal sealed class NumberIndex
{
    private static readonly Regex Grouped = new(@"(?<=\d)[    ](?=\d{3}(?!\d))", RegexOptions.Compiled);
    private static readonly Regex Number = new(@"(?<![\p{L}\d])\d+(?:[.,]\d+)*", RegexOptions.Compiled);

    private readonly HashSet<string> _tokens = new(StringComparer.Ordinal);
    private string _lower = string.Empty;

    public static NumberIndex Of(string text)
    {
        var index = new NumberIndex { _lower = (text ?? string.Empty).ToLowerInvariant().Replace('ё', 'е') };
        foreach (string token in Tokens(text ?? string.Empty))
        {
            index._tokens.Add(token);
            foreach (string part in token.Split('.'))
            {
                index._tokens.Add(Trim(part));
            }
        }

        return index;
    }

    public static IEnumerable<string> Tokens(string text)
    {
        foreach (Match match in Number.Matches(Grouped.Replace(text, string.Empty)))
        {
            string value = match.Value.Replace(',', '.').TrimEnd('.');
            yield return string.Join(".", value.Split('.').Select(Trim));
        }
    }

    public bool Has(string token)
    {
        if (_tokens.Contains(token))
        {
            return true;
        }

        // «20.12» in the report, «20 декабря» in the source.
        string[] parts = token.Split('.');
        if (parts.Length is 2 or 3 &&
            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int day) && day is >= 1 and <= 31 &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int month) && month is >= 1 and <= 12)
        {
            string[] stems = ["январ", "феврал", "март", "апрел", "ма", "июн", "июл", "август", "сентябр", "октябр", "ноябр", "декабр"];
            string stem = month == 5 ? "ма[яй]" : stems[month - 1];
            return Regex.IsMatch(_lower, @"(?<!\d)0?" + day + @"(?:-?го)?\s+" + stem);
        }

        // «1.5» in the report and «1,5» or «1.50» in the source are the same once written alike; «15» alone is a part of «15.12».
        return false;
    }

    private static string Trim(string part)
    {
        string trimmed = part.TrimStart('0');
        return trimmed.Length == 0 ? "0" : trimmed;
    }
}
