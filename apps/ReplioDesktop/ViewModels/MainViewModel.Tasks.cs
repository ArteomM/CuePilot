using System.Collections.ObjectModel;
using System.Text;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Задачи» on the home screen: what was asked, promised and agreed in every meeting (or in the selected group), read
/// from the «## Задачи» part of the summaries (MeetingTasks), newest meeting first. A tick is kept with the meeting.
/// </summary>
public partial class MainViewModel
{
    public const string TopicTabTasks = "Tasks";

    private readonly Dictionary<string, (string Summary, IReadOnlyList<MeetingTask> Tasks)> _tasksCache = [];
    private bool _showDoneTasks;
    private int _openTasksCount;
    private int _doneTasksCount;

    public ObservableCollection<MeetingTaskItem> TaskItems { get; } = [];

    public RelayCommand CopyTasksCommand { get; private set; } = null!;
    public RelayCommand OpenTaskMeetingCommand { get; private set; } = null!;

    public bool IsTopicTabTasks { get => ShownTopicTab == TopicTabTasks; set { if (value) TopicTab = TopicTabTasks; } }

    public bool ShowTasksPanel => ShownTopicTab == TopicTabTasks;

    /// <summary>Open tasks of the selected list of meetings: the count on the tab.</summary>
    public int OpenTasksCount
    {
        get => _openTasksCount;
        private set
        {
            if (_openTasksCount == value)
            {
                return;
            }

            _openTasksCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TasksSummary));
        }
    }

    public bool HasTaskItems => TaskItems.Count > 0;

    /// <summary>«Открыто 5 · выполнено 3».</summary>
    public string TasksSummary => _doneTasksCount > 0
        ? string.Format(L["TasksSummaryWithDone"], OpenTasksCount, _doneTasksCount)
        : string.Format(L["TasksSummary"], OpenTasksCount);

    /// <summary>«Показывать выполненные»: off by default, so the list is what is still to do.</summary>
    public bool ShowDoneTasks
    {
        get => _showDoneTasks;
        set
        {
            if (_showDoneTasks == value)
            {
                return;
            }

            _showDoneTasks = value;
            OnPropertyChanged();
            RebuildTaskItems();
        }
    }

    public string TasksEmptyHint => _doneTasksCount > 0 && !ShowDoneTasks ? L["TasksAllDoneHint"] : L["TasksEmptyHint"];

    private void InitializeTasks()
    {
        CopyTasksCommand = new RelayCommand(CopyTasks, () => TaskItems.Count > 0);
        // The meeting of a task, or one of the day's meetings in «Итоги дня».
        OpenTaskMeetingCommand = new RelayCommand(parameter =>
        {
            SessionSummary? session = parameter switch
            {
                MeetingTaskItem item => item.Session,
                SessionSummary meeting => meeting,
                _ => null
            };
            if (session != null)
            {
                IsSelectionMode = false;
                OpenSessionCommand.Execute(session);
            }
        });
    }

    /// <summary>The meetings changed (a summary, a group, a deletion) or the list was switched: count and list again.</summary>
    private void RefreshTasks()
    {
        if (ShowTasksPanel)
        {
            RebuildTaskItems();
        }
        else
        {
            CountTasks();
        }
    }

    private IEnumerable<SessionSummary> TaskMeetings() =>
        CompletedSessions.Where(FilterByTopic).OrderByDescending(s => s.StartedAt);

    private IReadOnlyList<MeetingTask> TasksOf(SessionSummary session)
    {
        string summary = session.SummaryText ?? string.Empty;
        if (_tasksCache.TryGetValue(session.Id, out var cached) && ReferenceEquals(cached.Summary, summary))
        {
            return cached.Tasks;
        }

        IReadOnlyList<MeetingTask> tasks = MeetingTasks.Parse(summary);
        _tasksCache[session.Id] = (summary, tasks);
        return tasks;
    }

    private static bool IsTaskDone(SessionSummary session, MeetingTask task) => session.DoneTasks?.Contains(task.Key) == true;

    private void CountTasks()
    {
        int open = 0;
        int done = 0;
        foreach (SessionSummary session in TaskMeetings())
        {
            foreach (MeetingTask task in TasksOf(session))
            {
                if (IsTaskDone(session, task))
                {
                    done++;
                }
                else
                {
                    open++;
                }
            }
        }

        _doneTasksCount = done;
        OpenTasksCount = open;
        OnPropertyChanged(nameof(TasksSummary));
        OnPropertyChanged(nameof(TasksEmptyHint));
    }

    private void RebuildTaskItems()
    {
        TaskItems.Clear();
        foreach (SessionSummary session in TaskMeetings())
        {
            bool first = true;
            foreach (MeetingTask task in TasksOf(session))
            {
                bool done = IsTaskDone(session, task);
                if (done && !ShowDoneTasks)
                {
                    continue;
                }

                TaskItems.Add(new MeetingTaskItem(session, task, done, first, MeetingLine(session), L, SetTaskDone));
                first = false;
            }
        }

        CountTasks();
        OnPropertyChanged(nameof(HasTaskItems));
        CopyTasksCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>The meeting above its tasks: «Вчера · Планёрка», «пт, 21 ноября · Созвон с Анной».</summary>
    private static string MeetingLine(SessionSummary session) => session.DayGroupLabel + " · " + session.Title;

    /// <summary>A tick stays in the list (struck out) until the list is built again, so a slip is undone in place.</summary>
    private void SetTaskDone(MeetingTaskItem item, bool done)
    {
        _sessionLifecycleService.SetTaskDone(item.Session.Id, item.Task.Key, done);
        _sessionLifecycleService.Flush();
        if (done)
        {
            _doneTasksCount++;
            OpenTasksCount--;
        }
        else
        {
            _doneTasksCount--;
            OpenTasksCount++;
        }

        OnPropertyChanged(nameof(TasksSummary));
        AppendLog($"[tasks] Task {(done ? "done" : "reopened")} in session {item.Session.Id}.");
    }

    /// <summary>«Копировать»: the open tasks as a Markdown list, grouped by meeting.</summary>
    private void CopyTasks()
    {
        var text = new StringBuilder();
        foreach (IGrouping<SessionSummary, MeetingTaskItem> meeting in TaskItems.Where(t => !t.IsDone).GroupBy(t => t.Session))
        {
            text.Append("## ").AppendLine(MeetingLine(meeting.Key));
            foreach (MeetingTaskItem item in meeting)
            {
                text.Append("- ").Append(item.Text);
                if (item.HasDetails)
                {
                    text.Append(" (").Append(item.Details).Append(')');
                }

                text.AppendLine();
            }

            text.AppendLine();
        }

        if (text.Length > 0)
        {
            CopyToClipboard(text.ToString().TrimEnd());
        }
    }
}

