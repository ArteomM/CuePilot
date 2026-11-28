using System.Globalization;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A row of «Звук встреч» in Settings.</summary>
public sealed record MeetingAudioKeepOption(string Code, string Title)
{
    public override string ToString() => Title;
}

/// <summary>
/// «Звук встречи» (Arteom 2026-11-28, plan v2 stage 2): a meeting keeps its sound (MeetingAudioFiles, about 5 MB an
/// hour per side), «Транскрипт» gets a player, and ▶ next to a line plays the meeting from that line. Settings choose
/// to keep the sound 30 days (the default), always or not at all. The sound never leaves the device.
/// </summary>
public partial class MainViewModel
{
    private MeetingAudioPlayer? _audioPlayer;
    private Timer? _audioTimer;
    private string _audioSessionId = string.Empty;
    private bool _hasMeetingAudio;
    private double _audioDuration;
    private double _audioPosition;
    private Timer? _audioSeekTimer;
    private double _audioSeekTarget = -1;

    public RelayCommand ToggleAudioCommand { get; private set; } = null!;
    public RelayCommand PlayFromLineCommand { get; private set; } = null!;

    private MeetingAudioPlayer AudioPlayer
    {
        get
        {
            if (_audioPlayer == null)
            {
                _audioPlayer = new MeetingAudioPlayer(CreatePcmOutput);
                _audioPlayer.Ended += () => RunOnUi(OnAudioStateChanged);
            }

            return _audioPlayer;
        }
    }

    private void InitializeMeetingAudio()
    {
        ToggleAudioCommand = new RelayCommand(ToggleAudio, () => HasMeetingAudio);
        PlayFromLineCommand = new RelayCommand(parameter =>
        {
            if (parameter is SessionTranscriptItem { AudioAt: double at })
            {
                // A little before the line: recognition cuts chunks at pauses, the first word must not be lost.
                PlayAudioFrom(Math.Max(0, at - 0.6));
            }
        });
        _captureOrchestrator.AudioSaved += _ => RunOnUi(() => RefreshMeetingAudio());

        // Sound older than the setting allows goes away in the background at every start.
        string policy = _settings.MeetingAudioKeep;
        _ = Task.Run(() =>
        {
            int removed = MeetingAudioFiles.Cleanup(policy, DateTime.Now);
            if (removed > 0)
            {
                RunOnUi(() => AppendLog($"[audio] {removed} old sound file(s) removed."));
            }
        });
    }

    // ===== Settings: «Звук встреч» =====

    public IReadOnlyList<MeetingAudioKeepOption> MeetingAudioKeepOptions =>
    [
        new(MeetingAudioFiles.Keep30Days, L["MeetingAudioKeep30"]),
        new(MeetingAudioFiles.KeepAlways, L["MeetingAudioKeepAlways"]),
        new(MeetingAudioFiles.KeepNever, L["MeetingAudioKeepNever"])
    ];

    public MeetingAudioKeepOption SelectedMeetingAudioKeep
    {
        get => MeetingAudioKeepOptions.FirstOrDefault(o => o.Code == _settings.MeetingAudioKeep) ?? MeetingAudioKeepOptions[0];
        set
        {
            if (value == null || value.Code == _settings.MeetingAudioKeep)
            {
                return;
            }

            _settings.MeetingAudioKeep = value.Code;
            PersistSettingsQuietly();
            OnPropertyChanged();
            AppendLog("[settings] Meeting sound: " + value.Code + ".");
        }
    }

    /// <summary>«--audio-out» of a new recording or file: empty when the sound is not kept.</summary>
    private string MeetingAudioBaseFor(string sessionId) =>
        MeetingAudioFiles.ShouldKeep(_settings.MeetingAudioKeep) ? MeetingAudioFiles.Base(sessionId) : string.Empty;

    // ===== The player =====

    /// <summary>The open meeting has kept sound and is not being recorded or made from a file right now.</summary>
    public bool HasMeetingAudio
    {
        get => _hasMeetingAudio;
        private set
        {
            if (_hasMeetingAudio == value)
            {
                return;
            }

            _hasMeetingAudio = value;
            OnPropertyChanged();
            ToggleAudioCommand?.RaiseCanExecuteChanged();
        }
    }

    public bool IsAudioPlaying => _audioPlayer?.IsPlaying == true;

