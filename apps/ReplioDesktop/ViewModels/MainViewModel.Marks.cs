using ReplioDesktop.Models;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Важно» (Arteom 2026-11-28, plan v2, stage 1, like the button of a voice recorder): during a meeting a key, the ⭐ on
/// the floating bar or on the phone's call button marks the moment. The mark is a line of the transcript where the
/// meeting is now; the summary gets a «Отмечено важным» block that says what was being discussed at each mark.
/// </summary>
public partial class MainViewModel
{
    /// <summary>Two presses within this time are one mark (a double tap, a key held down).</summary>
    private static readonly TimeSpan MarkRepeatGap = TimeSpan.FromSeconds(2);

    private DateTime _lastMarkAt = DateTime.MinValue;

    /// <summary>The number of the mark just made, 0 when nothing is being recorded.</summary>
    public event Action<int>? MarkAdded;

    public RelayCommand MarkImportantCommand { get; private set; } = null!;

    private void InitializeMarks()
    {
        MarkImportantCommand = new RelayCommand(() => MarkImportant());
    }

    /// <summary>Marks the moment of the meeting being recorded. Returns the mark's number, 0 when there is no recording.</summary>
    public int MarkImportant()
    {
        string? sessionId = _currentSessionId;
        if (!IsCapturing || string.IsNullOrWhiteSpace(sessionId))
        {
            OverlayNoticeRequested?.Invoke(L["MarkNotRecording"]);
            MarkAdded?.Invoke(0);
            return 0;
        }

        DateTime now = DateTime.Now;
        if (now - _lastMarkAt < MarkRepeatGap)
        {
            return 0;
        }

        _lastMarkAt = now;
        string template = L["MarkLineText"];
        SessionTranscriptItem? line = _sessionLifecycleService.AddMark(sessionId, number =>
        {
            string label = "⭐ " + string.Format(template, number);
            return new SessionTranscriptItem
            {
                Timestamp = now,
                Source = SessionSource.Mic,
                SpeakerName = string.Empty,
                RawText = label,
                Text = label,
                FormattedText = label,
                // What the summary model sees; ConversationAssistService explains the marker.
                SummaryReadyText = $"[важно {number}] Пользователь отметил этот момент как важный"
            };
        });
        if (line?.Mark is not int mark)
        {
            return 0;
        }

        if (SelectedSession?.Id == sessionId)
        {
            AddLineToTranscriptView(line);
        }

        AppendLog($"[mark] Important moment {mark} marked.");
        // ⭐ answers first: with ⭐ open on the floating bar its «✓ N» is enough, and the notice is not repeated there.
        MarkAdded?.Invoke(mark);
        OverlayNoticeRequested?.Invoke(string.Format(L["MarkSavedNotice"], mark));
        return mark;
    }
}
