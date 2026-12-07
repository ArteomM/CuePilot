using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

/// <summary>What a link of the report points to, for the page's hint: «Иван: срок сдвигается…», the meeting, the material.</summary>
public sealed record ReportQuote(string Title, string When, string Text);

/// <summary>Everything the saved page shows.</summary>
public sealed class GroupReportPage
{
    public required string Group { get; init; }

    public required TopicReport Report { get; init; }

    /// <summary>The report as shown in the app (with today's task table).</summary>
    public required string Markdown { get; init; }

    public required IReadOnlyList<TopicReportTask> Tasks { get; init; }

    /// <summary>«replio://» address → what it points to.</summary>
    public required IReadOnlyDictionary<string, ReportQuote> Quotes { get; init; }

    public bool English { get; init; }
}

/// <summary>
/// The report as one file that opens in any browser without the internet (Arteom 2026-12-07, stage 2 of «Отчёт по
/// группе»): the font inside, the status at the top, the task table with filters (state, who, words), and every source
/// link shows the line, the meeting or the material it points to, since the page cannot open Replio.
/// </summary>
public static class GroupReportHtml
{
    private static readonly Regex Heading = new(@"^\s{0,3}(?<level>#{1,6})\s+(?<text>.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^\s*(?:[-*•]|(?<n>\d{1,2})[.)])\s+(?<text>.+)$", RegexOptions.Compiled);
    private static readonly Regex TableSeparator = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$", RegexOptions.Compiled);
    private static readonly Regex StatusLine = new(@"^\s*\*\*(?:Статус|Status):\s*(?<word>[^*]+)\*\*\s*(?<rest>.*)$", RegexOptions.Compiled);
    /// <summary>«([3 дек, 14:05](replio://…), [План](replio://…))»: the brackets and commas go, the buttons stand side by side.</summary>
    private static readonly Regex RefGroup = new(
        @"\(\s*((?:\[[^\]\n]+\]\(replio://[^)\s]+\)\s*,?\s*)+)\)",
        RegexOptions.Compiled);
    private static readonly Regex RefComma = new(@"(?<=\(replio://[^)\s]+\))\s*,\s*(?=\[)", RegexOptions.Compiled);

    private static readonly Regex Inline = new(
        @"\[(?<ltext>[^\]\n]+)\]\((?<url>[^)\s]+)\)|\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|(?<![\*\w])\*(?!\s)(?<em>.+?)(?<!\s)\*(?!\*)",
        RegexOptions.Compiled);