/// <summary>One line of «Задачи»: the task, who and by when, and the meeting it came from (shown above its first task).</summary>
public sealed class MeetingTaskItem : ObservableObject
{
    private readonly Action<MeetingTaskItem, bool> _setDone;
    private bool _isDone;

    public MeetingTaskItem(
        SessionSummary session,
        MeetingTask task,
        bool isDone,
        bool showMeeting,
        string meetingLine,
        LocalizationService l,
        Action<MeetingTaskItem, bool> setDone)
    {
        Session = session;
        Task = task;
        _isDone = isDone;
        ShowMeeting = showMeeting;
        MeetingLine = meetingLine;
        _setDone = setDone;
        var details = new List<string>();
        if (task.Owner.Length > 0)
        {
            details.Add(task.Owner);
        }

        if (task.Due.Length > 0)
        {
            details.Add(string.Format(l["TaskDue"], task.Due));
        }

        Details = string.Join(" · ", details);
    }

    public SessionSummary Session { get; }

    public MeetingTask Task { get; }

    public string Text => Task.Text;

    /// <summary>«Анна · срок: пятница».</summary>
    public string Details { get; }

    public bool HasDetails => Details.Length > 0;

    public bool ShowMeeting { get; }

    public string MeetingLine { get; }

    public bool IsDone
    {
        get => _isDone;
        set
        {
            if (_isDone == value)
            {
                return;
            }

            _isDone = value;
            OnPropertyChanged();
            _setDone(this, value);
        }
    }
}
