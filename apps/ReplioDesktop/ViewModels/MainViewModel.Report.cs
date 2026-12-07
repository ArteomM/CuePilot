using System.Globalization;
using ReplioDesktop.Models;
using ReplioDesktop.Services;
using ReplioDesktop.Views.Controls;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Отчёт» of a group (Arteom 2026-12-07, «делаем», after Sber GigaCowork's «Командный центр проекта»): status, what
/// changed, deadlines, tasks, risks, discrepancies and questions for the next meeting, from every meeting and material
/// of the group (GroupReport.cs). Made when asked on the analysis model and kept with the group; every line links to
/// the minute of the meeting or the material it comes from; lines whose numbers are not in their sources are marked.
/// Saved as a page that opens anywhere (with filters), Word, PDF or Markdown, or sent to Telegram.
/// Plans «Про», «Команда», «Приватный» and own providers.
/// </summary>
public partial class MainViewModel
{
    public const string TopicTabReport = "Report";
    public const string ExportReport = "report";

    private string? _reportBusyTopicId;
    private string _reportText = string.Empty;
    private List<TopicReportTask> _reportTasks = [];

    public RelayCommand MakeReportCommand { get; private set; } = null!;
    public RelayCommand CopyReportCommand { get; private set; } = null!;

    /// <summary>A line of a meeting asked for by a report's link: the window scrolls the transcript to it.</summary>
    public event Action<SessionTranscriptItem>? TranscriptLineRequested;

    public bool IsTopicTabReport { get => ShownTopicTab == TopicTabReport; set { if (value) TopicTab = TopicTabReport; } }

    public bool ShowReportPanel => ShownTopicTab == TopicTabReport;

    private TopicReport? CurrentReport => SelectedTopic?.Report;

    /// <summary>The report as shown: the one made, with today's task table.</summary>
    public string ReportText => _reportText;

    public bool HasReport => _reportText.Length > 0;

    public bool IsReportBusy => _reportBusyTopicId != null && _reportBusyTopicId == SelectedTopic?.Id;

    public bool IsReportAvailable => CanUseOwnProviders || _account?.Report == true;

    public bool IsReportLocked => !IsReportAvailable;

    public bool ShowReportUpgrade => IsReportLocked && IsSignedIn;

    public string ReportLockedText => IsSignedIn ? L["ReportLocked"] : L["ReportSignIn"];

    /// <summary>Meetings or materials of the group changed since the report was made.</summary>
    public bool IsReportOutdated => SelectedTopic is { Report: { } report } topic && report.Stamp != ReportStamp(topic);

    public string MakeReportText => HasReport ? L["ReportRemake"] : L["ReportMake"];

    public bool IsReportOnTrack => HasReport && CurrentReport?.Status == GroupReport.StatusOnTrack;

    public bool IsReportAtRisk => HasReport && CurrentReport?.Status == GroupReport.StatusAtRisk;

    public bool IsReportOffTrack => HasReport && CurrentReport?.Status == GroupReport.StatusOffTrack;

    public bool HasReportStatus => IsReportOnTrack || IsReportAtRisk || IsReportOffTrack;

    public string ReportStatusTitle => CurrentReport?.Status switch
    {
        GroupReport.StatusOnTrack => L["ReportStatusOnTrack"],
        GroupReport.StatusAtRisk => L["ReportStatusAtRisk"],
        GroupReport.StatusOffTrack => L["ReportStatusOffTrack"],
        _ => string.Empty
    };

    /// <summary>«12 встреч · 3 материала · собран в 18:40 · 2 строки не подтверждены», or what is going on.</summary>
    public string ReportInfo
    {
        get
        {
            if (IsReportBusy)
            {
                return L["ReportBusy"];
            }

            SessionTopic? topic = SelectedTopic;
            if (topic == null)
            {
                return string.Empty;
            }

            int meetings = ReportMeetings(topic).Count;
            int documents = topic.Sources.Count(s => s.ParsedAt != null);
            string info = string.Format(L["ReportCounts"], meetings, documents);
            if (topic.Report is not { } report)
            {
                return info;
            }

            if (IsReportOutdated)
            {
                return info + " · " + L["ReportOutdated"];
            }

            string made = report.MadeAt.Date == DateTime.Today
                ? string.Format(L["ReportMadeAt"], report.MadeAt.ToString("HH:mm", CultureInfo.InvariantCulture))
                : string.Format(L["ReportMadeOn"], report.MadeAt.ToString(IsEnglishInterface ? "MMMM d, HH:mm" : "d MMMM, HH:mm", CultureInfo.CurrentUICulture));
            string unconfirmed = report.Unconfirmed > 0 ? " · " + string.Format(L["ReportUnconfirmed"], report.Unconfirmed) : string.Empty;
            return info + " · " + made + unconfirmed;
        }
    }

    public string ReportEmptyHint => SelectedTopic is { } topic && ReportMeetings(topic).Count == 0 && !topic.Sources.Any(s => s.ParsedAt != null)
        ? L["ReportNoMaterial"]
        : L["ReportHint"];

    public IReadOnlyList<ExportFormatOption> ReportExportFormats =>
    [
        new(ExportFormat.Html, L["ExportFormatHtml"]),
        new(ExportFormat.Docx, L["ExportFormatDocx"]),
        new(ExportFormat.Pdf, L["ExportFormatPdf"]),
        new(ExportFormat.Markdown, L["ExportFormatMarkdown"])
    ];

    /// <summary>The rows of «Сохранить ▾»: a report also saves as a page.</summary>
    public IReadOnlyList<ExportFormatOption> ExportFormatsFor(string what) => what == ExportReport ? ReportExportFormats : ExportFormats;

    private void InitializeReport()
    {
        MakeReportCommand = new RelayCommand(async () => await MakeReportAsync(), () => _reportBusyTopicId == null && IsReportAvailable && CanMakeReport(SelectedTopic));
        CopyReportCommand = new RelayCommand(() => CopyToClipboard(GroupReport.ForExport(_reportText)), () => HasReport);
        MarkdownLinks.OpenInApp = url => RunOnUi(() => OpenReplioLink(url));
        MarkdownLinks.DescribeInApp = DescribeReplioLink;
    }

    private bool CanMakeReport(SessionTopic? topic) =>
        topic != null && (ReportMeetings(topic).Count > 0 || topic.Sources.Any(s => s.ParsedAt != null));

    private List<SessionSummary> ReportMeetings(SessionTopic topic) =>
        CompletedSessions.Where(s => s.TopicId == topic.Id && s.ImportState == null).OrderBy(s => s.StartedAt).ToList();

    private string ReportStamp(SessionTopic topic) =>
        KnowledgeStore.Hash(string.Join("|", ReportMeetings(topic).Select(s =>
            s.Id + ":" + (s.SummaryText?.Length ?? 0) + ":" + (s.SummaryUpdatedAt?.Ticks ?? 0))) + "|" + ComputeSourcesStamp(topic));

    private bool IsEnglishOutput => string.Equals(_settings.OutputLanguage, "en", StringComparison.OrdinalIgnoreCase);

    /// <summary>The tab is shown, another group opened, or its meetings changed: the report with today's tasks.</summary>
    private void RefreshReport()
    {
        if (!ShowReportPanel && _reportText.Length == 0)
        {
            OnPropertyChanged(nameof(IsReportOutdated));   // the dot on the tab
            return;
        }

        SessionTopic? topic = ShowReportPanel ? SelectedTopic : null;
        if (topic?.Report is { Text.Length: > 0 } report)
        {
            _reportTasks = GroupReport.Tasks(ReportMeetings(topic), DateTime.Now);
            _reportText = GroupReport.WithTasks(report.Text, _reportTasks, IsEnglishOutput);
        }
        else
        {
            _reportTasks = [];
            _reportText = string.Empty;
        }

        OnReportChanged();
    }

    private void OnReportChanged()
    {
        foreach (string name in new[]
        {
            nameof(ReportText), nameof(HasReport), nameof(IsReportBusy), nameof(IsReportAvailable), nameof(IsReportLocked),
            nameof(ShowReportUpgrade), nameof(ReportLockedText), nameof(IsReportOutdated), nameof(MakeReportText), nameof(IsReportOnTrack),
            nameof(IsReportAtRisk), nameof(IsReportOffTrack), nameof(HasReportStatus), nameof(ReportStatusTitle), nameof(ReportInfo),
            nameof(ReportEmptyHint)
        })
        {
            OnPropertyChanged(name);
        }

        MakeReportCommand?.RaiseCanExecuteChanged();
        CopyReportCommand?.RaiseCanExecuteChanged();
    }

    private async Task MakeReportAsync()
    {
        if (_reportBusyTopicId != null || SelectedTopic is not { } topic || !IsReportAvailable)
        {
            return;
        }

        if (!TryValidateAssistSettings(out string settingsError))
        {
            NotificationRequested?.Invoke(L["ErrorTitle"], settingsError, true);
            return;
        }

        _reportBusyTopicId = topic.Id;
        OnReportChanged();
        try
        {
            List<SessionSummary> meetings = ReportMeetings(topic);
            List<KnowledgeSource> sources = topic.Sources.Where(s => s.ParsedAt != null).ToList();
            string topicId = topic.Id;
            AssistOptions options = BuildAssistOptions();
            string stamp = ReportStamp(topic);
            bool english = IsEnglishOutput;
            TopicReport? previous = topic.Report;
            (AssistResult result, GroupReportResult report, List<TopicReportTask> tasks) = await Task.Run(async () =>
            {
                var documents = new List<ReportDocument>();
                foreach (KnowledgeSource source in sources)
                {
                    try
                    {
                        string markdown = _knowledgeStore.ReadSource(topicId, source.Id);
                        if (!string.IsNullOrWhiteSpace(markdown))
                        {
                            documents.Add(new ReportDocument(source, markdown));
                        }
                    }
                    catch (Exception ex)
                    {
                        AppendLog("[report] Material not read: " + ex.Message);
                    }
                }

                var input = new GroupReportInput
                {
                    GroupName = topic.Name,
                    TopicId = topicId,
                    Meetings = meetings,
                    Documents = documents,
                    Previous = previous,
                    Now = DateTime.Now,
                    English = english
                };
                (AssistResult made, GroupReportResult finished) = await _conversationAssistService.BuildGroupReportAsync(input, options);
                return (made, finished, GroupReport.Tasks(meetings, input.Now));
            });
            if (string.IsNullOrWhiteSpace(report.Markdown) || report.Cited == 0 && report.Status.Length == 0)
            {
                throw new InvalidOperationException(L["TopicKnowledgeEmptyAnswer"]);
            }

            topic.Report = new TopicReport
            {
                Text = report.Markdown,
                MadeAt = DateTime.Now,
                Status = report.Status,
                StatusReason = report.StatusReason,
                Stamp = stamp,
                Meetings = meetings.Count,
                Documents = sources.Count,
                Unconfirmed = report.Unconfirmed,
                Tasks = tasks,
                CostRub = result.Usage?.CostRub
            };
            SaveTopics();
            string cost = result.Usage?.CostRub is double rub ? $", {rub:0.##} ₽" : string.Empty;
            AppendLog($"[report] Group report: {meetings.Count} meeting(s), {sources.Count} material(s), {report.Cited} source(s) cited, " +
                $"{report.Unconfirmed} unconfirmed, tokens={result.Usage?.TotalTokens ?? 0}{cost}.");
        }
        catch (Exception ex)
        {
            AppendLog("[report] Group report failed: " + ex.Message);
            NotificationRequested?.Invoke(L["ErrorTitle"], $"{L["OpenAiRequestFailed"]}\n{ex.Message}", true);
        }
        finally
        {
            _reportBusyTopicId = null;
            RefreshReport();
            OnReportChanged();
        }
    }

    // ===== Links of the report =====

    /// <summary>A meeting's link opens it on «Транскрипт» at the line; a material's link opens it in «База знаний».</summary>
    private void OpenReplioLink(string url)
    {
        (string? sessionId, int? line, string? topicId, string? sourceId) = GroupReport.ParseLink(url);
        if (sessionId != null)
        {
            SessionSummary? session = CompletedSessions.FirstOrDefault(s => s.Id == sessionId);
            if (session == null)
            {
                ShowFeedback(L["ReportMeetingGone"]);
                return;
            }

            OpenSession(session);
            if (line is int index && index >= 0 && index < session.Transcript.Count)
            {
                SelectedSessionTab = "Transcript";
                TranscriptLineRequested?.Invoke(session.Transcript[index]);
            }
            else
            {
                SelectedSessionTab = "Summary";
            }

            return;
        }

        if (topicId != null && sourceId != null)
        {
            if (_topics.FirstOrDefault(t => t.Id == topicId)?.Sources.Any(s => s.Id == sourceId) != true)
            {
                ShowFeedback(L["ReportSourceGone"]);
                return;
            }

            if (OpenTopicTab(topicId, TopicTabKnowledge))
            {
                SelectedKnowledgeItem = KnowledgeItems.FirstOrDefault(item => item.Id == sourceId) ?? SelectedKnowledgeItem;
            }
        }
    }

    /// <summary>What a link points to, for the hint in the app and the saved page.</summary>
    private ReportQuote? QuoteOf(string url)
    {
        (string? sessionId, int? line, string? topicId, string? sourceId) = GroupReport.ParseLink(url);
        bool english = IsEnglishInterface;
        if (sessionId != null)
        {
            if (CompletedSessions.FirstOrDefault(s => s.Id == sessionId) is not { } session)
            {
                return null;
            }

            string when = GroupReport.LongDate(session.StartedAt, english) + ", " + session.StartedAt.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (line is int index && index >= 0 && index < session.Transcript.Count && session.Transcript[index] is { IsMarker: false } item)
            {
                string speaker = !string.IsNullOrWhiteSpace(item.SpeakerName)
                    ? item.SpeakerName.Trim()
                    : item.Source == SessionSource.Mic ? L["ReportSpeakerMe"] : L["ReportSpeakerOther"];
                string said = item.Text.Trim();
                if (said.Length > 600)
                {
                    said = said[..600] + "…";
                }

                return new ReportQuote(session.Title, when + " · " + item.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture), speaker + ": «" + said + "»");
            }

            return new ReportQuote(session.Title, when, FirstPoints(session.SummaryText, 420));
        }

        if (topicId != null && sourceId != null &&
            _topics.FirstOrDefault(t => t.Id == topicId)?.Sources.FirstOrDefault(s => s.Id == sourceId) is { } source)
        {
            return new ReportQuote(source.Title, L["ReportMaterial"], string.Empty);
        }

        return null;
    }

    private string? DescribeReplioLink(string url)
    {
        if (QuoteOf(url) is not { } quote)
        {
            return null;
        }

        return string.Join("\n", new[] { quote.Text, quote.Title + " · " + quote.When }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    /// <summary>The start of a summary's «Главное» for the hint of a meeting: a few lines, no headings.</summary>
    private static string FirstPoints(string? summary, int maxChars)
    {
        var lines = (summary ?? string.Empty).Replace("\r\n", "\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith('|'))
            .Take(4);
        string text = string.Join("\n", lines).Replace("**", string.Empty);
        return text.Length > maxChars ? text[..maxChars].TrimEnd() + "…" : text;
    }

    // ===== Files and Telegram =====

    private async Task ExportReportAsync(ExportFormat format)
    {
        if (SelectedTopic is not { Report: { } report } topic || !HasReport)
        {
            ShowFeedback(L["ExportEmpty"]);
            return;
        }

        string markdown = _reportText;
        List<TopicReportTask> tasks = _reportTasks.ToList();
        bool english = IsEnglishOutput;
        string subtitle = L["ReportKind"] + " · " + report.MadeAt.ToString(IsEnglishInterface ? "MMMM d, yyyy, HH:mm" : "d MMMM yyyy, HH:mm", CultureInfo.CurrentUICulture) +
            (HasReportStatus ? " · " + ReportStatusTitle : string.Empty);
        try
        {
            byte[] content;
            if (format == ExportFormat.Html)
            {
                var quotes = new Dictionary<string, ReportQuote>(StringComparer.Ordinal);
                foreach (string url in GroupReport.Links(markdown).Concat(tasks.Select(t => GroupReport.MeetingLink(t.SessionId))).Distinct())
                {
                    if (QuoteOf(url) is { } quote)
                    {
                        quotes[url] = quote;
                    }
                }

                var page = new GroupReportPage { Group = topic.Name, Report = report, Markdown = markdown, Tasks = tasks, Quotes = quotes, English = english };
                content = await Task.Run(() => GroupReportHtml.Build(page));
            }
            else
            {
                ExportDocument document = SessionExport.FromMarkdown(topic.Name, subtitle, GroupReport.ForExport(markdown));
                content = await Task.Run(() => SessionExport.Build(document, format));
            }

            string? saved = await SaveFileAsync(
                L["ExportSaveTitle"],
                SessionExport.FileName(topic.Name + " — " + L["ReportKind"] + " " + report.MadeAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), format),
                ReportExportFormats.First(f => f.Format == format).Title,
                SessionExport.Extension(format),
                SessionExport.MimeType(format),
                content);
            if (saved != null)
            {
                ShowFeedback(string.Format(L["ExportSaved"], saved));
                AppendLog($"[export] report saved as .{SessionExport.Extension(format)}.");
            }
        }
        catch (Exception ex)
        {
            AppendLog("[export] report not saved: " + ex.Message);
            NotificationRequested?.Invoke(L["ErrorTitle"], string.Format(L["ExportFailed"], ex.Message), true);
        }
    }

    private IReadOnlyList<string>? ReportMessage()
    {
        if (!HasReport || SelectedTopic is not { Report: { } report } topic)
        {
            return null;
        }

        string made = report.MadeAt.ToString(IsEnglishInterface ? "MMMM d, HH:mm" : "d MMMM, HH:mm", CultureInfo.CurrentUICulture);
        string subtitle = made + (HasReportStatus ? " · " + ReportStatusTitle : string.Empty);
        return TelegramFormat.Split(TelegramFormat.Header(L["ReportKind"] + " · " + topic.Name, subtitle), TelegramFormat.FromMarkdown(GroupReport.ForExport(_reportText)));
    }
}