    public static byte[] Build(GroupReportPage page)
    {
        var h = GroupReport.Headings(page.English);
        var refs = new List<ReportQuote>();
        var refIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        string Ref(string url)
        {
            if (!refIndex.TryGetValue(url, out int index))
            {
                index = refs.Count;
                refIndex[url] = index;
                refs.Add(page.Quotes.TryGetValue(url, out ReportQuote? quote) ? quote : new ReportQuote(string.Empty, string.Empty, string.Empty));
            }

            return index.ToString(CultureInfo.InvariantCulture);
        }

        string Text(string text) => InlineHtml(text, page.English, Ref);

        // ===== The body: sections of the Markdown; «Задачи» becomes the table with filters. =====
        var body = new StringBuilder();
        var toc = new List<(string Id, string Title)>();
        string statusWord = string.Empty;
        string statusReason = string.Empty;
        int risks = 0;
        string section = string.Empty;
        string[] lines = page.Markdown.Replace("\r\n", "\n").Split('\n');
        string? list = null;
        bool inTable = false;
        bool sectionOpen = false;

        void CloseBlocks()
        {
            if (list != null)
            {
                body.Append("</").Append(list).Append('>');
                list = null;
            }

            if (inTable)
            {
                body.Append("</tbody></table></div>");
                inTable = false;
            }
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd();
            Match heading = Heading.Match(line);
            if (heading.Success)
            {
                CloseBlocks();
                string title = heading.Groups["text"].Value.Trim('*', ' ');
                if (heading.Groups["level"].Value.Length <= 2)
                {
                    if (sectionOpen)
                    {
                        body.Append("</section>");
                    }

                    section = title;
                    string id = "s" + (toc.Count + 1).ToString(CultureInfo.InvariantCulture);
                    toc.Add((id, title));
                    body.Append("<section class=\"card\" id=\"").Append(id).Append("\"><h2>").Append(Esc(title)).Append("</h2>");
                    sectionOpen = true;
                    if (Same(title, h.Tasks))
                    {
                        body.Append(TasksBlock(page, Ref));
                        while (i + 1 < lines.Length && !Heading.IsMatch(lines[i + 1]))
                        {
                            i++;
                        }
                    }
                }
                else
                {
                    body.Append("<h3>").Append(Text(title)).Append("</h3>");
                }

                continue;
            }

            if (line.Trim().Length == 0)
            {
                if (list != null && i + 1 < lines.Length && Bullet.IsMatch(lines[i + 1]))
                {
                    continue;   // a blank line inside a list keeps the list
                }

                CloseBlocks();
                continue;
            }

            Match status = statusWord.Length == 0 ? StatusLine.Match(line) : Match.Empty;
            if (status.Success)
            {
                statusWord = status.Groups["word"].Value.Trim();
                statusReason = Text(status.Groups["rest"].Value.Trim().TrimStart('—', '–', '-', ' '));
                continue;
            }

            if (line.TrimStart().StartsWith('|'))
            {
                string[] cells = Cells(line);
                if (!inTable)
                {
                    CloseBlocks();
                    bool hasHeader = i + 1 < lines.Length && TableSeparator.IsMatch(lines[i + 1]);
                    body.Append("<div class=\"tablewrap\"><table>");
                    if (hasHeader)
                    {
                        body.Append("<thead><tr>");
                        foreach (string cell in cells)
                        {
                            body.Append("<th>").Append(Text(cell)).Append("</th>");
                        }

                        body.Append("</tr></thead>");
                        i++;
                    }

                    body.Append("<tbody>");
                    inTable = true;
                    if (hasHeader)
                    {
                        continue;
                    }
                }

                if (Same(section, h.Risks))
                {
                    risks++;
                }

                body.Append("<tr>");
                foreach (string cell in cells)
                {
                    body.Append("<td>").Append(Text(cell)).Append("</td>");
                }

                body.Append("</tr>");
                continue;
            }

            Match bullet = Bullet.Match(line);
            if (bullet.Success)
            {
                string kind = bullet.Groups["n"].Success ? "ol" : "ul";
                if (list != kind)
                {
                    CloseBlocks();
                    body.Append('<').Append(kind).Append('>');
                    list = kind;
                }

                body.Append("<li>").Append(Text(bullet.Groups["text"].Value)).Append("</li>");
                continue;
            }

            CloseBlocks();
            body.Append("<p>").Append(Text(line.Trim())).Append("</p>");
        }

        CloseBlocks();
        if (sectionOpen)
        {
            body.Append("</section>");
        }

        // ===== The page =====
        TopicReport report = page.Report;
        int open = page.Tasks.Count(t => t.State != GroupReport.TaskDone);
        int overdue = page.Tasks.Count(t => t.State == GroupReport.TaskOverdue);
        string statusClass = report.Status is { Length: > 0 } s ? s : "none";
        string made = page.English
            ? report.MadeAt.ToString("MMMM d, yyyy, HH:mm", CultureInfo.GetCultureInfo("en-US"))
            : report.MadeAt.ToString("d MMMM yyyy, HH:mm", CultureInfo.GetCultureInfo("ru-RU"));
        string meta = made + " · " + Count(report.Meetings, page.English ? ["meeting", "meetings", "meetings"] : ["встреча", "встречи", "встреч"]) +
            (report.Documents > 0 ? " · " + Count(report.Documents, page.English ? ["document", "documents", "documents"] : ["материал", "материала", "материалов"]) : string.Empty);
        if (statusWord.Length == 0)
        {
            statusWord = report.Status switch
            {
                GroupReport.StatusOnTrack => page.English ? "On track" : "Идёт по плану",
                GroupReport.StatusAtRisk => page.English ? "At risk" : "Есть риски",
                GroupReport.StatusOffTrack => page.English ? "Off track" : "Отстаём",
                _ => string.Empty
            };
            statusReason = Esc(report.StatusReason);
        }

        var html = new StringBuilder(400_000);
        html.Append("<!DOCTYPE html>\n<html lang=\"").Append(page.English ? "en" : "ru").Append("\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("<meta name=\"generator\" content=\"Replio\">\n")
            .Append("<title>").Append(Esc(page.Group)).Append(" — ").Append(page.English ? "report" : "отчёт").Append("</title>\n<style>\n")
            .Append(FontFaces()).Append(Css).Append("</style>\n</head>\n<body>\n<div class=\"page\">\n");

        html.Append("<header class=\"top\"><div class=\"brand\"><span class=\"logo\"></span>Replio · ")
            .Append(page.English ? "Group report" : "Отчёт по группе").Append("</div>")
            .Append("<h1>").Append(Esc(page.Group)).Append("</h1>")
            .Append("<div class=\"meta\">").Append(Esc(meta)).Append("</div>");
        if (statusWord.Length > 0)
        {
            html.Append("<div class=\"status st-").Append(statusClass).Append("\"><span class=\"word\"><i></i>").Append(Esc(statusWord)).Append("</span>");
            if (statusReason.Length > 0)
            {
                html.Append("<span class=\"why\">").Append(statusReason).Append("</span>");
            }

            html.Append("</div>");
        }

        html.Append("<div class=\"kpis\">")
            .Append(Kpi(open, page.English ? "open tasks" : "открытых задач", string.Empty))
            .Append(Kpi(overdue, page.English ? "overdue" : "просрочено", overdue > 0 ? "bad" : string.Empty))
            .Append(Kpi(risks, page.English ? "risks" : "рисков", risks > 0 ? "warn" : string.Empty))
            .Append(Kpi(report.Unconfirmed, page.English ? "lines not confirmed by sources" : "строк не подтверждено источниками", report.Unconfirmed > 0 ? "warn" : string.Empty))
            .Append("</div></header>\n");

        if (toc.Count > 1)
        {
            html.Append("<nav class=\"toc\">");
            foreach ((string id, string title) in toc)
            {
                html.Append("<a href=\"#").Append(id).Append("\">").Append(Esc(title)).Append("</a>");
            }

            html.Append("</nav>\n");
        }

        html.Append("<main>").Append(body).Append("</main>\n");
        html.Append("<footer>").Append(page.English
                ? "Made in Replio · replio.ru. Click a source to see the line of the meeting or the document it comes from; lines marked «unconfirmed» have a number that was not found in their sources."
                : "Сделано в Replio · replio.ru. Нажмите на источник, чтобы увидеть строку встречи или материал, откуда взят факт; «не подтверждено» — в строке есть число, которого нет в её источниках.")
            .Append("</footer>\n</div>\n");
        html.Append("<div id=\"pop\" class=\"pop\" hidden><div class=\"pt\"></div><div class=\"pw\"></div><div class=\"px\"></div></div>\n");

        var quotes = refs.Select(q => new { t = q.Title, w = q.When, x = q.Text }).ToList();
        html.Append("<script>\nconst Q=").Append(JsonSerializer.Serialize(quotes)).Append(";\n").Append(Script).Append("</script>\n</body>\n</html>\n");
        return Encoding.UTF8.GetBytes(html.ToString());
    }

