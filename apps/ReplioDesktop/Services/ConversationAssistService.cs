using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net.Http;
using System.IO;
using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

public partial class ConversationAssistService
{
    public const string SummaryActionItemsHeading = "## Задачи";
    public const string SummaryHighlightsHeading = "## Ключевые моменты";
    public const string SummaryParticipantsHeading = "## Участники";
    /// <summary>The block of moments marked «Важно» during the meeting (MainViewModel.Marks.cs); first in the summary.</summary>
    public const string SummaryMarksHeading = "## Отмечено важным";

    private static readonly (string English, string Russian)[] LegacySummaryHeadings =
    [
        ("## Action Items", SummaryActionItemsHeading),
        ("## Conversation Highlights", SummaryHighlightsHeading),
        ("## Participant Notes", SummaryParticipantsHeading),
        (SessionScreenshots.SummaryHeadingEnglish, SessionScreenshots.SummaryHeading),
        ("## Marked as important", SummaryMarksHeading)
    ];

    // «[важно 2]» the model may leave in the text: the block already names the moment by its time.
    private static readonly Regex MarkMarker = new(@"[ \t]*\[(?:важно|important)\s*\d{1,3}\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly OpenAiAssistClient _openAiClient;
    private static readonly HttpClient WebHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(4)
    };

    public ConversationAssistService(OpenAiAssistClient openAiClient)
    {
        _openAiClient = openAiClient;
    }

