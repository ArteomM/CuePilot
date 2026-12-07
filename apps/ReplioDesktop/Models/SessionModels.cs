using System.Globalization;
using System.Text.Json.Serialization;
using ReplioDesktop.Services;
using ReplioDesktop.ViewModels;

namespace ReplioDesktop.Models;

public enum SessionStatus
{
    Active,
    Completed
}

public enum SessionSource
{
    System,
    Mic
}

public class SessionTranscriptItem
{
    public DateTime Timestamp { get; set; }
    public SessionSource Source { get; set; }
    public string SpeakerName { get; set; } = string.Empty;
    public string RawText { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string FormattedText { get; set; } = string.Empty;
    public string SummaryReadyText { get; set; } = string.Empty;

    /// <summary>Saved screenshot this line stands for (a «📷» line of the transcript); null for speech.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ScreenshotPath { get; set; }

    [JsonIgnore]
    public bool IsScreenshot => !string.IsNullOrEmpty(ScreenshotPath);

    /// <summary>Number of a «Важно» mark: the user flagged the moment during the meeting (MainViewModel.Marks.cs); null for speech.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Mark { get; set; }

    [JsonIgnore]
    public bool IsMark => Mark != null;

    /// <summary>A line Replio added (a screenshot or a «Важно» mark), not words someone said.</summary>
    [JsonIgnore]
    public bool IsMarker => IsScreenshot || IsMark;

    /// <summary>Language of <see cref="Text"/> («en», «ru»…) when the prompter knows it; null in other lines and older sessions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; set; }

    /// <summary>
    /// The prompter's translation of <see cref="Text"/>: Russian for the other side's words, the other side's language for
    /// a prompter phrase. Shown under the original in «Транскрипт» and found by search.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Translation { get; set; }

    /// <summary>Language of <see cref="Translation"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TranslationLanguage { get; set; }

    /// <summary>True for a phrase said in Russian through the prompter (heard only by Replio); its translation is what the user read out.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Prompter { get; set; }

    [JsonIgnore]
    public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

    [JsonIgnore]
    public bool IsPrompter => Prompter == true;

    /// <summary>
    /// Where the line starts in the meeting's kept sound, seconds (MeetingAudioFiles): the player starts there when the
    /// line is clicked. Null for Replio's own lines and meetings recorded before the sound was kept.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AudioAt { get; set; }

    [JsonIgnore]
    public bool HasAudioAt => AudioAt != null;

    /// <summary>How long the line's sound is, seconds; null in lines recorded before 1.1.5.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? AudioLength { get; set; }

    /// <summary>
    /// «Кто говорит»: the number of the voice that said the line (<see cref="SessionSummary.Voices"/>), found after the
    /// meeting from its kept sound. Null until then and for the user's own microphone in a call.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Voice { get; set; }

    /// <summary>The name above the line in «Транскрипт» when the speaker changes; empty under the same speaker. Not saved.</summary>
    [JsonIgnore]
    public string SpeakerHeader { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasSpeakerHeader => SpeakerHeader.Length > 0;

    /// <summary>Colour of the speaker's dot («#RRGGBB»), one per person in the meeting. Not saved.</summary>
    [JsonIgnore]
    public string SpeakerColor { get; set; } = "#8A94A6";
}

/// <summary>A voice «Кто говорит» found in a meeting: its number and the name the user gave it.</summary>
public class SessionVoice
{
    public int Number { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Seconds this voice speaks in the meeting.</summary>
    public double Seconds { get; set; }
}

/// <summary>A summary of a meeting made by a template of «Ещё итоги» (MeetingPresets.Builtin).</summary>
public class SessionSummaryVariant
{
    /// <summary>The template's id: «sales», «lecture»…</summary>
    public string Preset { get; set; } = string.Empty;

    /// <summary>The template's name when the summary was made («Продажа»).</summary>
    public string Title { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}

public class SessionUsage
{
    public int TranscriptItemsCount { get; set; }
    public int SuggestionsCount { get; set; }
    public double SessionDurationMinutes { get; set; }
    public int AiRequestsCount { get; set; }
    public int AiRequestsWithVisualContextCount { get; set; }
    public int AiImagesSentCount { get; set; }
    public DateTime? LastAiRequestAt { get; set; }
    public string LastAiAction { get; set; } = string.Empty;
    public int LastPromptTokens { get; set; }
    public int LastCompletionTokens { get; set; }
    public int LastTotalTokens { get; set; }
    public double? LastCostRub { get; set; }

    /// <summary>LLM cost, RUB. Stored as "TotalCostRub" for compatibility with earlier session files.</summary>
    [JsonPropertyName("TotalCostRub")]
    public double LlmCostRub { get; set; }

    /// <summary>API speech recognition cost, RUB.</summary>
    public double SttCostRub { get; set; }

    [JsonIgnore]
    public double SessionCostRub => LlmCostRub + SttCostRub;

    /// <summary>Duration label for lists, in the interface language: «34 мин», «1 ч 05 мин» (not «34,0 мин»).</summary>
    [JsonIgnore]
    public string SessionDurationText
    {
        get
        {
            bool ru = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
            int minutes = (int)Math.Round(SessionDurationMinutes, MidpointRounding.AwayFromZero);
            if (minutes < 1)
            {
                return ru ? "меньше минуты" : "< 1 min";
            }

            if (minutes < 60)
            {
                return minutes + (ru ? " мин" : " min");
            }

            return ru
                ? $"{minutes / 60} ч {minutes % 60:00} мин"
                : $"{minutes / 60} h {minutes % 60:00} min";
        }
    }
}

public class SessionAssistMessage
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Action { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

public class SessionVisualFrame
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string FilePath { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string ChangeReason { get; set; } = string.Empty;
    public int DifferenceScore { get; set; }
    public string WindowTitle { get; set; } = string.Empty;
    public string OcrText { get; set; } = string.Empty;
    /// <summary>Full-size copy of a manual snapshot kept for the user; empty for automatic frames.</summary>
    public string FullImagePath { get; set; } = string.Empty;
}

/// <summary>A screenshot the user took with «Снимок» during a recording: kept with the session and linked from its transcript and summary.</summary>
public class SessionScreenshot
{
    /// <summary>1, 2, 3… in the order they were taken; «[снимок N]» in the summary points here.</summary>
    public int Number { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string FilePath { get; set; } = string.Empty;
    public string WindowTitle { get; set; } = string.Empty;

    /// <summary>«Снимок 2 · 14:05:31» for the gallery; not saved.</summary>
    [JsonIgnore]
    public string Caption { get; set; } = string.Empty;
}

public class SessionSummary : ObservableObject
{
    private bool _isChecked;
    private string _topicName = string.Empty;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Untitled session";

    private string? _comment;
    private bool _isEditingComment;
    private string _commentDraft = string.Empty;

    /// <summary>
    /// The user's comment under the title (any length, several lines); null in sessions without one, so older files
    /// stay as they were. Found by search; shown whole under the title in the list, where it can be edited in place.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment
    {
        get => _comment;
        set
        {
            if (_comment == value)
            {
                return;
            }

            _comment = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CommentText));
            OnPropertyChanged(nameof(HasComment));
            OnCommentViewChanged();
        }
    }

    /// <summary>The whole comment as shown in the list (no blank lines around it); not saved.</summary>
    [JsonIgnore]
    public string CommentText => (_comment ?? string.Empty).Trim();

    [JsonIgnore]
    public bool HasComment => CommentText.Length > 0;

    /// <summary>The comment is open for editing in the list (MainViewModel.SessionComment.cs); not saved.</summary>
    [JsonIgnore]
    public bool IsEditingComment
    {
        get => _isEditingComment;
        set
        {
            if (_isEditingComment == value)
            {
                return;
            }

            _isEditingComment = value;
            OnPropertyChanged();
            OnCommentViewChanged();
        }
    }

    /// <summary>What is typed in the list's comment box; saved to <see cref="Comment"/> after a pause. Not saved itself.</summary>
    [JsonIgnore]
    public string CommentDraft
    {
        get => _commentDraft;
        set
        {
            value ??= string.Empty;
            if (_commentDraft == value)
            {
                return;
            }

            _commentDraft = value;
            OnPropertyChanged();
        }
    }

    /// <summary>The list shows the comment text (click to edit).</summary>
    [JsonIgnore]
    public bool ShowCommentText => HasComment && !_isEditingComment;

    /// <summary>The list shows «Добавить комментарий» while the pointer is over a meeting without one.</summary>
    [JsonIgnore]
    public bool ShowAddComment => !HasComment && !_isEditingComment;

    private void OnCommentViewChanged()
    {
        OnPropertyChanged(nameof(ShowCommentText));
        OnPropertyChanged(nameof(ShowAddComment));
    }

    /// <summary>
    /// The name the app made from the summary, without the topic prefix; empty once the user names the session.
    /// While set, a new summary or a move to another topic updates the title.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AutoTitle { get; set; }
    /// <summary>Topic the session is grouped into; empty when it has none.</summary>
    public string TopicId { get; set; } = string.Empty;
    /// <summary>Last generated follow-up email draft.</summary>
    public string FollowUpEmailText { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; } = DateTime.Now;
    public DateTime? EndedAt { get; set; }
    public SessionStatus Status { get; set; } = SessionStatus.Active;
    public string SummaryText { get; set; } = string.Empty;
    /// <summary>When the summary was last written; older ones count as made at the end of the meeting.</summary>
    public DateTime? SummaryUpdatedAt { get; set; }

    /// <summary>
    /// The recording has ended but its AI summary (and the name and the group's update after it) is still to be made.
    /// The meeting is already in the list; when the app closes or falls before the summary is ready, the next launch
    /// makes it (MainViewModel.PendingSummary.cs). False once done; not written then, so older files stay as they were.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SummaryPending { get; set; }

    /// <summary>Summaries started for <see cref="SummaryPending"/>: one that keeps failing (or taking the app down) is not retried forever.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SummaryAttempts { get; set; }

    /// <summary>
    /// The device that recorded it (AppSettings.ReplioDeviceId). A data folder shared with another computer can hold a
    /// recording still going on there: only this device's unfinished recordings are ended on launch. Null in older files.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecordedOn { get; set; }
    /// <summary>Meeting type it was recorded with (MeetingStyle.cs); older sessions have «General»/«Default» here.</summary>
    public string ModeName { get; set; } = AppSettings.GeneralModeName;
    public string ModeRealtimePrompt { get; set; } = string.Empty;
    public string ModeNotesTemplate { get; set; } = string.Empty;
    public List<SessionTranscriptItem> Transcript { get; set; } = [];
    public List<SessionAssistMessage> AssistDialog { get; set; } = [];
    public List<SessionVisualFrame> VisualFrames { get; set; } = [];
    /// <summary>Screenshots taken with «Снимок»; unlike <see cref="VisualFrames"/> they are never trimmed.</summary>
    public List<SessionScreenshot> Screenshots { get; set; } = [];
    public SessionUsage Usage { get; set; } = new();

    /// <summary>
    /// The other side's name in a call with one person («Иван Петров»): the call's sound lines carry it instead of
    /// «Собеседник», so the summary and the hints name them. Null when not given (MainViewModel.Interlocutor.cs).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InterlocutorName { get; set; }

    /// <summary>The calendar meeting the recording was made in (Settings → Интеграции → «Календарь»); null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SessionCalendarEvent? CalendarEvent { get; set; }

    /// <summary>Keys of this meeting's tasks already made in the CRM deal (MeetingTasks.KeyOf): sent again, they are not doubled.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? CrmTaskKeys { get; set; }

    /// <summary>
    /// «Ещё итоги»: summaries of this meeting by other templates (MainViewModel.SummaryVariants.cs). <see cref="SummaryText"/>
    /// stays the main one. Null in older sessions and when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SessionSummaryVariant>? ExtraSummaries { get; set; }

    /// <summary>
    /// «Кто говорит» (MainViewModel.Voices.cs): the voices found in the meeting's sound, in the order they first speak.
    /// Null until the search ran; empty when it found nobody or failed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SessionVoice>? Voices { get; set; }

    /// <summary>«Задачи»: the tasks of the summary ticked as done (MeetingTasks.KeyOf); null while none are.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DoneTasks { get; set; }

    /// <summary>Which kept track the voices were found in: «system» (the other side of a call), «mic» or «file».</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VoicesTrack { get; set; }

    /// <summary>
    /// «Расшифровать запись»: the audio or video file this meeting was made from (MainViewModel.Import.cs);
    /// null for meetings recorded in Replio, so older files stay as they were.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImportedFrom { get; set; }

    /// <summary>
    /// Where the file's transcription is: «queued», «running», «summary» (transcribed, the summary is being made) or
    /// «failed»; null once the meeting is ready. A meeting left «queued», «running» or «summary» by a closed app is
    /// picked up again on the next launch.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImportState { get; set; }

    /// <summary>How many times the transcription of <see cref="ImportedFrom"/> was started (a file that keeps failing is not retried forever).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ImportAttempts { get; set; }

    private string _importProgress = string.Empty;

    /// <summary>«Расшифровка 40%», «Итоги…» on the history card while the file is being turned into a meeting; not saved.</summary>
    [JsonIgnore]
    public string ImportProgress
    {
        get => _importProgress;
        set
        {
            value ??= string.Empty;
            if (_importProgress == value)
            {
                return;
            }

            _importProgress = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DurationBadgeText));
        }
    }

    /// <summary>The badge on the history card: the length of the meeting, or the progress of a file being transcribed.</summary>
    [JsonIgnore]
    public string DurationBadgeText => _importProgress.Length > 0 ? _importProgress : Usage.SessionDurationText;

    /// <summary>The card's badge reads the length again (an imported meeting gets it once the file is transcribed).</summary>
    public void RaiseDurationChanged() => OnPropertyChanged(nameof(DurationBadgeText));

    /// <summary>Topic name shown on the history card; filled from the topic list, not saved.</summary>
    [JsonIgnore]
    public string TopicName
    {
        get => _topicName;
        set
        {
            if (_topicName == value)
            {
                return;
            }

            _topicName = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Checked in the history list for bulk actions; not saved.</summary>
    [JsonIgnore]
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value)
            {
                return;
            }

            _isChecked = value;
            OnPropertyChanged();
        }
    }

    /// <summary>«10:30 · Планёрка»: a meeting among the day's meetings («Итоги дня»).</summary>
    [JsonIgnore]
    public string TimeAndTitle => StartedAt.ToString("HH:mm", CultureInfo.InvariantCulture) + " · " + Title;

    public string DayGroupLabel
    {
        get
        {
            DateTime today = DateTime.Today;
            bool russian = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru";
            if (StartedAt.Date == today)
            {
                return russian ? "Сегодня" : "Today";
            }

            if (StartedAt.Date == today.AddDays(-1))
            {
                return russian ? "Вчера" : "Yesterday";
            }

            return russian
                ? StartedAt.ToString("ddd, d MMMM", CultureInfo.CurrentUICulture)
                : StartedAt.ToString("ddd, MMM dd", CultureInfo.CurrentUICulture);
        }
    }
}

/// <summary>A topic groups sessions and keeps a knowledge base built from all of them.</summary>
public class SessionTopic
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public string KnowledgeText { get; set; } = string.Empty;
    public DateTime? KnowledgeUpdatedAt { get; set; }
    /// <summary>Sessions the knowledge base was built from: a mismatch means it needs refreshing.</summary>
    public List<string> KnowledgeSessionIds { get; set; } = [];
    /// <summary>Last question asked about the topic and its answer, kept so it survives a restart.</summary>
    public string LastQuestion { get; set; } = string.Empty;
    public string LastAnswer { get; set; } = string.Empty;
    public DateTime? LastAnswerAt { get; set; }
    /// <summary>Questions and answers of the «Вопросы» tab, oldest first.</summary>
    public List<TopicQuestionEntry> Questions { get; set; } = [];
    /// <summary>Files, folders and notes attached to the topic; their parsed Markdown lives in the knowledge folder.</summary>
    public List<KnowledgeSource> Sources { get; set; } = [];
    /// <summary>Fingerprint of the parsed sources the knowledge base was built from: a mismatch means it needs refreshing.</summary>
    public string KnowledgeSourcesStamp { get; set; } = string.Empty;
    public DateTime? GraphUpdatedAt { get; set; }
    /// <summary>Fingerprint of sessions and sources the graph was built from.</summary>
    public string GraphStamp { get; set; } = string.Empty;
    /// <summary>
    /// «Как помогать»: a MeetingPresets id; empty or «inherit» = as for meetings without a topic (Settings).
    /// </summary>
    public string MeetingPreset { get; set; } = string.Empty;
    /// <summary>Guidance for the live hints in this topic's meetings.</summary>
    public string MeetingGuidance { get; set; } = string.Empty;
    /// <summary>Sections the summary adds after its usual ones.</summary>
    public string SummaryFormat { get; set; } = string.Empty;
    public DateTime? MeetingStyleUpdatedAt { get; set; }
    /// <summary>
    /// «Имена и термины темы»: names and terms speech recognition should spell right in this topic's meetings,
    /// added to the common list in Settings (Arteom 2026-11-25: per topic is more precise).
    /// </summary>
    public string SttGlossary { get; set; } = string.Empty;
    /// <summary>When the summary format in effect for the topic last changed: older meeting summaries are out of date.</summary>
    public DateTime? SummaryFormatUpdatedAt { get; set; }
    /// <summary>
    /// Names given to speakers in this group's meetings, the latest first (at most 30): offered when the next speaker
    /// is named (MainViewModel.Voices.cs).
    /// </summary>
    public List<string> People { get; set; } = [];
    /// <summary>
    /// Where this group's meeting summaries go in Telegram: null as for all meetings (Settings → Интеграции), 0 nowhere,
    /// otherwise the chat's id on the Replio server.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TelegramChat { get; set; }
    /// <summary>
    /// Addresses of the people of this group's calendar meetings (lower case, the latest first, at most 100): a new
    /// recording during a meeting with them goes to this group (MainViewModel.Calendar.cs). Null until there are any.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? CalendarPeople { get; set; }
    /// <summary>
    /// The CRM deal of this group as «bitrix24:123» or «amocrm:456» and its name: the group's meetings (their summary
    /// and tasks) go to that deal's card (MainViewModel.Crm.cs). Null when none is chosen.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CrmDeal { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CrmDealTitle { get; set; }
    /// <summary>After each meeting its summary and tasks go to the deal by themselves; null means yes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CrmAuto { get; set; }

