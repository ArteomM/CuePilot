using System.Collections.ObjectModel;
using ReplioDesktop.Models;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Собеседник» of a call with one person (Arteom 2026-11-28, plan v2, stage 1): the name typed on the meeting's screen,
/// during the call or after it, replaces «Собеседник» in the call's sound lines, so the transcript, the summary and the
/// hints name them («Иван: …»). Saved 0.7 s after the last key, like the comment. A summary made before keeps the old
/// name until «Обновить итоги». Not offered for a meeting made from a file: there all voices are in one track.
/// </summary>
public partial class MainViewModel
{
    private readonly UiTimer _interlocutorTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private string _sessionInterlocutor = string.Empty;
    private string? _interlocutorPendingId;
    private bool _interlocutorWired;

    /// <summary>The name in the «Собеседник» box of the open meeting.</summary>
    public string SessionInterlocutorName
    {
        get => _sessionInterlocutor;
        set
        {
            value ??= string.Empty;
            if (_sessionInterlocutor == value)
            {
                return;
            }

            _sessionInterlocutor = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSessionInterlocutorName));
            if (SelectedSession is not { } session)
            {
                return;
            }

            if (!_interlocutorWired)
            {
                _interlocutorWired = true;
                _interlocutorTimer.Tick += (_, _) => SaveSessionInterlocutor();
            }

            _interlocutorPendingId = session.Id;
            _interlocutorTimer.Stop();
            _interlocutorTimer.Start();
        }
    }

    /// <summary>Hides the box's placeholder.</summary>
    public bool HasSessionInterlocutorName => _sessionInterlocutor.Length > 0;

    /// <summary>The box is shown for meetings with a call's sound; a meeting made from a file has one track for all voices.</summary>
    public bool ShowSessionInterlocutor => SelectedSession is { ImportedFrom: null };

    /// <summary>«Собеседник» from Settings, or «Speaker 2» as the transcript calls the other side without one.</summary>
    private string GenericInterlocutorName =>
        string.IsNullOrWhiteSpace(_settings.SystemParticipantName) ? "Speaker 2" : _settings.SystemParticipantName.Trim();

    /// <summary>The phone's dialog: the name typed there is saved at once, without the typing pause.</summary>
    public void CommitSessionInterlocutor(string name)
    {
        if (SelectedSession is not { } session)
        {
            return;
        }

        SessionInterlocutorName = name;
        _interlocutorPendingId = session.Id;
        SaveSessionInterlocutor();
    }

    /// <summary>Hands the typed name to its meeting now (another meeting opens, the app closes).</summary>
    private void SaveSessionInterlocutor()
    {
        _interlocutorTimer.Stop();
        string? sessionId = _interlocutorPendingId;
        _interlocutorPendingId = null;
        if (sessionId == null)
        {
            return;
        }

        SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
        string next = _sessionInterlocutor.Trim();
        if (session == null || (session.InterlocutorName ?? string.Empty) == next)
        {
            return;
        }

        if (!_sessionLifecycleService.SetInterlocutor(sessionId, next, GenericInterlocutorName))
        {
            return;
        }

        AppendLog("[session] Interlocutor's name set.");
        if (ReferenceEquals(SelectedSession, session))
        {
            // The lines are plain objects: the transcript list is built again to show the new name.
            SelectedSessionTranscript = new ObservableCollection<SessionTranscriptItem>(session.Transcript);
        }
    }

    private void LoadSessionInterlocutor(SessionSummary? session)
    {
        _sessionInterlocutor = session?.InterlocutorName ?? string.Empty;
        OnPropertyChanged(nameof(SessionInterlocutorName));
        OnPropertyChanged(nameof(HasSessionInterlocutorName));
        OnPropertyChanged(nameof(ShowSessionInterlocutor));
    }
}
