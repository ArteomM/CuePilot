using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Расшифровать запись»: an audio or video file (a dictaphone, a phone's call recording, a meeting recorded
/// elsewhere) becomes a meeting like one recorded in Replio: transcript, summary, name and the group's update,
/// without live hints (Arteom 2026-11-28, plan v2, stage 1). Files go one at a time in the background; the card in
/// the list shows the progress and the meeting's summary says what is happening until the real one is made.
/// Through Replio a recording uses the standard speech model and «X-Replio-Purpose: record»: its hours count at half.
/// </summary>
public partial class MainViewModel
{
    private const string ImportQueued = "queued";
    private const string ImportRunning = "running";
    private const string ImportSummary = "summary";
    private const string ImportFailed = "failed";

    /// <summary>A file whose transcription was cut short (the app closed) is started again on launch, but not forever.</summary>
    private const int MaxImportAttempts = 3;

    private readonly Queue<string> _importQueue = new();
    private readonly Dictionary<string, CancellationTokenSource> _importCancellations = new();
    private bool _importPumpRunning;

    public RelayCommand ImportRecordingCommand { get; private set; } = null!;

    private void InitializeRecordingImport()
    {
        ImportRecordingCommand = new RelayCommand(async () => await PickRecordingsToImportAsync());
    }

    private async Task PickRecordingsToImportAsync()
    {
        IReadOnlyList<string> files = await PickFilesAsync(
            L["ImportRecordingTitle"], L["KnowledgeMediaFilterName"], MediaTranscriptionService.FileDialogPatterns, true);
        if (files.Count > 0)
        {
            ImportRecordingsAsMeetings(files);
        }
    }

    /// <summary>
    /// Makes a meeting of each audio or video file among <paramref name="paths"/> and queues it for transcription;
    /// other files are skipped. Used by «Расшифровать запись», by files dropped on the window and by the Android app
    /// (the phone's call recordings, files shared to Replio). The meetings go to the group chosen now, like a
    /// recording started now would. Opens the first one unless a recording is running. Returns how many were added.
    /// </summary>
    public int ImportRecordingsAsMeetings(IReadOnlyList<string> paths, bool open = true, Func<string, SessionTopic?>? topicFor = null)
    {
        List<string> files = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && MediaTranscriptionService.IsMedia(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0)
        {
            if (paths.Count > 0)
            {
                ShowFeedback(L["ImportRecordingNotMedia"]);
            }

            return 0;
        }

        SessionSummary? first = null;
        foreach (string path in files)
        {
            // The group chosen now, or the one the caller finds for the file (the folder it lies in).
            SessionTopic? topic = topicFor != null ? topicFor(path) : SelectedTopic;
            MeetingStyle style = ResolveMeetingStyle(topic);
            string topicName = topic?.Name ?? string.Empty;
            string core = RecordingName(path);
            SessionSummary session = _sessionLifecycleService.StartImported(
                path,
                SessionTitles.Compose(topicName, core),
                core,
                RecordingTime(path, TimeSpan.Zero),
                topic?.Id ?? string.Empty,
                MeetingPresetName(style.Preset),
                style.Guidance,
                style.SummaryFormat,
                L["ImportRecordingQueuedNote"]);
            session.ImportProgress = L["ImportBadgeQueued"];
            _importQueue.Enqueue(session.Id);
            first ??= session;
            AppendLog($"[import] Queued: {Path.GetFileName(path)}");
        }

        RefreshSessionList();
        if (first != null)
        {
            if (open && !IsCapturing)
            {
                ShowImportedSession(first);
            }
            else
            {
                ShowFeedback(files.Count == 1 ? L["ImportRecordingAddedOne"] : string.Format(L["ImportRecordingAddedMany"], files.Count));
            }
        }

        _ = PumpImportQueueAsync();
        return files.Count;
    }

    /// <summary>
    /// On launch: meetings whose file was being turned into a meeting when the app closed continue, a few seconds
    /// later (the window and the account come first).
    /// </summary>
    private async Task ResumeInterruptedImportsAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(6));
        foreach (SessionSummary session in _sessionLifecycleService.LoadAll()
                     .Where(s => s.ImportState is ImportQueued or ImportRunning or ImportSummary or ImportFailed)
                     .OrderBy(s => s.StartedAt))
        {
            if (session.ImportState == ImportFailed)
            {
                session.ImportProgress = L["ImportBadgeFailed"];
                continue;
            }

            // Added in the first seconds after launch: already in the queue or on its way.
            if (_importCancellations.ContainsKey(session.Id) || _importQueue.Contains(session.Id))
            {
                continue;
            }

            session.ImportProgress = L["ImportBadgeQueued"];
            // The meetings folder can be shared with another computer or the phone: a file that is not here is
            // left to the device that has it.
            if (string.IsNullOrWhiteSpace(session.ImportedFrom) || !File.Exists(session.ImportedFrom))
            {
                continue;
            }

            if (session.ImportAttempts >= MaxImportAttempts)
            {
                _sessionLifecycleService.SetImportState(session.Id, ImportFailed, FailedNote(L["ImportRecordingTooManyAttempts"]));
                session.ImportProgress = L["ImportBadgeFailed"];
                continue;
            }

            _importQueue.Enqueue(session.Id);
        }

        if (_importQueue.Count > 0)
        {
            AppendLog($"[import] {_importQueue.Count} interrupted recording(s) continue.");
            _ = PumpImportQueueAsync();
        }
    }

    /// <summary>A deleted meeting stops its transcription (nothing more is sent or counted for it).</summary>
    private void CancelImport(string sessionId)
    {
        if (_importCancellations.TryGetValue(sessionId, out CancellationTokenSource? cancellation))
        {
            cancellation.Cancel();
        }
    }

    /// <summary>One file at a time, on the UI thread between the awaits; the work itself runs in the background.</summary>
    private async Task PumpImportQueueAsync()
    {
        if (_importPumpRunning)
        {
            return;
        }

        _importPumpRunning = true;
        try
        {
            while (_importQueue.Count > 0)
            {
                string sessionId = _importQueue.Dequeue();
                try
                {
                    await ImportOneAsync(sessionId);
                }
                catch (Exception ex)
                {
                    AppendLog("[import] Unexpected failure: " + ex.Message);
                }
            }
        }
        finally
        {
            _importPumpRunning = false;
        }
    }

    private async Task ImportOneAsync(string sessionId)
    {
        SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
        if (session?.ImportedFrom is not { Length: > 0 } path || session.ImportState is not (ImportQueued or ImportRunning or ImportSummary))
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _importCancellations[sessionId] = cancellation;
        try
        {
            if (session.ImportState != ImportSummary)
            {
                if (!File.Exists(path))
                {
                    FailImport(sessionId, L["ImportRecordingMissing"]);
                    return;
                }

                if (!await TranscribeImportAsync(session, path, cancellation.Token))
                {
                    return;
                }
            }

            await SummarizeImportAsync(sessionId);
        }
        catch (OperationCanceledException)
        {
            AppendLog("[import] Stopped: the meeting was deleted.");
        }
        catch (Exception ex)
        {
            AppendLog("[import] Failed: " + ex.Message);
            FailImport(sessionId, ex.Message);
        }
        finally
        {
            _importCancellations.Remove(sessionId);
        }
    }

    /// <summary>The file's sound to transcript lines; false when the meeting is gone or nothing could be recognised.</summary>
    private async Task<bool> TranscribeImportAsync(SessionSummary session, string path, CancellationToken cancellation)
    {
        string sessionId = session.Id;
        SessionTopic? topic = string.IsNullOrWhiteSpace(session.TopicId) ? null : _topics.FirstOrDefault(t => t.Id == session.TopicId);
        (MediaTranscriptionRequest request, _) = await BuildMediaRequestAsync(path, topic);
        request.AudioOutBase = MeetingAudioBaseFor(sessionId);
        _sessionLifecycleService.SetImportState(sessionId, ImportRunning, L["ImportRecordingPreparingNote"], countAttempt: true);
        _sessionLifecycleService.Flush();
        SetImportProgress(session, L["ImportBadgePreparing"], L["ImportRecordingPreparingNote"]);

        // Progress arrives on the UI thread (Progress<T> captures it).
        var progress = new Progress<MediaTranscriptionProgress>(p =>
        {
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            string done = MediaTranscriptionService.FormatTime(p.Done);
            if (p.Total > TimeSpan.Zero)
            {
                int percent = (int)Math.Clamp(100 * p.Done.TotalSeconds / p.Total.TotalSeconds, 0, 99);
                SetImportProgress(session, string.Format(L["ImportBadgeTranscribing"], percent),
                    string.Format(L["ImportRecordingTranscribingNote"], done, MediaTranscriptionService.FormatTime(p.Total)));
            }
            else
            {
                SetImportProgress(session, L["ImportBadgeTranscribingUnknown"], string.Format(L["ImportRecordingTranscribingUnknownNote"], done));
            }
        });

        MediaTranscriptionResult result = await Task.Run(() =>
            MediaTranscriptionService.TranscribeAsync(request, progress, AppendLogFromWorker, cancellation), cancellation);
        cancellation.ThrowIfCancellationRequested();
        AppendLog($"[import] {Path.GetFileName(path)}: {result.Segments.Count} piece(s), {result.FailedChunks} failed, {MediaTranscriptionService.FormatTime(result.Duration)}.");
        if (result.Segments.Count == 0 && result.FailedChunks > 0)
        {
            FailImport(sessionId, string.IsNullOrWhiteSpace(result.LastError) ? L["ImportRecordingNoSound"] : result.LastError);
            return false;
        }

        DateTime startedAt = RecordingTime(path, result.Duration);
        string speaker = L["ImportSpeakerName"];
        List<SessionTranscriptItem> lines = result.Segments
            .Select(segment => (segment.Start, segment.End, Raw: segment.Text.Trim(), Clean: TranscriptTextPipeline.CleanRecognizedText(segment.Text)))
            .Where(line => line.Clean.Length > 0)
            .Select(line => new SessionTranscriptItem
            {
                // Lines of a file are the other side's sound, as the call's sound is in a live recording.
                Timestamp = startedAt + line.Start,
                Source = SessionSource.System,
                SpeakerName = speaker,
                RawText = line.Raw,
                Text = line.Clean,
                FormattedText = "SYSTEM: " + line.Clean,
                SummaryReadyText = TranscriptTextPipeline.BuildSummaryReadyText(speaker, line.Clean),
                AudioAt = string.IsNullOrEmpty(request.AudioOutBase) ? null : line.Start.TotalSeconds,
                AudioLength = string.IsNullOrEmpty(request.AudioOutBase) ? null : Math.Max(0.5, (line.End - line.Start).TotalSeconds)
            })
            .ToList();
        if (!_sessionLifecycleService.FinishImportTranscript(sessionId, startedAt, result.Duration, lines, result.CostRub))
        {
            return false;
        }

        session.RaiseDurationChanged();
        if (SelectedSession?.Id == sessionId)
        {
            SelectedSessionTranscript = new ObservableCollection<SessionTranscriptItem>(session.Transcript);
            UpdateUsageText(session);
        }

        // The meeting moved to the day it was recorded.
        RefreshSessionList();
        return true;
    }

    /// <summary>Summary, name and the group's update, as after a meeting recorded in Replio.</summary>
    private async Task SummarizeImportAsync(string sessionId)
    {
        SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
        if (session == null)
        {
            return;
        }

        if (IsEmptyRecording(session))
        {
            CompleteEmptyImport(session);
            return;
        }

        if (_settings.FindVoices && session.Voices == null && CreateVoiceSeparator() != null)
        {
            // «Кто говорит» before the summary: then it can tell who said what. A failure only skips it.
            SetImportProgress(session, L["ImportBadgeVoices"], L["ImportRecordingVoicesNote"]);
            try
            {
                _voicesPending.Add(sessionId);
                await SeparateVoicesAsync(sessionId, 0, CancellationToken.None);
            }
            catch (Exception ex)
            {
                AppendLog("[voices] Skipped: " + ex.Message);
                _sessionLifecycleService.SetNoVoices(sessionId);
            }
            finally
            {
                _voicesPending.Remove(sessionId);
                RaiseVoicesState();
            }

            if (_sessionLifecycleService.GetById(sessionId) is not { } current)
            {
                return;
            }

            session = current;
        }

        SetImportProgress(session, L["ImportBadgeSummary"], L["ImportRecordingSummaryNote"]);
        string summary = await BuildFinalSessionSummaryAsync(session, "record");
        if (_sessionLifecycleService.GetById(sessionId) == null)
        {
            return;
        }

        _sessionLifecycleService.CompleteImport(sessionId, summary);
        session.ImportProgress = string.Empty;
        ShowImportSummaryIfOpen(session);
        RefreshSessionList();
        AppendLog("[import] Meeting from the file is ready.");
        _ = TitleThenShareAsync(sessionId, summary);
        _ = AutoActualizeTopicAfterSessionAsync(sessionId);
        if (IsManagedAi && IsSignedIn)
        {
            _ = RefreshAccountAsync();
        }
    }

    /// <summary>Silence or noise only: no AI call, «Пустая запись», and the offer to delete it, as for a live recording.</summary>
    private void CompleteEmptyImport(SessionSummary session)
    {
        string note = L["ImportRecordingEmptyNote"];
        _sessionLifecycleService.CompleteImport(session.Id, note);
        session.ImportProgress = string.Empty;
        if (SessionTitles.IsAutomatic(session, TopicNameOf(session)))
        {
            string core = L["EmptySessionTitle"];
            _sessionLifecycleService.SetAutoTitle(session.Id, SessionTitles.Compose(TopicNameOf(session), core), core);
            _sessionLifecycleService.Flush();
        }

        ApplyRenamedSession(session.Id);
        ShowImportSummaryIfOpen(session);
        AppendLog("[import] No speech in the file: no AI summary or title.");
        _ = OfferToDeleteEmptySessionAsync(session.Id);
    }

    private void FailImport(string sessionId, string reason)
    {
        if (!_sessionLifecycleService.SetImportState(sessionId, ImportFailed, FailedNote(reason)))
        {
            return;
        }

        _sessionLifecycleService.Flush();
        if (_sessionLifecycleService.GetById(sessionId) is { } session)
        {
            session.ImportProgress = L["ImportBadgeFailed"];
            ShowImportSummaryIfOpen(session);
        }
    }

    private string FailedNote(string reason) =>
        string.Format(L["ImportRecordingFailedNote"], reason.Trim()) + "\n\n" + L["ImportRecordingFailedHint"];

    /// <summary>The card's badge and, for the meeting on screen, its summary («Расшифровываю запись: 12:30 из 45:00»).</summary>
    private void SetImportProgress(SessionSummary session, string badge, string note)
    {
        session.ImportProgress = badge;
        if (_sessionLifecycleService.SetImportState(session.Id, session.ImportState, note))
        {
            ShowImportSummaryIfOpen(session);
        }
    }

    private void ShowImportSummaryIfOpen(SessionSummary session)
    {
        if (SelectedSession?.Id == session.Id)
        {
            CurrentSessionSummary = BuildSummaryText(session);
            // The file is done: its sound can be played now.
            RefreshMeetingAudio();
        }
    }

    private void ShowImportedSession(SessionSummary session)
    {
        if (IsSelectionMode)
        {
            return;
        }

        SelectedSession = session;
        CurrentSessionTitle = session.Title;
        EditableSessionTitle = session.Title;
        IsEditingSessionTitle = false;
        CurrentSessionSummary = BuildSummaryText(session);
        UpdateUsageText(session);
        VisualFramesCount = 0;
        LastVisualCaptureText = DescribeVisualFrames(session);
        SelectedMainPage = "Session";
        SelectedSessionTab = "Summary";
    }

    /// <summary>The file's name without the extension and the digits of its date: «Звонок Иван Петров», «Планёрка».</summary>
    private static string RecordingName(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path).Replace('_', ' ').Trim();
        string withoutDate = Regex.Replace(name, @"\b(?:19|20)\d{2}[-. ]?\d{2}[-. ]?\d{2}(?:[ T-]?\d{2}[-.: ]?\d{2}(?:[-.: ]?\d{2})?)?\b", " ").Trim(' ', '-', '.', ',');
        withoutDate = Regex.Replace(withoutDate, @"\s{2,}", " ");
        return withoutDate.Length >= 3 ? withoutDate : name.Length > 0 ? name : Path.GetFileName(path);
    }

    /// <summary>
    /// When the recording began: the date and time in the file's name (phones and dictaphones write them there:
    /// «20261128_143000», «2026-11-28 14-30»), otherwise the file's last change minus <paramref name="duration"/>
    /// (a recorder writes the file until the end). Never in the future.
    /// </summary>
    private static DateTime RecordingTime(string path, TimeSpan duration)
    {
        DateTime now = DateTime.Now;
        Match match = Regex.Match(
            Path.GetFileNameWithoutExtension(path),
            @"(?<!\d)((?:19|20)\d{2})[-. _]?(\d{2})[-. _]?(\d{2})[ _T-]?(\d{2})[-.: _]?(\d{2})(?:[-.: _]?(\d{2}))?(?!\d)");
        if (match.Success &&
            DateTime.TryParseExact(
                $"{match.Groups[1].Value}-{match.Groups[2].Value}-{match.Groups[3].Value} {match.Groups[4].Value}:{match.Groups[5].Value}:{(match.Groups[6].Success ? match.Groups[6].Value : "00")}",
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out DateTime named) &&
            named <= now.AddMinutes(5))
        {
            return named;
        }

        try
        {
            DateTime changed = File.GetLastWriteTime(path);
            if (changed > now || changed.Year < 2000)
            {
                changed = now;
            }

            return changed - duration;
        }
        catch
        {
            return now - duration;
        }
    }
}