    private static string TasksBlock(GroupReportPage page, Func<string, string> reference)
    {
        bool en = page.English;
        IReadOnlyList<TopicReportTask> tasks = page.Tasks;
        var html = new StringBuilder();
        if (tasks.Count == 0)
        {
            return "<p class=\"muted\">" + (en ? "No tasks in the meetings' summaries." : "В итогах встреч задач нет.") + "</p>";
        }

        int overdue = tasks.Count(t => t.State == GroupReport.TaskOverdue);
        int open = tasks.Count(t => t.State == GroupReport.TaskOpen);
        int done = tasks.Count(t => t.State == GroupReport.TaskDone);
        html.Append("<div class=\"filters\"><div class=\"chips\" role=\"group\">")
            .Append(Chip("all", en ? "All" : "Все", tasks.Count, true))
            .Append(Chip(GroupReport.TaskOverdue, en ? "Overdue" : "Просрочено", overdue, false))
            .Append(Chip(GroupReport.TaskOpen, en ? "Open" : "В работе", open, false))
            .Append(Chip(GroupReport.TaskDone, en ? "Done" : "Сделано", done, false))
            .Append("</div><select id=\"owner\" aria-label=\"").Append(en ? "Owner" : "Кто").Append("\"><option value=\"\">")
            .Append(en ? "Everyone" : "Все исполнители").Append("</option>");
        foreach (string owner in tasks.Select(t => t.Owner.Trim()).Where(o => o.Length > 0).Distinct(StringComparer.CurrentCultureIgnoreCase)
                     .OrderBy(o => o, StringComparer.CurrentCultureIgnoreCase))
        {
            html.Append("<option>").Append(Esc(owner)).Append("</option>");
        }

        html.Append("</select><input id=\"q\" type=\"search\" placeholder=\"").Append(en ? "Search tasks" : "Поиск по задачам").Append("\"></div>");
        html.Append("<div class=\"tablewrap\"><table id=\"tasks\"><thead><tr><th>").Append(en ? "Task" : "Задача").Append("</th><th>")
            .Append(en ? "Owner" : "Кто").Append("</th><th>").Append(en ? "Due" : "Срок").Append("</th><th>")
            .Append(en ? "State" : "Состояние").Append("</th><th>").Append(en ? "Meeting" : "Встреча").Append("</th></tr></thead><tbody>");
        foreach (TopicReportTask task in tasks)
        {
            string state = task.State switch
            {
                GroupReport.TaskOverdue => en ? "Overdue" : "Просрочено",
                GroupReport.TaskDone => en ? "Done" : "Сделано",
                _ => en ? "Open" : "В работе"
            };
            string url = GroupReport.MeetingLink(task.SessionId);
            html.Append("<tr data-state=\"").Append(task.State).Append("\" data-owner=\"").Append(Esc(task.Owner.Trim())).Append("\"><td>")
                .Append(Esc(task.Text)).Append("</td><td>").Append(Esc(task.Owner.Length > 0 ? task.Owner : "—")).Append("</td><td class=\"nowrap\">")
                .Append(Esc(task.Due.Length > 0 ? task.Due : "—")).Append("</td><td><span class=\"tag t-").Append(task.State).Append("\">")
                .Append(state).Append("</span></td><td><button class=\"ref\" data-q=\"").Append(reference(url)).Append("\">")
                .Append(Esc(GroupReport.ShortDate(task.SessionDate, en))).Append("</button></td></tr>");
        }

        html.Append("</tbody></table></div><p id=\"none\" class=\"muted\" hidden>").Append(en ? "No tasks match the filter." : "Нет задач по этому фильтру.").Append("</p>");
        return html.ToString();
    }

