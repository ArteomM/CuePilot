using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

/// <summary>
/// In-memory session repository. Sessions are loaded once; mutations mark a session dirty and a
/// background timer persists only dirty sessions. Returned objects are the live instances.
/// </summary>
public sealed class SessionLifecycleService : IDisposable
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A recording of another device (or of an older version, which did not say whose it is) that has heard nothing for
    /// this long is taken as cut short there; until then it may still be going on in a shared data folder.
    /// </summary>
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(10);

    private readonly ISessionStore _sessionStore;
    private readonly object _sync = new();
    private readonly object _ioSync = new();
    private readonly List<SessionSummary> _sessions;
    private readonly HashSet<string> _dirty = [];
    private readonly HashSet<string> _deleted = [];
    private readonly Timer _flushTimer;
    private int _flushing;

    public SessionLifecycleService(ISessionStore sessionStore)
    {
        _sessionStore = sessionStore;
        _sessions = [.. _sessionStore.LoadSessions()];
        _flushTimer = new Timer(_ => FlushInBackground(), null, FlushInterval, FlushInterval);
    }

    public event Action<string>? PersistFailed;

    public IReadOnlyList<SessionSummary> LoadAll()
    {
        lock (_sync)
        {
            return _sessions.ToList();
        }
    }

    public SessionSummary StartNew(
        string title,
        string modeName = AppSettings.GeneralModeName,
        string modeRealtimePrompt = "",
        string modeNotesTemplate = "",
        string? recordedOn = null)
    {
        var session = new SessionSummary
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled session" : title,
            StartedAt = DateTime.Now,
            Status = SessionStatus.Active,
            ModeName = string.IsNullOrWhiteSpace(modeName) ? AppSettings.GeneralModeName : modeName,
            ModeRealtimePrompt = modeRealtimePrompt ?? string.Empty,
            ModeNotesTemplate = modeNotesTemplate ?? string.Empty,
            RecordedOn = string.IsNullOrWhiteSpace(recordedOn) ? null : recordedOn
        };

        lock (_sync)
        {
            _sessions.Insert(0, session);
            MarkDirty(session.Id);
        }

        Flush();
        return session;
    }

    /// <summary>
    /// A meeting made from a recording file (MainViewModel.Import.cs). It is completed from the start, so a live
    /// recording never mixes with it, and stands in the list by the file's time; the transcript comes with
    /// <see cref="FinishImportTranscript"/>.
    /// </summary>
    public SessionSummary StartImported(
        string path,
        string title,
        string autoTitle,
        DateTime startedAt,
        string topicId,
        string modeName,
        string modeRealtimePrompt,
        string modeNotesTemplate,
        string note)
    {
        var session = new SessionSummary
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled session" : title,
            AutoTitle = string.IsNullOrWhiteSpace(autoTitle) ? null : autoTitle,
            StartedAt = startedAt,
            EndedAt = startedAt,
            Status = SessionStatus.Completed,
            SummaryText = note,
            TopicId = topicId ?? string.Empty,
            ModeName = string.IsNullOrWhiteSpace(modeName) ? AppSettings.GeneralModeName : modeName,
            ModeRealtimePrompt = modeRealtimePrompt ?? string.Empty,
            ModeNotesTemplate = modeNotesTemplate ?? string.Empty,
            ImportedFrom = path,
            ImportState = "queued"
        };

        lock (_sync)
        {
            InsertByTime(session);
            MarkDirty(session.Id);
        }

        Flush();
        return session;
    }

    /// <summary>The import's stage and the note shown as its summary until the real one is made; false when the meeting is gone.</summary>
    public bool SetImportState(string sessionId, string? state, string? note = null, bool countAttempt = false)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return false;
            }

            session.ImportState = state;
            if (note != null)
            {
                session.SummaryText = note;
            }

            if (countAttempt)
            {
                session.ImportAttempts++;
            }

            MarkDirty(sessionId);
            return true;
        }
    }

    /// <summary>
    /// The transcribed file: its lines, the real start and length of the recording (the meeting moves to its place
    /// in the list). The summary is still to come, so the stage becomes «summary».
    /// </summary>
    public bool FinishImportTranscript(string sessionId, DateTime startedAt, TimeSpan duration, IReadOnlyList<SessionTranscriptItem> lines, double sttCostRub)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return false;
            }

            session.Transcript = [.. lines];
            session.StartedAt = startedAt;
            session.EndedAt = startedAt + duration;
            session.Usage.TranscriptItemsCount = lines.Count;
            session.Usage.SessionDurationMinutes = Math.Max(0.1, duration.TotalMinutes);
            if (sttCostRub > 0)
            {
                session.Usage.SttCostRub += sttCostRub;
            }

            session.ImportState = "summary";
            _sessions.Remove(session);
            InsertByTime(session);
            MarkDirty(sessionId);
        }

        Flush();
        return true;
    }

    /// <summary>
    /// The other side's name in a call with one person: lines of the call's sound that carried the previous name (or
    /// <paramref name="genericName"/>, «Собеседник») get the new one, so the transcript, the summary and the hints use it.
    /// An empty name goes back to <paramref name="genericName"/>. False when the meeting is gone.
    /// </summary>
    public bool SetInterlocutor(string sessionId, string? name, string genericName)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return false;
            }

            string? next = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            string from = string.IsNullOrWhiteSpace(session.InterlocutorName) ? genericName : session.InterlocutorName;
            string to = next ?? genericName;
            session.InterlocutorName = next;
            foreach (SessionTranscriptItem line in session.Transcript)
            {
                if (line.Source != SessionSource.System || line.IsScreenshot ||
                    !(string.IsNullOrWhiteSpace(line.SpeakerName) || line.SpeakerName == from || line.SpeakerName == genericName))
                {
                    continue;
                }

                line.SpeakerName = to;
                line.SummaryReadyText = TranscriptTextPipeline.BuildSummaryReadyText(to, line.Text);
            }

            MarkDirty(sessionId);
            return true;
        }
    }

    /// <summary>
    /// «Кто говорит» found the voices: the transcript with the lines given to them (some split where the voice changed)
    /// replaces the old one, unless lines were added meanwhile (then false and nothing changes).
    /// </summary>
    public bool SetVoices(string sessionId, int expectedLines, IReadOnlyList<SessionTranscriptItem> lines, List<SessionVoice> voices, string track)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null || session.Transcript.Count != expectedLines)
            {
                return false;
            }

            session.Transcript = [.. lines];
            session.Usage.TranscriptItemsCount = lines.Count;
            session.Voices = voices;
            session.VoicesTrack = track;
            MarkDirty(sessionId);
        }

        Flush();
        return true;
    }

    /// <summary>«Задачи»: a task of the meeting's summary ticked or unticked.</summary>
    public void SetTaskDone(string sessionId, string key, bool done)
    {
        Mutate(sessionId, session =>
        {
            if (done)
            {
                session.DoneTasks ??= [];
                if (!session.DoneTasks.Contains(key))
                {
                    session.DoneTasks.Add(key);
                }
            }
            else if (session.DoneTasks != null)
            {
                session.DoneTasks.Remove(key);
                if (session.DoneTasks.Count == 0)
                {
                    session.DoneTasks = null;
                }
            }
        });
    }

    /// <summary>The search found nobody or failed: remembered, so it is not started again by itself.</summary>
    public void SetNoVoices(string sessionId)
    {
        Mutate(sessionId, session => session.Voices ??= []);
    }

    /// <summary>
    /// A speaker gets a name in this meeting: every line of <paramref name="source"/> said under <paramref name="from"/>
    /// (and the voice of that number, if any) now carries <paramref name="to"/>. False when nothing matched.
    /// </summary>
    public bool RenameSpeaker(string sessionId, SessionSource source, string from, int? voice, string to)
    {
        bool changed = false;
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return false;
            }

            foreach (SessionTranscriptItem line in session.Transcript)
            {
                if (line.IsMarker || line.Source != source || line.Voice != voice || line.SpeakerName != from)
                {
                    continue;
                }

                line.SpeakerName = to;
                line.SummaryReadyText = TranscriptTextPipeline.BuildSummaryReadyText(to, line.Text);
                changed = true;
            }

            if (voice != null && session.Voices?.FirstOrDefault(v => v.Number == voice) is { } named)
            {
                named.Name = to;
            }

            if (changed)
            {
                MarkDirty(sessionId);
            }
        }

        return changed;
    }

    /// <summary>The meeting from a file is ready: its summary (or the note of an empty recording) is in place.</summary>
    public void CompleteImport(string sessionId, string summaryText)
    {
        Mutate(sessionId, session =>
        {
            session.SummaryText = summaryText;
            session.SummaryUpdatedAt = DateTime.Now;
            session.ImportState = null;
        });
        Flush();
    }

    public SessionSummary? GetActive()
    {
        lock (_sync)
        {
            return _sessions.FirstOrDefault(s => s.Status == SessionStatus.Active);
        }
    }

    public SessionSummary? GetById(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        lock (_sync)
        {
            return Find(sessionId);
        }
    }

    public SessionTranscriptItem? AddTranscriptLine(string sessionId, SessionTranscriptItem item)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return null;
            }

            session.Transcript.Add(item);
            session.Usage.TranscriptItemsCount = session.Transcript.Count(line => !line.IsMarker);
            session.Usage.SessionDurationMinutes = Math.Max(0.1, (DateTime.Now - session.StartedAt).TotalMinutes);
            MarkDirty(sessionId);
            return item;
        }
    }

    /// <summary>Changes a line already in the session (the prompter adds its translation later); false when it is gone.</summary>
    public bool UpdateTranscriptLine(string sessionId, SessionTranscriptItem item, Action<SessionTranscriptItem> change)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null || !session.Transcript.Contains(item))
            {
                return false;
            }

            change(item);
            MarkDirty(sessionId);
            return true;
        }
    }

    public void AddSuggestion(string sessionId)
    {
        Mutate(sessionId, session => session.Usage.SuggestionsCount++);
    }

    public void AddAssistMessage(string sessionId, SessionAssistMessage message)
    {
        Mutate(sessionId, session => session.AssistDialog.Add(message));
    }

    public void UpdateAssistUsage(string sessionId, string action, int attachedImages, AssistTokenUsage? tokenUsage)
    {
        Mutate(sessionId, session =>
        {
            session.Usage.AiRequestsCount++;
            session.Usage.LastAiRequestAt = DateTime.Now;
            session.Usage.LastAiAction = action ?? string.Empty;
            if (attachedImages > 0)
            {
                session.Usage.AiRequestsWithVisualContextCount++;
                session.Usage.AiImagesSentCount += attachedImages;
            }

            if (tokenUsage != null)
            {
                session.Usage.LastPromptTokens = tokenUsage.PromptTokens;
                session.Usage.LastCompletionTokens = tokenUsage.CompletionTokens;
                session.Usage.LastTotalTokens = tokenUsage.TotalTokens;
                session.Usage.LastCostRub = tokenUsage.CostRub;
                session.Usage.LlmCostRub += tokenUsage.CostRub ?? 0;
            }
        });
    }

    public void AddSttCost(string sessionId, double costRub)
    {
        if (costRub <= 0)
        {
            return;
        }

        Mutate(sessionId, session => session.Usage.SttCostRub += costRub);
    }

    /// <summary>Adds a frame and returns frames trimmed by the limit, so the caller can delete their files.</summary>
    public IReadOnlyList<SessionVisualFrame> AddVisualFrame(string sessionId, SessionVisualFrame frame, int maxFrames)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return [];
            }

            session.VisualFrames.Add(frame);
            int limit = Math.Clamp(maxFrames, 4, 120);
            List<SessionVisualFrame> removed = [];
            if (session.VisualFrames.Count > limit)
            {
                int removeCount = session.VisualFrames.Count - limit;
                removed = session.VisualFrames.GetRange(0, removeCount);
                session.VisualFrames.RemoveRange(0, removeCount);
            }

            MarkDirty(sessionId);
            return removed;
        }
    }

    /// <summary>
    /// Keeps a screenshot with the session: numbers it, adds it to <see cref="SessionSummary.Screenshots"/> and adds
    /// the transcript line built by <paramref name="buildLine"/>. Returns that line, or null when the session is gone.
    /// </summary>
    public SessionTranscriptItem? AddScreenshot(string sessionId, SessionScreenshot shot, Func<SessionScreenshot, SessionTranscriptItem> buildLine)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return null;
            }

            shot.Number = session.Screenshots.Count == 0 ? 1 : session.Screenshots.Max(s => s.Number) + 1;
            session.Screenshots.Add(shot);
            SessionTranscriptItem line = buildLine(shot);
            session.Transcript.Add(line);
            MarkDirty(sessionId);
            return line;
        }
    }

    /// <summary>
    /// A «Важно» mark: numbered after the session's earlier marks and added to the transcript where the meeting is now.
    /// Null when the session is gone.
    /// </summary>
    public SessionTranscriptItem? AddMark(string sessionId, Func<int, SessionTranscriptItem> buildLine)
    {
        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return null;
            }

            int number = session.Transcript.Where(l => l.Mark != null).Select(l => l.Mark!.Value).DefaultIfEmpty(0).Max() + 1;
            SessionTranscriptItem line = buildLine(number);
            line.Mark = number;
            session.Transcript.Add(line);
            MarkDirty(sessionId);
            return line;
        }
    }

    /// <summary>«Ещё итоги»: keeps a summary by a template; one made before by the same template is replaced.</summary>
    public void SetSummaryVariant(string sessionId, SessionSummaryVariant variant)
    {
        Mutate(sessionId, session =>
        {
            List<SessionSummaryVariant> list = session.ExtraSummaries ?? [];
            list.RemoveAll(v => v.Preset == variant.Preset);
            list.Add(variant);
            session.ExtraSummaries = list;
        });
    }

    public void RemoveSummaryVariant(string sessionId, string preset)
    {
        Mutate(sessionId, session =>
        {
            session.ExtraSummaries?.RemoveAll(v => v.Preset == preset);
            if (session.ExtraSummaries is { Count: 0 })
            {
                session.ExtraSummaries = null;
            }
        });
    }

    public void UpdateSummary(string sessionId, string summaryText)
    {
        Mutate(sessionId, session =>
        {
            session.SummaryText = summaryText;
            session.SummaryUpdatedAt = DateTime.Now;
        });
    }

    public void UpdateFollowUpEmail(string sessionId, string emailText)
    {
        Mutate(sessionId, session => session.FollowUpEmailText = emailText);
    }

    /// <summary>The comment under the title; empty text removes it. Written to the file by the background flush.</summary>
    public void SetComment(string sessionId, string comment)
    {
        Mutate(sessionId, session => session.Comment = string.IsNullOrWhiteSpace(comment) ? null : comment);
    }

    public void SetCalendarEvent(string sessionId, SessionCalendarEvent? meeting)
    {
        Mutate(sessionId, session => session.CalendarEvent = meeting);
    }

    public void AddCrmTaskKeys(string sessionId, IEnumerable<string> keys)
    {
        Mutate(sessionId, session =>
        {
            session.CrmTaskKeys ??= [];
            session.CrmTaskKeys.AddRange(keys.Where(k => !session.CrmTaskKeys.Contains(k)));
        });
    }

    public void SetTopic(string sessionId, string topicId)
    {
        Mutate(sessionId, session => session.TopicId = topicId ?? string.Empty);
    }

    public void RenameSessionTitle(string sessionId, string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        Mutate(sessionId, session =>
        {
            string next = title.Trim();
            if (session.Title != next)
            {
                // Named by the user: the app no longer renames it.
                session.Title = next;
                session.AutoTitle = null;
            }
        });
    }

    /// <summary>A name the app gave: <paramref name="title"/> as shown, <paramref name="core"/> without the topic prefix.</summary>
    public void SetAutoTitle(string sessionId, string title, string core)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        Mutate(sessionId, session =>
        {
            session.Title = title.Trim();
            session.AutoTitle = core.Trim();
        });
    }

    public bool DeleteSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        lock (_sync)
        {
            int removed = _sessions.RemoveAll(s => s.Id == sessionId);
            if (removed == 0)
            {
                return false;
            }

            _dirty.Remove(sessionId);
            _deleted.Add(sessionId);
        }

        Flush();
        return true;
    }

    public void Complete(string sessionId, string summaryText)
    {
        Mutate(sessionId, session => CompleteSession(session, summaryText));
        Flush();
    }

    /// <summary>
    /// The recording is over: the meeting goes to the list at once and waits for its summary
    /// (<see cref="SessionSummary.SummaryPending"/>). Written now, so it survives the app closing or falling while the
    /// summary is made. False when the meeting is gone or was not being recorded.
    /// </summary>
    public bool EndRecording(string sessionId)
    {
        bool ended = false;
        lock (_sync)
        {
            if (Find(sessionId) is { Status: SessionStatus.Active } session)
            {
                EndSession(session, DateTime.Now);
                MarkDirty(sessionId);
                ended = true;
            }
        }

        if (ended)
        {
            Flush();
        }

        return ended;
    }

    /// <summary>
    /// Nothing is being recorded by this app now (on launch, or before a new recording), so a meeting of this device that
    /// still «идёт» was cut short: the app was closed, killed by an installer or fell. It is ended where it last heard
    /// something and waits for its summary. Another device's recording in a shared data folder is left alone until it
    /// has heard nothing for <see cref="AbandonedAfter"/>. Returns the meetings ended.
    /// </summary>
    public IReadOnlyList<string> EndInterruptedRecordings(string deviceId)
    {
        List<string> ended = [];
        lock (_sync)
        {
            DateTime now = DateTime.Now;
            foreach (SessionSummary session in _sessions.Where(s => s.Status == SessionStatus.Active))
            {
                DateTime lastHeard = LastActivity(session, now);
                bool ours = !string.IsNullOrWhiteSpace(deviceId) && session.RecordedOn == deviceId;
                if (!ours && now - lastHeard < AbandonedAfter)
                {
                    continue;
                }

                EndSession(session, lastHeard);
                MarkDirty(session.Id);
                ended.Add(session.Id);
            }
        }

        if (ended.Count > 0)
        {
            Flush();
        }

        return ended;
    }

    /// <summary>Meetings whose recording ended but whose summary was not made yet, oldest first.</summary>
    public IReadOnlyList<SessionSummary> LoadPendingSummaries()
    {
        lock (_sync)
        {
            return _sessions.Where(s => s.SummaryPending && s.Status == SessionStatus.Completed).OrderBy(s => s.StartedAt).ToList();
        }
    }

    /// <summary>
    /// A summary of a pending meeting is being made: counted and written first, so a summary that takes the app down
    /// is not started again forever. Returns the attempts so far, this one included.
    /// </summary>
    public int BeginSummaryAttempt(string sessionId)
    {
        int attempts = 0;
        Mutate(sessionId, session => attempts = ++session.SummaryAttempts);
        Flush();
        return attempts;
    }

    /// <summary>The summary of an ended recording is in place (the AI's or the fallback): the meeting no longer waits.</summary>
    public void FinishSummary(string sessionId, string summaryText)
    {
        Mutate(sessionId, session =>
        {
            session.SummaryText = summaryText;
            session.SummaryUpdatedAt = DateTime.Now;
            session.SummaryPending = false;
            session.SummaryAttempts = 0;
        });
        Flush();
    }

    /// <summary>Synchronously persists pending changes.</summary>
    public void Flush()
    {
        List<(string Id, byte[]? Data)> pending;
        lock (_sync)
        {
            if (_dirty.Count == 0 && _deleted.Count == 0)
            {
                return;
            }

            pending = [];
            foreach (string id in _deleted)
            {
                pending.Add((id, null));
            }

            foreach (string id in _dirty)
            {
                SessionSummary? session = Find(id);
                if (session != null)
                {
                    pending.Add((id, _sessionStore.Serialize(session)));
                }
            }

            _dirty.Clear();
            _deleted.Clear();
        }

        lock (_ioSync)
        {
            foreach ((string id, byte[]? data) in pending)
            {
                try
                {
                    if (data == null)
                    {
                        _sessionStore.DeleteSession(id);
                    }
                    else
                    {
                        _sessionStore.WriteSession(id, data);
                    }
                }
                catch (Exception ex)
                {
                    lock (_sync)
                    {
                        if (data != null && Find(id) != null)
                        {
                            _dirty.Add(id);
                        }
                    }

                    PersistFailed?.Invoke($"[session] Persist failed for {id}: {ex.Message}");
                }
            }
        }
    }

    public void Dispose()
    {
        _flushTimer.Dispose();
        Flush();
    }

    private void FlushInBackground()
    {
        if (Interlocked.Exchange(ref _flushing, 1) == 1)
        {
            return;
        }

        try
        {
            Flush();
        }
        finally
        {
            Interlocked.Exchange(ref _flushing, 0);
        }
    }

    private void Mutate(string sessionId, Action<SessionSummary> mutation)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (_sync)
        {
            SessionSummary? session = Find(sessionId);
            if (session == null)
            {
                return;
            }

            mutation(session);
            MarkDirty(sessionId);
        }
    }

    private SessionSummary? Find(string sessionId)
    {
        return _sessions.FirstOrDefault(s => s.Id == sessionId);
    }

    private void MarkDirty(string sessionId)
    {
        _dirty.Add(sessionId);
    }

    /// <summary>Newest first, like the list loaded from the files: an old recording added today goes down to its day.</summary>
    private void InsertByTime(SessionSummary session)
    {
        int index = _sessions.FindIndex(s => s.StartedAt <= session.StartedAt);
        _sessions.Insert(index < 0 ? _sessions.Count : index, session);
    }

    private static void CompleteSession(SessionSummary session, string summaryText)
    {
        // A meeting ended by EndRecording keeps its end; the summary does not move it by the time it took.
        if (session.Status != SessionStatus.Completed || session.EndedAt == null)
        {
            session.EndedAt = DateTime.Now;
            session.Status = SessionStatus.Completed;
            session.Usage.SessionDurationMinutes = Math.Max(0.1, (session.EndedAt.Value - session.StartedAt).TotalMinutes);
        }

        session.SummaryText = summaryText;
        session.SummaryUpdatedAt = DateTime.Now;
        session.SummaryPending = false;
        session.SummaryAttempts = 0;
    }

    private static void EndSession(SessionSummary session, DateTime endedAt)
    {
        session.EndedAt = endedAt;
        session.Status = SessionStatus.Completed;
        session.SummaryPending = true;
        session.Usage.SessionDurationMinutes = Math.Max(0.1, (endedAt - session.StartedAt).TotalMinutes);
    }

    /// <summary>When the recording last heard or saw something: its last line, frame or screenshot (never later than now).</summary>
    private static DateTime LastActivity(SessionSummary session, DateTime now)
    {
        DateTime last = session.StartedAt.AddMinutes(Math.Max(0, session.Usage.SessionDurationMinutes));
        foreach (DateTime at in session.Transcript.Select(l => l.Timestamp)
                     .Concat(session.VisualFrames.Select(f => f.Timestamp))
                     .Concat(session.Screenshots.Select(s => s.Timestamp)))
        {
            if (at > last)
            {
                last = at;
            }
        }

        return last > now ? now : last < session.StartedAt ? session.StartedAt : last;
    }
}