    /// <summary>«Отчёт»: the latest report of the group for a manager (MainViewModel.Report.cs); null until one is made.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TopicReport? Report { get; set; }
}

/// <summary>
/// «Отчёт по группе»: status, changes, deadlines, tasks, risks and questions, each line with a link to the minute of a
/// meeting or to a document (GroupReport.cs). Made when asked; the one before is handed to the next for «Что изменилось».
/// </summary>
public class TopicReport
{
    /// <summary>The report as Markdown; its links are «replio://meeting/…» and «replio://source/…».</summary>
    public string Text { get; set; } = string.Empty;

    public DateTime MadeAt { get; set; } = DateTime.Now;

    /// <summary>«on_track», «at_risk», «off_track» or empty when the model gave none.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>The reason after the status, one line, without links.</summary>
    public string StatusReason { get; set; } = string.Empty;

    /// <summary>The group's meetings and materials it was made from: a different stamp now means the group changed since.</summary>
    public string Stamp { get; set; } = string.Empty;

    public int Meetings { get; set; }

    public int Documents { get; set; }

    /// <summary>Lines with a number or date not found in the source they cite.</summary>
    public int Unconfirmed { get; set; }

    /// <summary>The tasks as they were when the report was made: the HTML file filters them.</summary>
    public List<TopicReportTask> Tasks { get; set; } = [];

