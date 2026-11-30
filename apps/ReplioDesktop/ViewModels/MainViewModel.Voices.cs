using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Кто говорит» (Arteom 2026-11-28, plan v2 stage 2: «разделение собеседников после встречи»). After a meeting with
/// kept sound the voices are found on the device (VoiceSeparation in DesktopCapture, in the app on the phone): the other
/// side of a call becomes «Собеседник 1», «Собеседник 2»…, a meeting in a room or a file «Участник 1»… The transcript
/// shows who speaks above each turn; a click on the name renames that person in the whole meeting, and the name is
/// remembered in the group (stage 1 tail: «имя собеседника запоминается в группе»). A file becomes a meeting with its
/// voices before its summary is made; a live recording gets them in the background after its summary.
/// </summary>
public partial class MainViewModel
{
    private static readonly string[] SpeakerPalette =
        ["#2FBF95", "#5B8DEF", "#E39B2D", "#B86BD8", "#E06464", "#3FA9D6", "#8C9A3A", "#D46BA0"];

    private readonly SemaphoreSlim _voicesGate = new(1, 1);
    private readonly HashSet<string> _voicesPending = [];
    private readonly Dictionary<string, string> _speakerColors = [];
    private string _voicesRunningId = string.Empty;
    private string _voicesPhase = string.Empty;
    private double _voicesProgress;
    private string _recordingAudioId = string.Empty;
    private string? _lastSpeakerKey;
    private SessionTranscriptItem? _renameSpeakerLine;
    private string _renameSpeakerName = string.Empty;

    /// <summary>«Кто говорит ▾»: 0 finds the voices by itself, 2…6 when the user knows how many people spoke.</summary>
    public RelayCommand FindVoicesCommand { get; private set; } = null!;