    private static string Chip(string state, string title, int count, bool on) =>
        "<button class=\"chip" + (on ? " on" : string.Empty) + "\" data-state=\"" + state + "\">" + title + " <b>" + count.ToString(CultureInfo.InvariantCulture) + "</b></button>";

    private static string Kpi(int value, string label, string kind) =>
        "<div class=\"kpi " + kind + "\"><b>" + value.ToString(CultureInfo.InvariantCulture) + "</b><span>" + Esc(label) + "</span></div>";

    /// <summary>Links, **bold**, *italic*, `code`; «*не подтверждено*» becomes a mark; Replio's links become source buttons.</summary>
    private static string InlineHtml(string text, bool english, Func<string, string> reference)
    {
        text = RefGroup.Replace(text, m => RefComma.Replace(m.Groups[1].Value.Trim(), " "));
        var html = new StringBuilder();
        int position = 0;
        foreach (Match match in Inline.Matches(text))
        {
            html.Append(Esc(text[position..match.Index]));
            if (match.Groups["url"].Success)
            {
                string url = match.Groups["url"].Value;
                string label = match.Groups["ltext"].Value;
                if (url.StartsWith("replio://", StringComparison.OrdinalIgnoreCase))
                {
                    html.Append("<button class=\"ref\" data-q=\"").Append(reference(url)).Append("\">").Append(Esc(label)).Append("</button>");
                }
                else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    html.Append("<a href=\"").Append(Esc(url)).Append("\" target=\"_blank\" rel=\"noopener\">").Append(Esc(label)).Append("</a>");
                }
                else
                {
                    html.Append(Esc(label));
                }
            }
            else if (match.Groups["bold"].Success)
            {
                html.Append("<strong>").Append(Esc(match.Groups["bold"].Value)).Append("</strong>");
            }
            else if (match.Groups["code"].Success)
            {
                html.Append("<code>").Append(Esc(match.Groups["code"].Value)).Append("</code>");
            }
            else
            {
                string em = match.Groups["em"].Value;
                bool unconfirmed = em is "не подтверждено" or "unconfirmed";
                html.Append(unconfirmed
                    ? "<span class=\"uncf\" title=\"" + (english ? "A number of this line was not found in its sources" : "Числа из этой строки нет в её источниках") + "\">" + Esc(em) + "</span>"
                    : "<em>" + Esc(em) + "</em>");
            }

            position = match.Index + match.Length;
        }

