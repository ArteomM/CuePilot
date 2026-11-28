using System.Globalization;
using System.Text;
using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

/// <summary>
/// The home screen's «Вопросы» (a question about all meetings) and «Итоги дня» (one summary of a day's meetings).
/// </summary>
public partial class ConversationAssistService
{
    /// <summary>Words that say nothing about which meeting is meant.</summary>
    private static readonly HashSet<string> QuestionStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "что", "как", "где", "когда", "кто", "кого", "кому", "чем", "чём", "почему", "зачем", "какой", "какая", "какие", "каких",
        "какое", "который", "которые", "это", "этот", "эта", "эти", "того", "тот", "так", "там", "тут", "был", "была", "были",
        "было", "будет", "будут", "есть", "нет", "мне", "меня", "нам", "нас", "вам", "вас", "его", "её", "они", "она", "оно",
        "мой", "моя", "мои", "наш", "наша", "наши", "все", "всё", "всех", "про", "для", "или", "при", "над", "под", "без",
        "после", "перед", "между", "уже", "ещё", "еще", "очень", "можно", "нужно", "надо", "говорили", "сказал", "сказала",
        "сказали", "обсуждали", "встреча", "встрече", "встречи", "встреч", "созвон", "разговор",
        "what", "when", "where", "who", "how", "why", "the", "and", "for", "with", "about", "did", "does", "was", "were",
        "meeting", "meetings", "call"
    };

    /// <summary>
    /// A question about everything recorded: every meeting is listed in a short catalogue (date, group, title), and the
    /// ones whose words match the question best (plus the newest) come with their summaries and the matching lines.
    /// </summary>
    public async Task<AssistResult> AskHistoryAsync(
        IReadOnlyList<SessionSummary> sessions,
        IReadOnlyDictionary<string, string> groupNames,
        IReadOnlyList<TopicQuestionEntry> history,
        string question,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        const int catalogueSize = 250;
        const int detailedSessions = 14;
        const int newestAlways = 3;
        const int withLines = 5;
        const int maxContextChars = 60000;

        List<SessionSummary> newestFirst = sessions.OrderByDescending(s => s.StartedAt).ToList();
        string[] tokens = TokenizeQuery(question)
            .Where(t => !QuestionStopWords.Contains(t))
            .Select(Stem)
            .Where(t => t.Length >= 3)
            .ToArray();

        var scores = new Dictionary<SessionSummary, int>();
        foreach (SessionSummary session in newestFirst)
        {
            scores[session] = tokens.Length == 0 ? 0 : MatchScore(session, groupNames, tokens);
        }

        List<SessionSummary> picked = newestFirst.Take(newestAlways)
            .Concat(newestFirst.Where(s => scores[s] > 0).OrderByDescending(s => scores[s]).ThenByDescending(s => s.StartedAt))
            .Distinct()
            .Take(detailedSessions)
            .ToList();
        var linesFor = new HashSet<SessionSummary>(picked.Where(s => scores[s] > 0).OrderByDescending(s => scores[s]).Take(withLines));

        var catalogue = new StringBuilder();
        for (int i = 0; i < newestFirst.Count && i < catalogueSize; i++)
        {
            SessionSummary session = newestFirst[i];
            catalogue.Append("[S").Append(i + 1).Append("] ").Append(session.StartedAt.ToString("yyyy-MM-dd ddd HH:mm", CultureInfo.InvariantCulture))
                .Append(" · ").Append(GroupOf(session, groupNames)).Append(" · ").AppendLine(session.Title);
        }

        var context = new StringBuilder();
        foreach (SessionSummary session in picked.OrderByDescending(s => s.StartedAt))
        {
            if (context.Length > maxContextChars)
            {
                break;
            }

            int number = newestFirst.IndexOf(session) + 1;
            context.Append("### [S").Append(number).Append("] ").Append(session.Title)
                .Append(" (").Append(session.StartedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                .Append(", ").Append(GroupOf(session, groupNames)).AppendLine(")");
            if (!string.IsNullOrWhiteSpace(session.SummaryText))
            {
                context.AppendLine("Summary:").AppendLine(Cap(SessionScreenshots.StripLinks(session.SummaryText), 3500));
            }

            if (linesFor.Contains(session) || string.IsNullOrWhiteSpace(session.SummaryText))
            {
                context.AppendLine("Transcript excerpts:").AppendLine(BuildTranscriptContext(session, question, 40).TrimEnd());
            }

            context.AppendLine();
        }

        var dialog = new StringBuilder();
        foreach (TopicQuestionEntry entry in history.TakeLast(3))
        {
            dialog.Append("Q: ").AppendLine(entry.Question.Trim());
            dialog.Append("A: ").AppendLine(Cap(entry.Answer.Trim(), 1500));
            dialog.AppendLine();
        }

        bool english = IsEnglish(options.Settings);
        string clarifyHeading = english ? "To clarify" : "Что уточнить";
        string systemPrompt =
            "You answer questions about everything the user recorded: their meetings and calls, using only the data provided. " +
            "Meetings are numbered [S1], [S2], … newest first. The catalogue lists every meeting with its date, group and title; " +
            "the meetings whose content is given are those most related to the question plus the newest ones. " +
            "If the question is about meetings whose content is not given (e.g. a date or a title from the catalogue), answer from the catalogue and say that the details are in those meetings. " +
            "Keep names, numbers and terminology exactly as given. Do not invent facts; if the data does not answer the question, say so. " +
            (english ? "Write in English." : "Write in Russian.");
        string fullPrompt =
            $"Today: {DateTime.Now.ToString("yyyy-MM-dd ddd HH:mm", CultureInfo.InvariantCulture)}\n" +
            $"Meetings recorded: {newestFirst.Count}\n\n" +
            "Catalogue (newest first):\n" + (catalogue.Length > 0 ? catalogue.ToString() : "(no meetings)\n") + "\n" +
            "Meetings related to the question:\n" + (context.Length > 0 ? context.ToString() : "(none)\n") + "\n" +
            (dialog.Length > 0 ? "Earlier questions in this dialog (for context only):\n" + dialog + "\n" : string.Empty) +
            $"Question: {question.Trim()}\n\n" +
            "Answer format:\n" +
            "1. A direct answer first (2-6 sentences or a short list), reflecting the latest state. After each fact add its source as (S<n>, <date>).\n" +
            "2. If the answer depends on facts that are missing or unclear, add a short section \"## " + clarifyHeading + "\". Omit it otherwise.\n" +
            "No preamble, plain Markdown, bullets <= 35 words.";

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Analysis, systemPrompt, fullPrompt, [], cancellationToken);
        return AssistResult.From(response, response.Text.Trim());
    }

    /// <summary>«Итоги дня»: what the day's meetings came to, the decisions, who promised what, and what is still open.</summary>
    public async Task<AssistResult> BuildDayDigestAsync(
        DateTime day,
        IReadOnlyList<SessionSummary> sessions,
        IReadOnlyDictionary<string, string> groupNames,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        const int maxContextChars = 60000;
        List<SessionSummary> ordered = sessions.OrderBy(s => s.StartedAt).ToList();
        int perMeeting = Math.Max(2500, maxContextChars / Math.Max(1, ordered.Count));
        var context = new StringBuilder();
        foreach (SessionSummary session in ordered)
        {
            string body = string.IsNullOrWhiteSpace(session.SummaryText)
                ? BuildTranscriptContext(session, null, 80)
                : SessionScreenshots.StripLinks(session.SummaryText);
            context.Append("### ").Append(session.StartedAt.ToString("HH:mm", CultureInfo.InvariantCulture)).Append(" «").Append(session.Title)
                .Append("» (").Append(GroupOf(session, groupNames)).AppendLine(")");
            context.AppendLine(Cap(body.Trim(), perMeeting)).AppendLine();
        }

        bool english = IsEnglish(options.Settings);
        string[] headings = english
            ? ["## The day in brief", "## Decisions", "## Tasks and promises", "## Open questions and risks", "## Meetings"]
            : ["## Главное за день", "## Решения", "## Задачи и обещания", "## Открытые вопросы и риски", "## Встречи дня"];
        string systemPrompt =
            "You write a short end-of-day summary of the user's meetings and calls from their summaries. " +
            "Be factual and terse; keep names, numbers, dates and terminology exactly as given; do not invent anything. " +
            (english ? "Write in English." : "Write in Russian.");
        string fullPrompt =
            $"Day: {day.ToString("yyyy-MM-dd dddd", CultureInfo.InvariantCulture)}\n" +
            $"Meetings: {ordered.Count}\n\n" +
            context + "\n" +
            "Write Markdown with exactly these sections, in this order:\n" +
            headings[0] + " — 3-6 bullets: what the day came to, across meetings (the most important first).\n" +
            headings[1] + " — the decisions made, one bullet each, with the meeting in brackets.\n" +
            headings[2] + " — every task and promise as \"- <what> **(Ответственный: <who>, Срок: <when>)**\" " +
            "(omit the parts that were not said), then the meeting in brackets.\n" +
            headings[3] + " — what is still unclear, disputed or at risk; omit the section when there is nothing.\n" +
            headings[4] + " — one bullet per meeting: \"<HH:mm> «<title>» — <one line on what it was about>\".\n" +
            "Write \"*Нет*\" under a section (except the open questions) that has nothing. No preamble, bullets <= 30 words.";

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Analysis, systemPrompt, fullPrompt, [], cancellationToken);
        return AssistResult.From(response, response.Text.Trim());
    }

    private static string GroupOf(SessionSummary session, IReadOnlyDictionary<string, string> groupNames) =>
        !string.IsNullOrEmpty(session.TopicId) && groupNames.TryGetValue(session.TopicId, out string? name) ? name : "—";

    /// <summary>How well a meeting matches the question's words: the title counts most, then the summary, then what was said.</summary>
    private static int MatchScore(SessionSummary session, IReadOnlyDictionary<string, string> groupNames, string[] tokens)
    {
        string title = session.Title + " " + GroupOf(session, groupNames) + " " + session.Comment;
        string summary = session.SummaryText ?? string.Empty;
        int score = 0;
        foreach (string token in tokens)
        {
            if (title.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                score += 4;
            }

            if (summary.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                score += 3;
            }
            else if (session.Transcript.Any(line => !line.IsMarker && line.Text.Contains(token, StringComparison.OrdinalIgnoreCase)))
            {
                score += 1;
            }
        }

        return score;
    }
}
