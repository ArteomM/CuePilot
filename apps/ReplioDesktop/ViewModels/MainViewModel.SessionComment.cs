using System.ComponentModel;
using ReplioDesktop.Models;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Комментарий» of a meeting: free text of any length, edited under the title on the meeting's screen or in place in the
/// meetings list. Both edit the same <see cref="SessionSummary.Comment"/>: typing is handed to the session 0.7 s after the
/// last key (and when the box is left); the session file is then written by the repository's background flush (off the
/// UI thread). A change made in one place shows in the other at once.
/// </summary>
public partial class MainViewModel
{
    private readonly UiTimer _sessionCommentTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private string _sessionComment = string.Empty;
    private string? _sessionCommentPendingId;
    private bool _sessionCommentWired;
    private bool _savingSessionComment;
    private SessionSummary? _watchedCommentSession;

    /// <summary>The text in the comment box of the open meeting.</summary>
    public string SessionComment
    {
        get => _sessionComment;
        set
        {
            value ??= string.Empty;
            if (_sessionComment == value)
            {
                return;
            }

            _sessionComment = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSessionComment));
            if (SelectedSession is not { } session)
            {
                return;
            }

            if (!_sessionCommentWired)
            {
                _sessionCommentWired = true;
                _sessionCommentTimer.Tick += (_, _) => SaveSessionComment();
            }

            _sessionCommentPendingId = session.Id;
            _sessionCommentTimer.Stop();
            _sessionCommentTimer.Start();
        }
    }

    /// <summary>Hides the «Добавьте комментарий…» placeholder.</summary>
    public bool HasSessionComment => _sessionComment.Length > 0;

    /// <summary>Hands the typed comment to its meeting now (another meeting opens, the app closes).</summary>
    private void SaveSessionComment()
    {
        _sessionCommentTimer.Stop();
        string? sessionId = _sessionCommentPendingId;
        _sessionCommentPendingId = null;
        if (sessionId != null)
        {
            _savingSessionComment = true;
            try
            {
                _sessionLifecycleService.SetComment(sessionId, _sessionComment);
            }
            finally
            {
                _savingSessionComment = false;
            }
        }
    }

    /// <summary>
    /// Another meeting is open: its comment fills the box (the previous one was saved before the switch). The box then
    /// follows the meeting's comment, so an edit made in the list shows here too.
    /// </summary>
    private void LoadSessionComment(SessionSummary? session)
    {
        if (_watchedCommentSession != null)
        {
            _watchedCommentSession.PropertyChanged -= OnWatchedSessionCommentChanged;
        }

        _watchedCommentSession = session;
        if (session != null)
        {
            session.PropertyChanged += OnWatchedSessionCommentChanged;
        }

        _sessionComment = session?.Comment ?? string.Empty;
        OnPropertyChanged(nameof(SessionComment));
        OnPropertyChanged(nameof(HasSessionComment));
    }

    private void OnWatchedSessionCommentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionSummary.Comment) || _savingSessionComment || _sessionCommentPendingId != null ||
            sender is not SessionSummary session || !ReferenceEquals(session, SelectedSession))
        {
            return;
        }

        string incoming = session.Comment ?? string.Empty;
        if (incoming == _sessionComment || (incoming.Length == 0 && string.IsNullOrWhiteSpace(_sessionComment)))
        {
            return;
        }

        _sessionComment = incoming;
        OnPropertyChanged(nameof(SessionComment));
        OnPropertyChanged(nameof(HasSessionComment));
    }

    // ---------- in the meetings list ----------

    private readonly UiTimer _listCommentTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private bool _listCommentWired;
    private bool _listCommentDirty;
    private RelayCommand? _editListCommentCommand;

    /// <summary>The meeting whose comment is open for editing in the list (one at a time).</summary>
    public SessionSummary? ListCommentSession { get; private set; }

    /// <summary>A click on a comment (or on «Добавить комментарий») in the list opens it for editing in place.</summary>
    public RelayCommand EditListCommentCommand => _editListCommentCommand ??= new RelayCommand(parameter =>
    {
        if (parameter is SessionSummary session)
        {
            BeginListCommentEdit(session);
        }
    });

    /// <summary>The comment box of a meeting in the list opened: the view puts the keyboard into it.</summary>
    public event Action<SessionSummary>? ListCommentEditStarted;

    public void BeginListCommentEdit(SessionSummary session)
    {
        if (ReferenceEquals(ListCommentSession, session) && session.IsEditingComment)
        {
            return;
        }

        EndListCommentEdit(save: true);
        if (!_listCommentWired)
        {
            _listCommentWired = true;
            _listCommentTimer.Tick += (_, _) => SaveListComment();
        }

        ListCommentSession = session;
        _listCommentDirty = false;
        session.CommentDraft = session.Comment ?? string.Empty;
        session.PropertyChanged += OnListCommentDraftChanged;
        session.IsEditingComment = true;
        ListCommentEditStarted?.Invoke(session);
    }

    /// <summary>
    /// Leaves the list's comment box: <paramref name="save"/> keeps what was typed (the box lost the keyboard); Esc drops
    /// what was typed since the last automatic save.
    /// </summary>
    public void EndListCommentEdit(bool save)
    {
        if (ListCommentSession is not { } session)
        {
            return;
        }

        if (save)
        {
            SaveListComment();
        }
        else
        {
            _listCommentTimer.Stop();
        }

        session.PropertyChanged -= OnListCommentDraftChanged;
        ListCommentSession = null;
        _listCommentDirty = false;
        session.IsEditingComment = false;
        session.CommentDraft = string.Empty;
    }

    private void OnListCommentDraftChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionSummary.CommentDraft) || !ReferenceEquals(sender, ListCommentSession))
        {
            return;
        }

        _listCommentDirty = true;
        _listCommentTimer.Stop();
        _listCommentTimer.Start();
    }

    private void SaveListComment()
    {
        _listCommentTimer.Stop();
        if (ListCommentSession is { } session && _listCommentDirty)
        {
            _listCommentDirty = false;
            _sessionLifecycleService.SetComment(session.Id, session.CommentDraft);
        }
    }

    /// <summary>The app closes: whatever is typed in either box is kept.</summary>
    private void FlushSessionComments()
    {
        SaveSessionComment();
        EndListCommentEdit(save: true);
    }
}