        html.Append(Esc(text[position..]));
        return html.ToString();
    }

    private static string[] Cells(string row)
    {
        string trimmed = row.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.EndsWith('|'))
        {
            trimmed = trimmed[..^1];
        }

        return trimmed.Split('|').Select(c => c.Trim()).ToArray();
    }

    private static string Count(int n, string[] forms)
    {
        int mod10 = n % 10;
        int mod100 = n % 100;
        string form = forms[0] == "meeting" || forms[0] == "document"
            ? (n == 1 ? forms[0] : forms[1])
            : mod10 == 1 && mod100 != 11 ? forms[0] : mod10 is >= 2 and <= 4 && mod100 is < 12 or > 14 ? forms[1] : forms[2];
        return n.ToString(CultureInfo.InvariantCulture) + " " + form;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b, StringComparison.OrdinalIgnoreCase);

    private static string Esc(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    private static string FontFaces()
    {
        try
        {
            string regular = Convert.ToBase64String(SessionExport.Font("Manrope-Regular.ttf"));
            string bold = Convert.ToBase64String(SessionExport.Font("Manrope-Bold.ttf"));
            return "@font-face{font-family:'Manrope';font-weight:400;src:url(data:font/ttf;base64," + regular + ") format('truetype');}\n" +
                "@font-face{font-family:'Manrope';font-weight:700;src:url(data:font/ttf;base64," + bold + ") format('truetype');}\n";
        }
        catch (Exception)
        {
            return string.Empty;   // the system's font then
        }
    }

    private const string Css = """
        :root{--bg:#F4F6F8;--card:#FFFFFF;--text:#141920;--muted:#5D6774;--line:#E2E7ED;--accent:#0C9F78;--accent-bg:#DDF8EE;
        --green:#14965F;--green-bg:#E1F6EA;--amber:#B57A00;--amber-bg:#FFF2D6;--red:#C93C3C;--red-bg:#FDE4E4;}
        *{box-sizing:border-box}
        html{scroll-behavior:smooth}
        body{margin:0;background:var(--bg);color:var(--text);font:15px/1.55 'Manrope','Segoe UI',system-ui,-apple-system,sans-serif;-webkit-font-smoothing:antialiased}
        .page{max-width:1040px;margin:0 auto;padding:32px 20px 48px}
        .top{background:var(--card);border:1px solid var(--line);border-radius:20px;padding:26px 28px 22px}
        .brand{display:flex;align-items:center;gap:8px;color:var(--muted);font-size:13px;font-weight:700;letter-spacing:.02em}
        .logo{width:18px;height:18px;border-radius:6px;background:linear-gradient(135deg,#5EF0C1,#0C9F78)}
        h1{margin:8px 0 2px;font-size:30px;line-height:1.2;font-weight:700}
        .meta{color:var(--muted);font-size:14px}
        .status{display:flex;flex-wrap:wrap;align-items:baseline;gap:10px;margin-top:16px;padding:12px 16px;border-radius:14px;background:#F1F3F6}
        .status .word{display:inline-flex;align-items:center;gap:8px;font-weight:700;font-size:16px;white-space:nowrap}
        .status .word i{width:10px;height:10px;border-radius:50%;background:var(--muted);display:inline-block}
        .status .why{color:var(--text)}
        .st-on_track{background:var(--green-bg)}.st-on_track .word{color:var(--green)}.st-on_track .word i{background:var(--green)}
        .st-at_risk{background:var(--amber-bg)}.st-at_risk .word{color:var(--amber)}.st-at_risk .word i{background:var(--amber)}
        .st-off_track{background:var(--red-bg)}.st-off_track .word{color:var(--red)}.st-off_track .word i{background:var(--red)}
        .kpis{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:10px;margin-top:14px}
        .kpi{border:1px solid var(--line);border-radius:14px;padding:10px 14px}
        .kpi b{display:block;font-size:24px;line-height:1.2}
        .kpi span{color:var(--muted);font-size:13px}
        .kpi.bad b{color:var(--red)}.kpi.warn b{color:var(--amber)}
        .toc{position:sticky;top:0;z-index:5;display:flex;flex-wrap:wrap;gap:6px;padding:12px 0;background:var(--bg)}
        .toc a{padding:6px 12px;border-radius:999px;background:var(--card);border:1px solid var(--line);color:var(--text);text-decoration:none;font-size:13px;font-weight:700}
        .toc a:hover{border-color:var(--accent);color:var(--accent)}
        .card{background:var(--card);border:1px solid var(--line);border-radius:20px;padding:20px 26px;margin-top:14px;scroll-margin-top:64px}
        h2{margin:0 0 10px;font-size:19px;font-weight:700}
        h3{margin:14px 0 6px;font-size:16px}
        p{margin:6px 0}
        ul,ol{margin:6px 0;padding-left:22px}
        li{margin:5px 0}
        strong{font-weight:700}
        code{font-family:Consolas,Menlo,monospace;font-size:13px;background:#F1F3F6;padding:1px 5px;border-radius:5px}
        a{color:var(--accent)}
        .muted{color:var(--muted)}
        .tablewrap{overflow-x:auto;margin:8px 0}
        table{width:100%;border-collapse:collapse;font-size:14px}
        th{text-align:left;color:var(--muted);font-weight:700;font-size:12px;text-transform:uppercase;letter-spacing:.03em;padding:8px 10px;border-bottom:1px solid var(--line)}
        td{padding:9px 10px;border-bottom:1px solid var(--line);vertical-align:top}
        tr:last-child td{border-bottom:none}
        .nowrap{white-space:nowrap}
        .ref{font:inherit;font-size:12px;font-weight:700;color:var(--accent);background:var(--accent-bg);border:none;border-radius:999px;padding:1px 9px;margin:0 2px;cursor:pointer;white-space:nowrap}
        .ref:hover,.ref:focus-visible{background:var(--accent);color:#fff;outline:none}
        .uncf{display:inline-block;font-size:12px;font-weight:700;color:var(--amber);background:var(--amber-bg);border-radius:999px;padding:1px 9px;white-space:nowrap}
        .tag{display:inline-block;font-size:12px;font-weight:700;border-radius:999px;padding:2px 10px;white-space:nowrap;background:#EEF1F4;color:var(--muted)}
        .t-overdue{background:var(--red-bg);color:var(--red)}.t-done{background:var(--green-bg);color:var(--green)}.t-open{background:#E6F0FF;color:#2F62C9}
        tr[data-state=done] td:first-child{color:var(--muted);text-decoration:line-through;text-decoration-color:#B9C1CB}
        .filters{display:flex;flex-wrap:wrap;gap:8px;align-items:center;margin:4px 0 6px}
        .chips{display:flex;flex-wrap:wrap;gap:6px}
        .chip{font:inherit;font-size:13px;font-weight:700;padding:6px 12px;border-radius:999px;border:1px solid var(--line);background:var(--card);color:var(--text);cursor:pointer}
        .chip b{color:var(--muted);font-weight:700;margin-left:2px}
        .chip.on{background:var(--text);border-color:var(--text);color:#fff}.chip.on b{color:#C9D1DA}
        select,input[type=search]{font:inherit;font-size:13px;padding:6px 10px;border:1px solid var(--line);border-radius:10px;background:var(--card);color:var(--text)}
        input[type=search]{flex:1;min-width:160px}
        .pop{position:absolute;z-index:20;max-width:420px;background:#141920;color:#F2F5F8;border-radius:14px;padding:12px 14px;box-shadow:0 12px 32px rgba(20,25,32,.25);font-size:14px}
        .pop .pt{font-weight:700}.pop .pw{color:#9FB0C0;font-size:12px;margin-top:2px}.pop .px{margin-top:8px;white-space:pre-wrap}
        .pop .px:empty,.pop .pw:empty{display:none}
        footer{color:var(--muted);font-size:12px;margin-top:22px;text-align:center}
        @media (max-width:720px){.kpis{grid-template-columns:repeat(2,minmax(0,1fr))}h1{font-size:24px}.card,.top{padding:16px}}
        @media print{body{background:#fff;font-size:12px}.page{max-width:none;padding:0}.toc,.filters,#pop{display:none!important}
        .card,.top{border:none;border-radius:0;padding:8px 0;margin-top:8px;break-inside:auto}.ref{background:none;padding:0;color:var(--accent)}
        tr{break-inside:avoid}tr[hidden]{display:table-row!important}}

        """;

    private const string Script = """
        (function(){
        const pop=document.getElementById('pop');
        function show(btn){const q=Q[+btn.dataset.q];if(!q||!(q.t||q.x)){pop.hidden=true;return;}
        pop.querySelector('.pt').textContent=q.t;pop.querySelector('.pw').textContent=q.w;pop.querySelector('.px').textContent=q.x;
        pop.hidden=false;const r=btn.getBoundingClientRect();const w=document.documentElement.clientWidth;
        let left=window.scrollX+r.left;left=Math.min(left,window.scrollX+w-pop.offsetWidth-12);
        pop.style.left=Math.max(window.scrollX+12,left)+'px';pop.style.top=(window.scrollY+r.bottom+8)+'px';}
        document.addEventListener('click',function(e){const b=e.target.closest('.ref');if(b){e.preventDefault();show(b);return;}
        if(!e.target.closest('#pop'))pop.hidden=true;});
        document.addEventListener('keydown',function(e){if(e.key==='Escape')pop.hidden=true;});
        const table=document.getElementById('tasks');if(!table)return;
        const rows=Array.from(table.tBodies[0].rows);const owner=document.getElementById('owner');const q=document.getElementById('q');
        const none=document.getElementById('none');let state='all';
        function apply(){const o=owner.value;const s=q.value.trim().toLowerCase();let n=0;
        rows.forEach(function(r){const ok=(state==='all'||r.dataset.state===state)&&(!o||r.dataset.owner===o)&&(!s||r.textContent.toLowerCase().indexOf(s)>=0);
        r.hidden=!ok;if(ok)n++;});none.hidden=n>0;}
        document.querySelectorAll('.chip').forEach(function(c){c.addEventListener('click',function(){
        document.querySelectorAll('.chip').forEach(function(x){x.classList.toggle('on',x===c);});state=c.dataset.state;apply();});});
        owner.addEventListener('change',apply);q.addEventListener('input',apply);
        })();

        """;
}
