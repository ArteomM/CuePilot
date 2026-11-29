using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A small card in the corner of the screen: a question with two answers (CallPromptWindow).</summary>
/// <param name="Sticky">Stays until answered; otherwise it goes away by itself after half a minute.</param>
public sealed record CallPrompt(string Title, string Text, string PrimaryText, string SecondaryText, Action Primary, Action? Secondary, bool Sticky);

/// <summary>
/// «Начать запись?» (Arteom 2026-11-28, plan v2, stage 2): when Zoom, Телемост, Teams, Telegram or a call in the
/// browser takes the microphone, a card in the corner offers to record it; when the call being recorded lets the
/// microphone go, it asks whether to stop. The platform says which apps hold the microphone (CreateCallProbe:
/// the Windows privacy records, CoreAudio on the Mac); the phone has its own call button.
/// </summary>
public partial class MainViewModel
{
    private CallWatcher? _callWatcher;
    private string? _activeCallApp;
    private string? _callBeingRecorded;

    /// <summary>Show a card in the corner of the screen.</summary>
    public event Action<CallPrompt>? CallPromptRequested;

    /// <summary>Close the card: the recording started or stopped another way.</summary>
    public event Action? CallPromptCloseRequested;

    /// <summary>Settings show the switch only where calls can be noticed (the computer).</summary>
    public bool IsCallOfferSupported => _callWatcher != null;

    public bool OfferCallRecording
    {
        get => _settings.OfferCallRecording;
        set
        {
            if (_settings.OfferCallRecording == value)
            {
                return;
            }

            _settings.OfferCallRecording = value;
            PersistSettingsQuietly();
            ConfigureCallWatcher();
            OnPropertyChanged();
        }
    }

    private void InitializeCallOffer()
    {
        Func<IReadOnlyList<string>>? probe = CreateCallProbe();
        if (probe == null)
        {
            return;
        }

        _callWatcher = new CallWatcher(probe);
        _callWatcher.Log += AppendLogFromWorker;
        _callWatcher.CallStarted += app => RunOnUi(() => OnCallStarted(app));
        _callWatcher.CallEnded += app => RunOnUi(() => OnCallEnded(app));
        ConfigureCallWatcher();
    }

    private void ConfigureCallWatcher()
    {
        if (_callWatcher == null)
        {
            return;
        }

        if (_settings.OfferCallRecording)
        {
            _callWatcher.Start();
        }
        else
        {
            _callWatcher.Stop();
            _activeCallApp = null;
        }
    }

    /// <summary>«в Zoom», «в браузере».</summary>
    private string CallAppText(string app) => app == CallApps.Browser ? L["CallAppBrowser"] : app;

    private void OnCallStarted(string app)
    {
        _activeCallApp = app;
        if (!_settings.OfferCallRecording || IsCapturing || IsSoundCheckRunning)
        {
            return;
        }

        CalendarEvent? meeting = CalendarEventAt(DateTime.Now);
        CallPromptRequested?.Invoke(new CallPrompt(
            meeting is { Title.Length: > 0 } ? string.Format(L["CallOfferEventTitle"], meeting.Title) : string.Format(L["CallOfferTitle"], CallAppText(app)),
            L["CallOfferText"],
            L["CallOfferRecord"],
            L["CallOfferLater"],
            () =>
            {
                if (IsCapturing)
                {
                    return;
                }

                _callBeingRecorded = app;
                AppendLog($"[calls] Recording the call in {app}.");
                StartCaptureCommand.Execute(null);
            },
            () => AppendLog($"[calls] Not recording the call in {app}."),
            Sticky: false));
    }

    private void OnCallEnded(string app)
    {
        if (_activeCallApp == app)
        {
            _activeCallApp = null;
        }

        if (!IsCapturing || _callBeingRecorded != app)
        {
            return;
        }

        CallPromptRequested?.Invoke(new CallPrompt(
            string.Format(L["CallEndedTitle"], CallAppText(app)),
            L["CallEndedText"],
            L["CallEndedStop"],
            L["CallEndedContinue"],
            () =>
            {
                if (IsCapturing)
                {
                    AppendLog($"[calls] The call in {app} ended: recording stopped.");
                    StopCaptureCommand.Execute(null);
                }
            },
            () => AppendLog($"[calls] The call in {app} ended: recording goes on."),
            Sticky: true));
    }

    /// <summary>A recording started during a call is that call's; a card left on the screen is no longer needed.</summary>
    private void OnCaptureStateChangedForCalls(bool running)
    {
        if (running)
        {
            _callBeingRecorded ??= _activeCallApp;
        }
        else
        {
            _callBeingRecorded = null;
        }

        CallPromptCloseRequested?.Invoke();
    }
}
