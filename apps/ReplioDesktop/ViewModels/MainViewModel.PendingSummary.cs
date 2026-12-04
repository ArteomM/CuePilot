using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// A meeting must not get lost between the end of its recording and its summary. «Стоп» puts the meeting in the list
/// and on disk first (SessionLifecycleService.EndRecording), then asks for the summary. When the app closes, is killed
/// by an installer or falls before that, or before «Стоп» at all, the next launch ends the recording where it last
/// heard something and makes its summary, name and the group's update, as after any meeting.
/// </summary>
public partial class MainViewModel
{
    /// <summary>A summary that keeps failing (or taking the app down with it) is not started again after this many tries.</summary>
    private const int MaxSummaryAttempts = 2;

    private readonly HashSet<string> _summariesInProgress = [];

    /// <summary>On launch nothing records yet: this device's recordings still «идёт» were cut short and are ended.</summary>
    private void EndInterruptedRecordingsOnLaunch()
    {
        IReadOnlyList<string> ended = _sessionLifecycleService.EndInterruptedRecordings(_settings.ReplioDeviceId);
        if (ended.Count > 0)
        {
            AppendLog($"[session] {ended.Count} interrupted recording(s) ended on launch; their summary follows.");
        }
    }

    /// <summary>
    /// The meetings waiting for a summary get it one after another, <paramref name="delay"/> later (on launch the window
    /// and the account come first).
    /// </summary>
    private async Task ResumePendingSummariesAsync(TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            foreach (SessionSummary session in _sessionLifecycleService.LoadPendingSummaries())
            {
                if (_summariesInProgress.Contains(session.Id))
                {
                    continue;
                }

                if (session.SummaryAttempts >= MaxSummaryAttempts)
                {
                    // Tried and never finished: the meeting keeps its last lines; «Обновить итоги» can still make one.
                    _sessionLifecycleService.FinishSummary(session.Id, SummaryWithoutAi(session));
                    AppendLog($"[session] Summary of an interrupted recording given up after {session.SummaryAttempts} tries: {session.Id}");
                    RefreshSessionList();
                    continue;
                }

                AppendLog($"[session] Making the summary of an interrupted recording: {session.Id}");
                await SummarizeEndedRecordingAsync(session.Id);
            }
        }
        catch (Exception ex)
        {
            AppendLog("[session] Pending summaries skipped: " + ex.Message);
        }
    }

    /// <summary>
    /// The summary of a recording that has ended (<see cref="SessionSummary.SummaryPending"/>), then its name, Telegram,
    /// the CRM and the group's update in the background, as after «Стоп».
    /// </summary>
    private async Task SummarizeEndedRecordingAsync(string sessionId)
    {
        if (!_summariesInProgress.Add(sessionId))
        {
            return;
        }

        try
        {
            SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
            if (session is not { SummaryPending: true })
            {
                return;
            }

            if (IsEmptyRecording(session))
            {
                // Cut short before anything was heard: no AI call, the note and the name of an empty recording.
                _sessionLifecycleService.FinishSummary(sessionId, L["EmptySessionSummary"]);
                if (SessionTitles.IsAutomatic(session, TopicNameOf(session)))
                {
                    string core = L["EmptySessionTitle"];
                    _sessionLifecycleService.SetAutoTitle(sessionId, SessionTitles.Compose(TopicNameOf(session), core), core);
                    _sessionLifecycleService.Flush();
                }

                ApplyRenamedSession(sessionId);
                return;
            }

            session.ImportProgress = L["ImportBadgeSummary"];
            if (SelectedSession?.Id == sessionId)
            {
                CurrentSessionSummary = L["RecordingSummaryPendingNote"];
            }

            _sessionLifecycleService.BeginSummaryAttempt(sessionId);
            string summary;
            try
            {
                summary = await BuildFinalSessionSummaryAsync(session);
            }
            finally
            {
                session.ImportProgress = string.Empty;
            }

            if (_sessionLifecycleService.GetById(sessionId) == null)
            {
                // Deleted while the summary was being made.
                return;
            }

            _sessionLifecycleService.FinishSummary(sessionId, summary);
            RefreshSessionList();
            if (SelectedSession?.Id == sessionId)
            {
                CurrentSessionSummary = BuildSummaryText(session);
            }

            // Not named during the call: the name comes from the summary, in the background; then to Telegram.
            _ = TitleThenShareAsync(sessionId, summary);
            // A meeting of a topic brings the topic's «Сводка» and graph up to date by itself.
            _ = AutoActualizeTopicAfterSessionAsync(sessionId);
        }
        finally
        {
            _summariesInProgress.Remove(sessionId);
        }
    }

    /// <summary>What a meeting keeps when no AI summary is made: its last lines and the screenshots' list.</summary>
    private static string SummaryWithoutAi(SessionSummary session) =>
        SessionScreenshots.ApplyToSummary(session.Transcript.Count > 0 ? TranscriptTailText(session) : string.Empty, session.Screenshots);

    /// <summary>The last lines of the transcript: the summary of a meeting that has none.</summary>
    private static string TranscriptTailText(SessionSummary session) =>
        string.Join(Environment.NewLine, session.Transcript.TakeLast(8).Select(t => "• " + t.Text));
}