    private void InitializeVoices()
    {
        FindVoicesCommand = new RelayCommand(parameter =>
        {
            int speakers = parameter switch
            {
                int n => n,
                string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) => n,
                _ => 0
            };
            if (SelectedSession is { } session)
            {
                QueueVoices(session.Id, speakers, manual: true);
            }
        });
        // The recording's sound is complete once DesktopCapture has written it: its voices can be looked for.
        _captureOrchestrator.AudioSaved += _ => RunOnUi(() =>
        {
            string id = _recordingAudioId;
            _recordingAudioId = string.Empty;
            if (id.Length > 0 && _settings.FindVoices)
            {
                QueueVoices(id, 0, manual: false);
            }
        });
    }

    /// <summary>«--audio-out» of a live recording; remembers the meeting, whose voices are looked for when its sound is saved.</summary>
    private string RecordingAudioBaseFor(string sessionId)
    {
        string audioBase = MeetingAudioBaseFor(sessionId);
        _recordingAudioId = audioBase.Length > 0 ? sessionId : string.Empty;
        return audioBase;
    }

    // ===== Settings =====

    /// <summary>Settings → «Звук встреч»: look for the voices after every meeting (on by default).</summary>
    public bool FindVoicesAutomatically
    {
        get => _settings.FindVoices;
        set
        {
            if (_settings.FindVoices == value)
            {
                return;
            }

            _settings.FindVoices = value;
            PersistSettingsQuietly();
            OnPropertyChanged();
        }
    }

    // ===== State for the open meeting =====

    private bool IsVoicesBusyFor(string? id) =>
        id != null && (id == _voicesRunningId || _voicesPending.Contains(id));

    /// <summary>«Ищу, кто говорит… 40%» under the player while the open meeting's voices are looked for.</summary>
    public string VoicesStatus
    {
        get
        {
            string? id = SelectedSession?.Id;
            if (id == null || !IsVoicesBusyFor(id))
            {
                return string.Empty;
            }

            if (id != _voicesRunningId)
            {
                return L["VoicesQueued"];
            }

            int percent = (int)Math.Round(_voicesProgress * 100);
            return string.Format(L[_voicesPhase == "download" ? "VoicesDownloading" : "VoicesRunning"], percent);
        }
    }

    public bool HasVoicesStatus => VoicesStatus.Length > 0;

    /// <summary>«Кто говорит ▾» can start: the meeting kept its sound and its voices are not being looked for.</summary>
    public bool CanFindVoices => HasMeetingAudio && !IsVoicesBusyFor(SelectedSession?.Id);

    private void RaiseVoicesState()
    {
        OnPropertyChanged(nameof(VoicesStatus));
        OnPropertyChanged(nameof(HasVoicesStatus));
        OnPropertyChanged(nameof(CanFindVoices));
    }

    // ===== Looking for the voices =====

    private void QueueVoices(string sessionId, int speakers, bool manual)
    {
        if (IsVoicesBusyFor(sessionId))
        {
            return;
        }

        SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
        if (session == null || (!manual && session.Voices != null))
        {
            return;
        }

        _voicesPending.Add(sessionId);
        RaiseVoicesState();
        _ = RunVoicesAsync(sessionId, speakers, manual);
    }

    private async Task RunVoicesAsync(string sessionId, int speakers, bool manual)
    {
        try
        {
            // A recording is still being summarized when its sound is saved: the voices wait for the summary.
            for (int i = 0; i < 300 && _sessionLifecycleService.GetById(sessionId) is { Status: SessionStatus.Active } or { SummaryPending: true }; i++)
            {
                await Task.Delay(2000);
            }

            int found = await SeparateVoicesAsync(sessionId, speakers, CancellationToken.None);
            if (manual && SelectedSession?.Id == sessionId)
            {
                ShowFeedback(found >= 2 ? string.Format(L["VoicesFoundFeedback"], found) : L["VoicesOneFeedback"]);
            }
        }
        catch (Exception ex)
        {
            AppendLog("[voices] Failed: " + ex.Message);
            _sessionLifecycleService.SetNoVoices(sessionId);
            if (manual && SelectedSession?.Id == sessionId)
            {
                ShowFeedback(string.Format(L["VoicesFailed"], ex.Message));
            }
        }
        finally
        {
            _voicesPending.Remove(sessionId);
            RaiseVoicesState();
        }
    }

    /// <summary>
    /// Finds the voices of a meeting and gives them to its lines; the number of voices found (0 when there is nothing
    /// to look in). One meeting at a time: the work takes several cores for a few minutes per hour of sound.
    /// </summary>
    private async Task<int> SeparateVoicesAsync(string sessionId, int speakers, CancellationToken token)
    {
        await _voicesGate.WaitAsync(token);
        try
        {
            SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
            if (session == null || VoiceTrackFor(session) is not { } track)
            {
                return 0;
            }

            IVoiceSeparator? separator = CreateVoiceSeparator();
            if (separator == null)
            {
                return 0;
            }

            _voicesRunningId = sessionId;
            _voicesPending.Remove(sessionId);
            _voicesPhase = "download";
            _voicesProgress = 0;
            RaiseVoicesState();
            var progress = new Progress<double>(value =>
            {
                _voicesProgress = value;
                RaiseVoicesState();
            });
            await VoiceModels.EnsureAsync(progress, token);

            _voicesPhase = "run";
            _voicesProgress = 0;
            RaiseVoicesState();
            AppendLog($"[voices] Looking for voices in the {track.Name} sound of a meeting.");
            IReadOnlyList<VoiceStretch> stretches = await Task.Run(
                () => separator.SeparateAsync(track.Path, speakers, progress, AppendLogFromWorker, token), token);

            session = _sessionLifecycleService.GetById(sessionId);
            if (session == null)
            {
                return 0;
            }

            int expected = session.Transcript.Count;
            string baseName = track.BaseName;
            VoiceAssignment.Result result = VoiceAssignment.Apply(
                session.Transcript, track.OnTrack, stretches, n => string.Format(baseName, n));
            if (result.Voices.Count < 2)
            {
                // One voice: the lines keep their names («Я», «Собеседник», the name given to the other side).
                _sessionLifecycleService.SetNoVoices(sessionId);
                AppendLog("[voices] One voice: the transcript stays as it is.");
                return result.Voices.Count;
            }

            if (!_sessionLifecycleService.SetVoices(sessionId, expected, result.Lines, result.Voices, track.Name))
            {
                AppendLog("[voices] The meeting changed meanwhile: the voices are not applied.");
                return 0;
            }

            AppendLog($"[voices] {result.Voices.Count} voices found.");
            if (SelectedSession?.Id == sessionId)
            {
                SelectedSessionTranscript = new ObservableCollection<SessionTranscriptItem>(session.Transcript);
            }

            return result.Voices.Count;
        }
        finally
        {
            _voicesRunningId = string.Empty;
            _voicesGate.Release();
            RaiseVoicesState();
        }
    }

    private sealed record VoiceTrack(string Name, string Path, Func<SessionTranscriptItem, bool> OnTrack, string BaseName);

    /// <summary>
    /// Where to look: the file of a meeting made from a file; the other side of a call when they spoke; otherwise the
    /// microphone (a meeting in a room, the phone on the table).
    /// </summary>
    private VoiceTrack? VoiceTrackFor(SessionSummary session)
    {
        static bool Speech(SessionTranscriptItem line) => !line.IsMarker && !line.IsPrompter && line.AudioAt != null;
        static int Words(IEnumerable<SessionTranscriptItem> lines) =>
            lines.Sum(line => line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

        string participant = L["VoiceParticipant"];
        string file = MeetingAudioFiles.TrackPath(session.Id, "file");
        if (session.ImportedFrom != null && File.Exists(file))
        {
            return new VoiceTrack("file", file, line => Speech(line) && line.Source == SessionSource.System, participant);
        }

        List<SessionTranscriptItem> lines = session.Transcript.Where(Speech).ToList();
        string system = MeetingAudioFiles.TrackPath(session.Id, "system");
        if (Words(lines.Where(l => l.Source == SessionSource.System)) >= 15 && File.Exists(system))
        {
            return new VoiceTrack("system", system, line => Speech(line) && line.Source == SessionSource.System,
                GenericInterlocutorName + " {0}");
        }

        string mic = MeetingAudioFiles.TrackPath(session.Id, "mic");
        if (Words(lines.Where(l => l.Source == SessionSource.Mic)) >= 15 && File.Exists(mic))
        {
            return new VoiceTrack("mic", mic, line => Speech(line) && line.Source == SessionSource.Mic, participant);
        }

        return null;
    }

    // ===== Who speaks, in «Транскрипт» =====

    /// <summary>The open meeting's lines get the speaker's name above each turn and a colour per person.</summary>
    private void DecorateSpeakers(IEnumerable<SessionTranscriptItem> lines)
    {
        _speakerColors.Clear();
        _lastSpeakerKey = null;
        foreach (SessionTranscriptItem line in lines)
        {
            DecorateSpeaker(line);
        }
    }

    private void DecorateSpeaker(SessionTranscriptItem line)
    {
        if (line.IsMarker)
        {
            line.SpeakerHeader = string.Empty;
            return;
        }

        string name = SpeakerLabel(line);
        string key = (line.Source == SessionSource.Mic ? "m|" : "s|") + name;
        if (!_speakerColors.TryGetValue(key, out string? color))
        {
            color = SpeakerPalette[_speakerColors.Count % SpeakerPalette.Length];
            _speakerColors[key] = color;
        }

        line.SpeakerColor = color;
        line.SpeakerHeader = key == _lastSpeakerKey ? string.Empty : name;
        _lastSpeakerKey = key;
    }

    private string SpeakerLabel(SessionTranscriptItem line)
    {
        if (!string.IsNullOrWhiteSpace(line.SpeakerName) && line.SpeakerName != "Speaker 1" && line.SpeakerName != "Speaker 2")
        {
            return line.SpeakerName.Trim();
        }

        string configured = line.Source == SessionSource.Mic ? _settings.MicParticipantName : _settings.SystemParticipantName;
        return string.IsNullOrWhiteSpace(configured) ? L[line.Source == SessionSource.Mic ? "VoiceMe" : "VoiceOther"] : configured.Trim();
    }

    /// <summary>A line of the meeting on screen, with its speaker shown (live lines, marks, screenshots).</summary>
    private void AddLineToTranscriptView(SessionTranscriptItem line)
    {
        DecorateSpeaker(line);
        SelectedSessionTranscript.Add(line);
    }

    // ===== Naming a speaker =====

    /// <summary>The speaker being named: «Кто это?» above the box.</summary>
    public string RenameSpeakerTitle =>
        _renameSpeakerLine == null ? string.Empty : string.Format(L["VoiceRenameTitle"], SpeakerLabel(_renameSpeakerLine));

    public string RenameSpeakerName
    {
        get => _renameSpeakerName;
        set
        {
            _renameSpeakerName = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    /// <summary>Names to pick from: people of the meeting's group, then «Я».</summary>
    public IReadOnlyList<string> RenameSpeakerSuggestions { get; private set; } = [];

    public bool HasRenameSpeakerSuggestions => RenameSpeakerSuggestions.Count > 0;

    /// <summary>A click on a speaker's name: true when the box can open for it.</summary>
    public bool BeginRenameSpeaker(SessionTranscriptItem line)
    {
        if (SelectedSession is not { } session || line.IsMarker)
        {
            return false;
        }

        // «Я» during a recording: its next lines would still come as «Я».
        if (session.Status == SessionStatus.Active && line.Source == SessionSource.Mic && line.Voice == null)
        {
            return false;
        }

        _renameSpeakerLine = line;
        RenameSpeakerName = SpeakerLabel(line);
        string me = SpeakerLabelFor(SessionSource.Mic);
        var names = new List<string>();
        if (session.CalendarEvent?.People is { Count: > 0 } invited)
        {
            // The people of the calendar meeting first.
            names.AddRange(invited.Select(p => p.Display));
        }

        if (SessionTopicOf(session) is { } topic)
        {
            names.AddRange(topic.People);
        }

        if (line.Source != SessionSource.Mic || line.Voice != null)
        {
            names.Add(me);
        }

        string current = SpeakerLabel(line);
        RenameSpeakerSuggestions = names
            .Where(n => !string.IsNullOrWhiteSpace(n) && n != current)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Take(12)
            .ToList();
        OnPropertyChanged(nameof(RenameSpeakerTitle));
        OnPropertyChanged(nameof(RenameSpeakerSuggestions));
        OnPropertyChanged(nameof(HasRenameSpeakerSuggestions));
        return true;
    }

    private string SpeakerLabelFor(SessionSource source) =>
        SpeakerLabel(new SessionTranscriptItem { Source = source });

    /// <summary>«Сохранить» or a suggestion: the speaker gets the name in the whole meeting; the group remembers it.</summary>
    public void ApplyRenameSpeaker(string? picked = null)
    {
        SessionTranscriptItem? line = _renameSpeakerLine;
        _renameSpeakerLine = null;
        string name = (picked ?? _renameSpeakerName).Trim();
        if (line == null || SelectedSession is not { } session || name.Length == 0 || name == SpeakerLabel(line))
        {
            return;
        }

        if (name.Length > 60)
        {
            name = name[..60].Trim();
        }

        string from = string.IsNullOrWhiteSpace(line.SpeakerName) ? SpeakerLabel(line) : line.SpeakerName;
        if (line.Source == SessionSource.System && line.Voice == null && session.ImportedFrom == null)
        {
            // The one other person of a call: the same as the «Собеседник» box (hints of a live call use it too).
            CommitSessionInterlocutor(name);
        }
        else if (_sessionLifecycleService.RenameSpeaker(session.Id, line.Source, from, line.Voice, name))
        {
            _sessionLifecycleService.Flush();
            SelectedSessionTranscript = new ObservableCollection<SessionTranscriptItem>(session.Transcript);
        }
        else
        {
            return;
        }

        RememberPerson(session, name);
        AppendLog("[voices] A speaker was named.");
        ShowFeedback(L["VoiceRenamedHint"]);
    }

    /// <summary>The group keeps the names given in its meetings, the latest first (stage 1 tail).</summary>
    private void RememberPerson(SessionSummary session, string name)
    {
        if (SessionTopicOf(session) is not { } topic || name == SpeakerLabelFor(SessionSource.Mic))
        {
            return;
        }

        topic.People.RemoveAll(n => string.Equals(n, name, StringComparison.CurrentCultureIgnoreCase));
        topic.People.Insert(0, name);
        if (topic.People.Count > 30)
        {
            topic.People.RemoveRange(30, topic.People.Count - 30);
        }

        SaveTopics();
    }

    /// <summary>DesktopCapture's folder: apps/DesktopCapture in a source checkout, the app's folder when installed.</summary>
    private string VoiceCaptureDirectory
    {
        get
        {
            string project = Path.Combine(_projectRoot, "apps", "DesktopCapture");
            return Directory.Exists(project) ? project : _projectRoot;
        }
    }
}