    /// <param name="lookUpWeb">
    /// Look the request up on the web too: only for a short question the user typed. «Что мне сказать», «Короче» with
    /// the hint to shorten and the automatic hint are not search queries, and the lookup holds a live hint up to 4 s.
    /// </param>
    public async Task<AssistResult> BuildWhatShouldISayAsync(
        SessionSummary session,
        string userPrompt,
        AssistOptions options,
        CancellationToken cancellationToken = default,
        bool lookUpWeb = true)
    {
        bool smartModeEnabled = options.SmartModeEnabled;
        AppSettings settings = options.Settings;

        string transcriptContext = BuildTranscriptContext(session, userPrompt, 26);
        string webContext = lookUpWeb && userPrompt.Length <= 80 ? await BuildWebContextAsync(userPrompt, cancellationToken) : NoWebContext;
        string visualContext = BuildVisualContext(session, settings, out List<AssistImageInput> images);
        string systemPrompt = HintSystemPrompt(
            options,
            "You are a meeting copilot assistant. Answer the user's question from the meeting itself (the transcript, the group notes, the screenshots)" +
            (IsEmptyContext(webContext) ? string.Empty : ", and from the web notes when they help") +
            ". Think carefully and return only the final answer.");
        string fullPrompt =
            $"Session title: {session.Title}\n" +
            MeetingTypeLine(options) +
            $"User request: {userPrompt}\n" +
            $"Transcript context:\n{transcriptContext}\n\n" +
            TopicHintContext.PromptBlock(options.TopicContext) +
            ContextBlock("Visual context", visualContext) +
            ContextBlock("Web notes", webContext) +
            "Rules: 2-4 short sentences max, answer only in Russian, no markdown, no hallucinations. " +
            ServiceNotesRule;

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Fast, systemPrompt, fullPrompt, images, cancellationToken);
        return AssistResult.From(response, LimitSentenceCount(WithoutServiceNotes(response.Text), 3));
    }

    /// <summary>Ready-to-say phrases for the user's next turn, based on the latest remarks.</summary>
    public async Task<AssistResult> BuildReplySuggestionAsync(
        SessionSummary session,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        bool smartModeEnabled = options.SmartModeEnabled;
        AppSettings settings = options.Settings;

        string transcriptContext = BuildTranscriptContext(session, null, 20);
        string visualContext = BuildVisualContext(session, settings, out List<AssistImageInput> images);
        string systemPrompt = HintSystemPrompt(
            options,
            "You are a live meeting copilot. Suggest what the user should say right now.");
        string fullPrompt =
            $"Session title: {session.Title}\n" +
            $"User is speaker \"{settings.MicParticipantName}\" (MIC), the other side is \"{(string.IsNullOrWhiteSpace(session.InterlocutorName) ? settings.SystemParticipantName : session.InterlocutorName)}\" (SYSTEM).\n" +
            $"Transcript context (latest lines last):\n{transcriptContext}\n\n" +
            TopicHintContext.PromptBlock(options.TopicContext) +
            ContextBlock("Visual context", visualContext) +
            "Task: react to the latest remarks of the other side and give the user a reply to say out loud now. " +
            (string.IsNullOrWhiteSpace(options.ReplyLanguage)
                ? "Return 1-2 short variants in Russian, each on its own line starting with \"- \", "
                // «Суфлёр»: the reply is said in the other side's language; the Russian line under it is for the user.
                : $"Return 1-2 short variants in {options.ReplyLanguage}, each on its own line starting with \"- \", " +
                  "and right under each variant a line starting with \"↳ \" with its Russian translation; ") +
            "each up to 2 sentences, in first person, natural spoken language, no markdown headers, no explanations. " +
            "If the context is too thin, suggest a polite clarifying reply. " +
            ServiceNotesRule;

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Fast, systemPrompt, fullPrompt, images, cancellationToken);
        return AssistResult.From(response, WithoutServiceNotes(response.Text).Trim());
    }

    public async Task<AssistResult> BuildNextQuestionSuggestionAsync(
        SessionSummary session,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        bool smartModeEnabled = options.SmartModeEnabled;
        AppSettings settings = options.Settings;

        string transcriptContext = BuildTranscriptContext(session, null, 20);
        string webContext = await BuildWebContextAsync(session.Title, cancellationToken);
        string visualContext = BuildVisualContext(session, settings, out List<AssistImageInput> images);
        string systemPrompt = HintSystemPrompt(
            options,
            "You are a meeting copilot. Generate one high-value next clarifying question based on conversation context.");
        string fullPrompt =
            $"Session title: {session.Title}\n" +
            $"Transcript context:\n{transcriptContext}\n\n" +
            TopicHintContext.PromptBlock(options.TopicContext) +
            ContextBlock("Visual context", visualContext) +
            ContextBlock("Web notes", webContext) +
            "Return exactly one question in Russian, no markdown. " +
            "Do not ask about what the group context already settles; prefer open points from earlier meetings when they fit. " +
            ServiceNotesRule;

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Fast, systemPrompt, fullPrompt, images, cancellationToken);
        return AssistResult.From(response, NormalizeSingleQuestion(WithoutServiceNotes(response.Text)));
    }

    public async Task<AssistResult> BuildFollowUpQuestionsAsync(
        SessionSummary session,
        string userPrompt,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        bool smartModeEnabled = options.SmartModeEnabled;
        AppSettings settings = options.Settings;

        string transcriptContext = BuildTranscriptContext(session, userPrompt, 18);
        string visualContext = BuildVisualContext(session, settings, out List<AssistImageInput> images);
        string systemPrompt = HintSystemPrompt(
            options,
            "You are a meeting copilot. Generate only clarifying follow-up questions grounded in the latest transcript context.");
        string fullPrompt =
            $"Session title: {session.Title}\n" +
            $"Current request: {userPrompt}\n" +
            $"Recent transcript context:\n{transcriptContext}\n\n" +
            TopicHintContext.PromptBlock(options.TopicContext) +
            $"Visual context:\n{visualContext}\n\n" +
            "Output exactly 3 to 5 questions. No answers. No markdown headers.";

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Fast, systemPrompt, fullPrompt, images, cancellationToken);
        return AssistResult.From(response, NormalizeQuestionList(response.Text));
    }

    public async Task<AssistResult> BuildRecapAsync(
        SessionSummary session,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        bool smartModeEnabled = options.SmartModeEnabled;
        AppSettings settings = options.Settings;

        string transcriptContext = BuildTranscriptContext(session, null, 24);
        string visualContext = BuildVisualContext(session, settings, out List<AssistImageInput> images);
        string systemPrompt = HintSystemPrompt(
            options,
            "You are a meeting copilot. Produce a compact, high-fidelity recap of the latest discussion.");
        string fullPrompt =
            $"Session title: {session.Title}\n" +
            $"Transcript context:\n{transcriptContext}\n\n" +
            $"Visual context:\n{visualContext}\n\n" +
            "Output a single recap up to 70 words, factual and concise, no markdown. " +
            "Write in Russian language.";

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Fast, systemPrompt, fullPrompt, images, cancellationToken);
        return AssistResult.From(response, LimitWords(response.Text, 70));
    }

    public async Task<AssistResult> BuildSessionSummaryAsync(
        SessionSummary session,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        bool smartModeEnabled = options.SmartModeEnabled;
        AppSettings settings = options.Settings;

        string transcriptContext = BuildSummaryTranscriptContext(session);
        List<SessionTranscriptItem> marks = session.Transcript.Where(line => line.IsMark).ToList();
        string visualContext = BuildVisualContext(session, settings, out List<AssistImageInput> images);
        string systemPrompt = ReportSystemPrompt(
            options,
            "You are an AI tasked with creating a concise, structured summary of a meeting based on its raw transcript. " +
            "Use Russian language. Be factual, neutral, terse. Do not add filler phrases, opinions, or extra commentary. " +
            "Preserve terminology and proper nouns exactly as in transcript. Output only the formatted summary.");
        string smartHint = smartModeEnabled
            ? "Smart mode is enabled: increase extraction quality for topic shifts, decisions, and explicit tasks."
            : "Normal mode: keep extraction concise and deterministic.";
        string fullPrompt =
            "You are an AI assistant tasked with creating a concise, structured summary of a meeting from its transcript. " +
            "The transcript is provided below in the format \"SPEAKER_NAME: text\". Perform the following:\n\n" +
            "1. Identify all explicit action items. For each item extract:\n" +
            "   - What needs to be done\n" +
            "   - Who is responsible (if mentioned)\n" +
            "   - Any deadline or condition (if mentioned)\n" +
            "   Format each item as: \"- <description> **(Ответственный: <Name>, Срок: <date/condition>)**\". " +
            "If no responsible person or deadline is given, omit that part.\n\n" +
            "2. Determine the main topics of the conversation. For each topic, select the most informative 1-2 sentences that capture the essence of the discussion.\n\n" +
            "3. Detect any turning points or notable shifts in the conversation (e.g., change of subject, clarification, decision).\n\n" +
            "4. Produce the final summary in exactly the following Markdown structure (keep the headings exactly as written):\n\n" +
            MarksFormat(marks) +
            SummaryActionItemsHeading + "\n" +
            "- ...\n\n" +
            SummaryHighlightsHeading + "\n" +
            "- <Тема 1>: <ключевые предложения>\n" +
            "- <Тема 2>: <ключевые предложения>\n" +
            "- ...\n\n" +
            SummaryParticipantsHeading + "\n" +
            "- <Name>: <main тезисы этого участника>\n" +
            "- ...\n\n" +
            SummaryFormatBlock(options) +
            "Requirements:\n" +
            "- Write in Russian.\n" +
            "- Use a neutral, factual tone; no personal opinions.\n" +
            "- Keep each bullet <= 30 words.\n" +
            "- Preserve speaker names exactly as given in transcript.\n" +
            "- Preserve proper nouns and specific terminology as they appear in the transcript.\n" +
            "- If the transcript contains nonsensical or unintelligible sections, note this briefly in the highlights (e.g., \"Некоторая часть реплик была бессвязной\").\n" +
            "- If no explicit action items are found, write \"*Нет явных действий*\" under the \"" + SummaryActionItemsHeading + "\" section.\n" +
            (session.Screenshots.Count > 0
                ? "- Transcript lines that start with a marker like [снимок 2] are screenshots the user took at that moment. " +
                  "When a bullet is about what was on the screen then, end that bullet with the same marker, e.g. \"[снимок 2]\". " +
                  "Use only markers that appear in the transcript; do not add a separate screenshots section.\n"
                : string.Empty) +
            MarksRules(marks) +
            $"- Mode note: {smartHint}\n\n" +
            $"Visual context:\n{visualContext}\n\n" +
            "Transcript:\n" +
            transcriptContext + "\n\n" +
            "Generate only the formatted summary; do not add any explanations or pre-amble.";

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Analysis, systemPrompt, fullPrompt, images, cancellationToken);
        string text = EnsureSummaryStructure(response.Text);
        if (marks.Count > 0)
        {
            text = MarkMarker.Replace(text, string.Empty);
        }

        return AssistResult.From(response, SessionScreenshots.ApplyToSummary(text, session.Screenshots));
    }

    /// <summary>
    /// «Ещё итоги»: the meeting summarised by a template (MeetingPresets): the template's sections and the tasks, nothing
    /// else, so a lecture is not squeezed into the sections of a sale. The main summary is not touched.
    /// </summary>
    public async Task<AssistResult> BuildTemplateSummaryAsync(
        SessionSummary session,
        AssistOptions options,
        string templateName,
        string templateSections,
        CancellationToken cancellationToken = default)
    {
        string transcriptContext = BuildSummaryTranscriptContext(session);
        List<SessionTranscriptItem> marks = session.Transcript.Where(line => line.IsMark).ToList();
        string visualContext = BuildVisualContext(session, options.Settings, out List<AssistImageInput> images);
        // The template, not the group's meeting type, says what kind of meeting this is.
        string systemPrompt =
            "You are an AI tasked with writing a structured summary of a meeting by a given template, based on its raw transcript. " +
            "Use Russian language. Be factual, neutral, terse. Preserve terminology and proper nouns exactly as in transcript. " +
            $"Output only the formatted summary.\nMeeting type: {templateName}.";
        string fullPrompt =
            $"Template: {templateName}\n" +
            "The transcript is provided below in the format \"SPEAKER_NAME: text\". " +
            "Write the summary in Markdown with these sections, in this order. Make each section a \"## \" heading in Russian " +
            "named as in the template, with short bullets (<= 30 words each) filled only from the transcript; write \"*Нет данных*\" " +
            "under a section the meeting said nothing about:\n" +
            MarksFormat(marks) +
            templateSections.Trim() + "\n" +
            SummaryActionItemsHeading.TrimStart('#', ' ') + ": what needs to be done, who is responsible and by when, as \"- <description> **(Ответственный: <Name>, Срок: <date>)**\" " +
            "(omit the parts that were not mentioned; \"*Нет явных действий*\" when there are none).\n\n" +
            "Requirements:\n" +
            "- Write in Russian.\n" +
            "- Preserve speaker names exactly as given in transcript.\n" +
            "- Do not add sections that are not listed above.\n" +
            MarksRules(marks) +
            (session.Screenshots.Count > 0
                ? "- Transcript lines that start with a marker like [снимок 2] are screenshots the user took at that moment. " +
                  "When a bullet is about what was on the screen then, end that bullet with the same marker, e.g. \"[снимок 2]\". " +
                  "Use only markers that appear in the transcript; do not add a separate screenshots section.\n"
                : string.Empty) +
            $"\nVisual context:\n{visualContext}\n\n" +
            "Transcript:\n" +
            transcriptContext + "\n\n" +
            "Generate only the formatted summary; do not add any explanations or pre-amble.";

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Analysis, systemPrompt, fullPrompt, images, cancellationToken);
        string text = LocalizeSummaryHeadings((response.Text ?? string.Empty).Trim());
        if (marks.Count > 0)
        {
            text = MarkMarker.Replace(text, string.Empty);
        }

        return AssistResult.From(response, SessionScreenshots.ApplyToSummary(text, session.Screenshots));
    }

    public async Task<AssistResult> BuildFollowUpEmailAsync(
        SessionSummary session,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        bool smartModeEnabled = options.SmartModeEnabled;
        AppSettings settings = options.Settings;

        string summary = string.IsNullOrWhiteSpace(session.SummaryText)
            ? BuildTranscriptContext(session)
            : SessionScreenshots.StripLinks(session.SummaryText);
        string visualContext = BuildVisualContext(session, settings, out List<AssistImageInput> images);
        string systemPrompt = ReportSystemPrompt(
            options,
            "You are a meeting copilot. Draft a polished follow-up email with clear structure, action owners, and deadlines.");
        string fullPrompt =
            $"Session title: {session.Title}\n" +
            $"Session summary/context:\n{summary}\n\n" +
            $"Visual context:\n{visualContext}\n\n" +
            "Return a ready-to-send email draft in Russian plain text: subject line, greeting, short recap, " +
            "action items with owners and deadlines, closing. No markdown.";

        LlmResponse response = await CompleteAsync(options, AssistModelTier.Light, systemPrompt, fullPrompt, images, cancellationToken);
        return AssistResult.From(response, response.Text);
    }

    private Task<LlmResponse> CompleteAsync(
        AssistOptions options,
        AssistModelTier tier,
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<AssistImageInput> images,
        CancellationToken cancellationToken)
    {
        bool analysis = tier != AssistModelTier.Fast;
        string model = analysis && !string.IsNullOrWhiteSpace(options.AnalysisModel)
            ? options.AnalysisModel
            : options.FastModel;

        // Live hints must be fast: minimal thinking by default, more in Smart mode.
        string? reasoningEffort = analysis
            ? (options.SmartModeEnabled ? "medium" : null)
            : (options.SmartModeEnabled ? "medium" : "low");

        if (IsEnglish(options.Settings))
        {
            // Prompts are written for Russian output; the English interface switches every answer to English.
            systemPrompt = systemPrompt.Replace("Russian", "English") + " Always answer in English.";
            userPrompt = userPrompt.Replace("Russian", "English");
        }

        return _openAiClient.CompleteAsync(
            tier == AssistModelTier.Light && options.LightEndpoint != null ? options.LightEndpoint : options.Endpoint,
            new LlmRequest
            {
                Model = model,
                SystemPrompt = systemPrompt,
                UserPrompt = userPrompt,
                Images = images,
                ReasoningEffort = reasoningEffort
            },
            cancellationToken);
    }

    /// <summary>
    /// Live hints: the base prompt, the meeting type and the topic's «Как помогать на встречах» (MeetingStyle.cs).
    /// </summary>
    private static string HintSystemPrompt(AssistOptions options, string basePrompt)
    {
        string prompt = basePrompt + MeetingTypeSentence(options);
        if (!string.IsNullOrWhiteSpace(options.MeetingGuidance))
        {
            prompt += "\n\nHow the user wants you to help in this kind of meeting (follow it; the output rules of the request still apply):\n" +
                      options.MeetingGuidance.Trim();
        }

        return options.SmartModeEnabled ? prompt + "\nKeep output concise and grounded in the latest evidence." : prompt;
    }

    /// <summary>Summary and email: the base prompt and the meeting type; the summary format goes into the request.</summary>
    private static string ReportSystemPrompt(AssistOptions options, string basePrompt)
    {
        string prompt = basePrompt + MeetingTypeSentence(options);
        return options.SmartModeEnabled ? prompt + "\nKeep output concise and grounded in the latest evidence." : prompt;
    }

    private static string MeetingTypeSentence(AssistOptions options) =>
        string.IsNullOrWhiteSpace(options.MeetingType) ? string.Empty : $"\nMeeting type: {options.MeetingType.Trim()}.";

    private static string MeetingTypeLine(AssistOptions options) =>
        string.IsNullOrWhiteSpace(options.MeetingType) ? string.Empty : $"Meeting type: {options.MeetingType.Trim()}\n";

    /// <summary>The «Отмечено важным» block opens the summary when the user marked moments during the meeting.</summary>
    private static string MarksFormat(IReadOnlyList<SessionTranscriptItem> marks) =>
        marks.Count == 0
            ? string.Empty
            : SummaryMarksHeading + "\n" +
              "- <HH:mm> — <what was being said or decided at that moment>\n" +
              "- ...\n\n";

    private static string MarksRules(IReadOnlyList<SessionTranscriptItem> marks)
    {
        if (marks.Count == 0)
        {
            return string.Empty;
        }

        string times = string.Join(", ", marks.Select(m => $"[важно {m.Mark}] at {m.Timestamp:HH:mm}"));
        return "- Transcript lines like \"[важно 1] ...\" are moments the user marked as important while they happened: " + times + ". " +
               "Speech is recognized with a delay, so the marked words are the ones said in about 40 seconds before the marker line " +
               "(they may appear just after it in the transcript) and right after it. " +
               "Under \"" + SummaryMarksHeading + "\" write exactly one bullet per marker, in order: its time, a dash, and what was being said, " +
               "decided or promised at that moment, with names, numbers and dates as in the transcript (<= 35 words). " +
               "Do not put the markers themselves into the summary.\n";
    }

    /// <summary>The topic's «Формат итогов»: extra sections after the usual ones.</summary>
    private static string SummaryFormatBlock(AssistOptions options) =>
        string.IsNullOrWhiteSpace(options.SummaryFormat)
            ? string.Empty
            : "5. After these sections add the sections the user wants for this kind of meeting, described below. " +
              "Make each section a \"## \" heading in Russian, fill it only from the transcript, and write \"*Нет данных*\" " +
              "under a section the meeting said nothing about:\n" +
              options.SummaryFormat.Trim() + "\n\n";

    private static string BuildVisualContext(SessionSummary session, AppSettings settings, out List<AssistImageInput> images)
    {
        images = [];
        if (session.VisualFrames.Count == 0)
        {
            return "(no visual context)";
        }

        int imageLimit = Math.Clamp(settings.VisualContextMaxImagesPerRequest, 1, 5);
        IEnumerable<SessionVisualFrame> latest = session.VisualFrames
            .OrderByDescending(f => f.Timestamp)
            .Take(Math.Max(imageLimit * 2, 6))
            .ToArray();

        var summary = new StringBuilder();
        int added = 0;
        foreach (SessionVisualFrame frame in latest)
        {
            summary.Append("- ")
                .Append(frame.Timestamp.ToString("HH:mm:ss"))
                .Append(" [")
                .Append(frame.Source)
                .Append("] ")
                .Append(string.IsNullOrWhiteSpace(frame.WindowTitle) ? "window-unknown" : frame.WindowTitle)
                .Append(" | delta=")
                .Append(frame.DifferenceScore)
                .Append(" | ")
                .AppendLine(LimitWords(frame.OcrText, 20));

            if (added < imageLimit && !string.IsNullOrWhiteSpace(frame.FilePath) && File.Exists(frame.FilePath))
            {
                images.Add(new AssistImageInput
                {
                    FilePath = frame.FilePath,
                    Detail = "low"
                });
                added++;
            }
        }

        return summary.Length == 0 ? "(no visual context)" : summary.ToString().TrimEnd();
    }

    /// <param name="relatedTerms">Words of linked graph entities: they count half as much as the words of the query.</param>
    private static string BuildTranscriptContext(SessionSummary session, string? query = null, int maxLines = 20, IReadOnlyCollection<string>? relatedTerms = null)
    {
        if (session.Transcript.Count == 0)
        {
            return "(no transcript yet)";
        }

        IEnumerable<SessionTranscriptItem> source = session.Transcript;
        string[] queryTokens = TokenizeQuery(query);
        IReadOnlyCollection<string> related = relatedTerms ?? [];
        bool Mentions(SessionTranscriptItem item, string token) =>
            (!string.IsNullOrWhiteSpace(item.SummaryReadyText) && item.SummaryReadyText.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
            item.Text.Contains(token, StringComparison.OrdinalIgnoreCase);
        if ((queryTokens.Length > 0 || related.Count > 0) && session.Transcript.Count > maxLines)
        {
            source = session.Transcript
                .Select(item => new
                {
                    Item = item,
                    Score = 2 * queryTokens.Count(t => Mentions(item, t)) + related.Count(t => Mentions(item, t))
                })
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Item.Timestamp)
                .Take(Math.Max(8, maxLines / 2))
                .Select(x => x.Item)
                .Concat(session.Transcript.TakeLast(Math.Max(6, maxLines / 3)))
                .DistinctBy(item => item.Timestamp.ToString("O") + "|" + item.Text)
                .OrderBy(item => item.Timestamp)
                .Take(maxLines);
        }
        else
        {
            source = session.Transcript.TakeLast(maxLines);
        }

        var builder = new StringBuilder();
        foreach (SessionTranscriptItem item in source)
        {
            string speaker = ResolveSpeakerName(item);
            builder.Append(item.Timestamp.ToString("HH:mm:ss"))
                .Append(": ")
                .Append(speaker)
                .Append(": ")
                .AppendLine(item.Text);
        }

        return builder.ToString();
    }

    private static string BuildSummaryTranscriptContext(SessionSummary session)
    {
        if (session.Transcript.Count == 0)
        {
            return "(no transcript yet)";
        }

        var lines = new List<string>(session.Transcript.Count);
        string previous = string.Empty;
        foreach (SessionTranscriptItem item in session.Transcript)
        {
            string text = item.SummaryReadyText;
            if (string.IsNullOrWhiteSpace(text))
            {
                text = TranscriptTextPipeline.BuildSummaryReadyText(ResolveSpeakerName(item), item.Text);
            }

            text = NormalizeTranscriptText(text);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            // Drop obvious duplicated neighboring lines from interim/final ASR passes.
            if (string.Equals(previous, text, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lines.Add(text);
            previous = text;
        }

        return lines.Count == 0 ? "(no transcript yet)" : string.Join('\n', lines);
    }

    private static string NormalizeTranscriptText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string normalized = text.Normalize(NormalizationForm.FormKC);
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
        return normalized;
    }

    private static string ResolveSpeakerName(SessionTranscriptItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.SpeakerName))
        {
            return item.SpeakerName.Trim();
        }

        return item.Source == SessionSource.Mic ? "Speaker 1" : "Speaker 2";
    }

    private static string[] TokenizeQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        return Regex.Split(query, @"\W+")
            .Where(token => token.Length >= 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string LimitSentenceCount(string text, int maxSentences)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string cleaned = Regex.Replace(text, @"\s+", " ").Trim();
        string[] sentences = Regex.Split(cleaned, @"(?<=[.!?])\s+")
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Take(maxSentences)
            .ToArray();

        if (sentences.Length == 0)
        {
            return cleaned;
        }

        return string.Join(" ", sentences).Trim();
    }

    private static string LimitWords(string text, int maxWords)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string[] words = Regex.Split(Regex.Replace(text, @"\s+", " ").Trim(), @"\s+")
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .ToArray();
        if (words.Length <= maxWords)
        {
            return string.Join(" ", words);
        }

        return string.Join(" ", words.Take(maxWords));
    }

    private static string NormalizeQuestionList(string raw)
    {
        var lines = raw
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => Regex.Replace(line, @"^\s*[-*\d\.\)]*\s*", string.Empty))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => line.Trim())
            .ToList();

        if (lines.Count == 0)
        {
            lines = Regex.Split(raw, @"(?<=[\?\.\!])\s+")
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => line.Trim())
                .ToList();
        }

        if (lines.Count == 0)
        {
            lines =
            [
                "Что для вас является главным приоритетом?",
                "Какой следующий шаг вы считаете оптимальным?",
                "Какие риски нужно учесть заранее?"
            ];
        }

        var normalized = new List<string>();
        foreach (string line in lines)
        {
            string question = line.EndsWith("?") ? line : line + "?";
            normalized.Add(question);
            if (normalized.Count >= 5)
            {
                break;
            }
        }

        while (normalized.Count < 3)
        {
            normalized.Add("Какой следующий шаг вы считаете оптимальным?");
        }

        return string.Join(Environment.NewLine, normalized.Select(q => "- " + q));
    }

    private static string EnsureSummaryStructure(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string text = LocalizeSummaryHeadings(raw.Trim());
        bool hasActionItems = text.Contains(SummaryActionItemsHeading, StringComparison.OrdinalIgnoreCase);
        bool hasHighlights = text.Contains(SummaryHighlightsHeading, StringComparison.OrdinalIgnoreCase);

        if (hasActionItems && hasHighlights)
        {
            return text;
        }

        var builder = new StringBuilder();
        builder.AppendLine(SummaryActionItemsHeading);
        builder.AppendLine("- *Нет явных действий*");
        builder.AppendLine();
        builder.AppendLine(SummaryHighlightsHeading);
        builder.AppendLine("- " + LimitWords(Regex.Replace(text, @"\s+", " "), 30));
        return builder.ToString().TrimEnd();
    }

    private static bool IsEnglish(AppSettings settings)
    {
        return string.Equals(settings.OutputLanguage, "en", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Summaries are stored with Russian headings (older ones with English): show them in the interface language.
    /// </summary>
    public static string LocalizeSummaryHeadings(string text, bool english = false)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        foreach ((string englishHeading, string russianHeading) in LegacySummaryHeadings)
        {
            text = english
                ? text.Replace(russianHeading, englishHeading, StringComparison.OrdinalIgnoreCase)
                : text.Replace(englishHeading, russianHeading, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private static string NormalizeSingleQuestion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string question = Regex.Replace(raw, @"^\s*[-*\d\.\)]*\s*", string.Empty).Trim();
        question = Regex.Split(question, @"(?<=[\?\.\!])\s+")
            .FirstOrDefault(part => !string.IsNullOrWhiteSpace(part))?.Trim() ?? question;
        if (!question.EndsWith("?", StringComparison.Ordinal))
        {
            question += "?";
        }

        return question;
    }

    private const string NoWebContext = "(no web context)";

    // Live hints are said out loud or read in a glance: the model must not talk about its inputs.
    private const string ServiceNotesRule =
        "Speak only to the point: never mention the transcript, web search, context, sources or what data is missing.";

    // A first sentence about the inputs the model may still write («Веб-контекст отсутствует, опираюсь только на
    // текущую сессию.», 2026-12-04): cut before the hint is shown.
    private static readonly Regex ServiceNote = new(
        @"^\s*[^.!?\n]*(?:веб[- ]?контекст|web context|контекст[а-я]* из (?:сети|интернета)|данных из (?:сети|интернета) нет|опираюсь (?:только )?на|основываясь (?:только )?на (?:текущей )?(?:сесси|стенограмм|транскрипт))[^.!?\n]*[.!?…]+\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The answer without leading sentences about the context it was made from.</summary>
    internal static string WithoutServiceNotes(string? text)
    {
        string result = text ?? string.Empty;
        for (int i = 0; i < 2; i++)
        {
            Match note = ServiceNote.Match(result);
            if (!note.Success || note.Length >= result.Trim().Length)
            {
                break;
            }

            result = result[note.Length..];
        }

        return result.Length > 0 && char.IsLower(result[0]) ? char.ToUpperInvariant(result[0]) + result[1..] : result;
    }

    private static bool IsEmptyContext(string value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith("(no ", StringComparison.Ordinal);

    /// <summary>A titled block of the request; nothing at all when there is nothing in it (no «(no web context)» to talk about).</summary>
    private static string ContextBlock(string title, string value) =>
        IsEmptyContext(value) ? string.Empty : $"{title}:\n{value}\n\n";

    private static async Task<string> BuildWebContextAsync(string? query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return NoWebContext;
        }

        try
        {
            string encoded = Uri.EscapeDataString(query.Trim());
            string url = $"https://api.duckduckgo.com/?q={encoded}&format=json&no_html=1&skip_disambig=1";
            using HttpResponseMessage response = await WebHttpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return NoWebContext;
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument doc = JsonDocument.Parse(json);
            var snippets = new List<string>();

            if (doc.RootElement.TryGetProperty("AbstractText", out JsonElement abstractText))
            {
                string value = abstractText.GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    snippets.Add(value.Trim());
                }
            }

            if (doc.RootElement.TryGetProperty("Answer", out JsonElement answerText))
            {
                string value = answerText.GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(value))
                {
                    snippets.Add(value.Trim());
                }
            }

            if (doc.RootElement.TryGetProperty("RelatedTopics", out JsonElement relatedTopics) &&
                relatedTopics.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in relatedTopics.EnumerateArray())
                {
                    if (snippets.Count >= 5)
                    {
                        break;
                    }

                    if (item.TryGetProperty("Text", out JsonElement textNode))
                    {
                        string text = textNode.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            snippets.Add(text.Trim());
                        }
                        continue;
                    }

                    if (item.TryGetProperty("Topics", out JsonElement nested) &&
                        nested.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement nestedItem in nested.EnumerateArray())
                        {
                            if (snippets.Count >= 5)
                            {
                                break;
                            }

                            if (!nestedItem.TryGetProperty("Text", out JsonElement nestedTextNode))
                            {
                                continue;
                            }

                            string nestedText = nestedTextNode.GetString() ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(nestedText))
                            {
                                snippets.Add(nestedText.Trim());
                            }
                        }
                    }
                }
            }

            if (snippets.Count == 0)
            {
                return NoWebContext;
            }

            return string.Join(Environment.NewLine, snippets.Select(s => "- " + LimitWords(s, 28)));
        }
        catch
        {
            return NoWebContext;
        }
    }
}