    public double AudioDuration
    {
        get => _audioDuration;
        private set
        {
            _audioDuration = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AudioTimeText));
        }
    }

    /// <summary>The slider: the second heard now; moving it plays from there.</summary>
    public double AudioPosition
    {
        get => _audioPosition;
        set
        {
            if (Math.Abs(value - _audioPosition) < 0.05)
            {
                return;
            }

            _audioPosition = value;
            if (_audioPlayer?.IsOpen == true)
            {
                // Dragging the slider moves it many times a second: the sound jumps once it stops for a moment.
                _audioSeekTarget = value;
                _audioSeekTimer ??= new Timer(_ => RunOnUi(() =>
                {
                    double target = _audioSeekTarget;
                    _audioSeekTarget = -1;
                    if (target >= 0 && _audioPlayer?.IsOpen == true)
                    {
                        _audioPlayer.Seek(target);
                    }
                }));
                _audioSeekTimer.Change(150, Timeout.Infinite);
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(AudioTimeText));
        }
    }

    /// <summary>«03:12 / 45:20».</summary>
    public string AudioTimeText => FormatAudioTime(_audioPosition, _audioDuration) + " / " + FormatAudioTime(_audioDuration, _audioDuration);

    public string AudioPlayGlyph => IsAudioPlaying ? "❚❚" : "▶";

    public string AudioPlayTip => IsAudioPlaying ? L["AudioPause"] : L["AudioPlay"];

    private static string FormatAudioTime(double seconds, double total)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return total >= 3600
            ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>The meeting just opened (or its recording just ended): its sound, if any, is ready to play.</summary>
    private void RefreshMeetingAudio()
    {
        SessionSummary? session = SelectedSession;
        string id = session?.Id ?? string.Empty;
        bool busy = session == null
            || (IsCapturing && id == _currentSessionId)
            || session.ImportState != null;
        if (id != _audioSessionId || busy)
        {
            _audioPlayer?.Close();
            StopAudioTimer();
            _audioSessionId = string.Empty;
            _audioPosition = 0;
            AudioDuration = 0;
            OnAudioStateChanged();
        }

        if (busy)
        {
            HasMeetingAudio = false;
            return;
        }

        if (id == _audioSessionId && HasMeetingAudio)
        {
            return;
        }

        HasMeetingAudio = false;
        // Reading the files' length touches the disk: off the UI thread.
        _ = Task.Run(() =>
        {
            IReadOnlyList<string> tracks = MeetingAudioFiles.Tracks(id);
            double duration = tracks.Count > 0 ? MeetingAudioFiles.Duration(tracks) : 0;
            RunOnUi(() =>
            {
                if (SelectedSession?.Id != id || duration <= 0)
                {
                    return;
                }

                _audioSessionId = id;
                AudioPlayer.Open(tracks);
                AudioDuration = AudioPlayer.Duration;
                _audioPosition = 0;
                OnPropertyChanged(nameof(AudioPosition));
                OnPropertyChanged(nameof(AudioTimeText));
                HasMeetingAudio = true;
            });
        });
    }

    private void ToggleAudio()
    {
        if (!HasMeetingAudio)
        {
            return;
        }

        if (IsAudioPlaying)
        {
            AudioPlayer.Pause();
            _audioPosition = AudioPlayer.Position;
            OnAudioStateChanged();
            return;
        }

        PlayAudioFrom(_audioPosition >= _audioDuration - 0.5 ? 0 : _audioPosition);
    }

    private void PlayAudioFrom(double seconds)
    {
        if (!HasMeetingAudio)
        {
            ShowFeedback(L["AudioNotKept"]);
            return;
        }

        if (!AudioPlayer.Play(seconds))
        {
            ShowFeedback(L["AudioNoOutput"]);
            return;
        }

        _audioPosition = seconds;
        StartAudioTimer();
        OnAudioStateChanged();
    }

    private void OnAudioStateChanged()
    {
        if (_audioPlayer is { IsPlaying: false } player && player.IsOpen)
        {
            _audioPosition = player.Position;
            StopAudioTimer();
        }

        OnPropertyChanged(nameof(IsAudioPlaying));
        OnPropertyChanged(nameof(AudioPlayGlyph));
        OnPropertyChanged(nameof(AudioPlayTip));
        OnPropertyChanged(nameof(AudioPosition));
        OnPropertyChanged(nameof(AudioTimeText));
    }

    private void StartAudioTimer()
    {
        _audioTimer ??= new Timer(_ => RunOnUi(() =>
        {
            if (_audioPlayer is not { IsPlaying: true } player || _audioSeekTarget >= 0)
            {
                return;
            }

            _audioPosition = player.Position;
            OnPropertyChanged(nameof(AudioPosition));
            OnPropertyChanged(nameof(AudioTimeText));
        }));
        _audioTimer.Change(TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    private void StopAudioTimer() => _audioTimer?.Change(Timeout.Infinite, Timeout.Infinite);

    /// <summary>The meeting is deleted: its sound goes too.</summary>
    private void DeleteMeetingAudio(string sessionId)
    {
        if (_audioSessionId == sessionId)
        {
            _audioPlayer?.Close();
            _audioSessionId = string.Empty;
            HasMeetingAudio = false;
        }

        _ = Task.Run(() => MeetingAudioFiles.Delete(sessionId));
    }

    private void DisposeMeetingAudio()
    {
        _audioTimer?.Dispose();
        _audioSeekTimer?.Dispose();
        _audioPlayer?.Dispose();
    }
}