    public double? CostRub { get; set; }
}

/// <summary>A row of the report's «Задачи»: from the summaries' «## Задачи», ticks from «Задачи».</summary>
public class TopicReportTask
{
    public string Text { get; set; } = string.Empty;

    public string Owner { get; set; } = string.Empty;

    public string Due { get; set; } = string.Empty;

    /// <summary>The deadline read from <see cref="Due"/>; null when it says no date Replio understands.</summary>
    public DateTime? DueDate { get; set; }

    /// <summary>«done», «overdue» or «open».</summary>
    public string State { get; set; } = string.Empty;

    public string SessionId { get; set; } = string.Empty;

    public string SessionTitle { get; set; } = string.Empty;

    public DateTime SessionDate { get; set; }
}

/// <summary>The calendar meeting a recording was made in: its name, time and the people invited.</summary>
public class SessionCalendarEvent
{
    public string Title { get; set; } = string.Empty;
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public List<SessionCalendarPerson> People { get; set; } = [];
}

public class SessionCalendarPerson
{
    public string Email { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    [JsonIgnore]
    public string Display => Name.Length > 0 ? Name : Email.Split('@')[0];
}

public class TopicQuestionEntry
{
    public string Question { get; set; } = string.Empty;
    public string Answer { get; set; } = string.Empty;
    public DateTime AskedAt { get; set; } = DateTime.Now;
    public double? CostRub { get; set; }
}

public enum KnowledgeSourceKind
{
    File,
    Folder,
    Note,
    /// <summary>Audio or video: «Разобрать» transcribes its sound.</summary>
    Media
}

/// <summary>Something attached to a topic's knowledge base. «Разобрать» turns it into Markdown stored by Replio.</summary>
public class KnowledgeSource
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public KnowledgeSourceKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;
    /// <summary>Original file or folder path (empty for a note).</summary>
    public string Path { get; set; } = string.Empty;
    /// <summary>Text typed by the user (notes only).</summary>
    public string NoteText { get; set; } = string.Empty;
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public DateTime? ParsedAt { get; set; }
    /// <summary>Size and modification time of the original when it was parsed: a mismatch means it changed since.</summary>
    public string ParsedStamp { get; set; } = string.Empty;
    public int ParsedChars { get; set; }
    public int ParsedFiles { get; set; }
    public int SkippedFiles { get; set; }
    public string Error { get; set; } = string.Empty;
}