public enum AssistModelTier
{
    Fast,
    Analysis,

    /// <summary>
    /// The analysis model for work made from summaries rather than from a raw transcript: the group «Сводка» and graph
    /// (rebuilt after every meeting of a group), «Итоги дня», the follow-up email. Through Replio these requests carry
    /// «X-Replio-Purpose: light» and the gateway answers them with Claude Haiku (Артём 2026-11-30: ~20 ₽ less per
    /// meeting of a group); meeting summaries and questions stay on the plan's analysis model.
    /// </summary>
    Light
}

public sealed class AssistOptions
{
    public required LlmEndpoint Endpoint { get; init; }
    public required string FastModel { get; init; }
    public string AnalysisModel { get; init; } = string.Empty;
    /// <summary>The endpoint for <see cref="AssistModelTier.Light"/> requests (Replio: «X-Replio-Purpose: light»); null = <see cref="Endpoint"/>.</summary>
    public LlmEndpoint? LightEndpoint { get; init; }
    public bool SmartModeEnabled { get; init; }
    public required AppSettings Settings { get; init; }
    /// <summary>Overview and earlier summaries of the session's topic for the live hints; empty without a topic.</summary>
    public string TopicContext { get; init; } = string.Empty;
    /// <summary>«Продажа», «Собеседование»…; empty for an ordinary meeting or the user's own texts (MeetingStyle.cs).</summary>
    public string MeetingType { get; init; } = string.Empty;
    /// <summary>«Как помогать на встречах» of the session's topic, or of meetings without a topic.</summary>
    public string MeetingGuidance { get; init; } = string.Empty;
    /// <summary>«Формат итогов»: sections the summary adds.</summary>
    public string SummaryFormat { get; init; } = string.Empty;

    /// <summary>
    /// «Суфлёр» during a recording: «Что сказать» answers in this language (English name, e.g. «German») with a Russian
    /// line under each variant; empty = in Russian as usual.
    /// </summary>
    public string ReplyLanguage { get; init; } = string.Empty;
}

public sealed class AssistResult
{
    public string Text { get; init; } = string.Empty;
    public AssistTokenUsage? Usage { get; init; }
    public int AttachedImages { get; init; }

    public static AssistResult From(LlmResponse response, string text)
    {
        return new AssistResult
        {
            Text = text,
            Usage = response.Usage,
            AttachedImages = response.AttachedImages
        };
    }
}
