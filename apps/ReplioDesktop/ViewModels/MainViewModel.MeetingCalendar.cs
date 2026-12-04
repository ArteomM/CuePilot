using System.Collections.ObjectModel;
using System.Globalization;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A meeting in a day of the meetings calendar: one that was held (opens it) or one planned in the connected calendar.</summary>
public sealed class MeetingCalendarEntry
{
    public required DateTime Start { get; init; }
    public required string Title { get; init; }
    public string Tooltip { get; init; } = string.Empty;
    public SessionSummary? Session { get; init; }
    public CalendarEvent? Planned { get; init; }

    public string TimeText => Start.ToString("HH:mm", CultureInfo.InvariantCulture);
    public bool IsPlanned => Planned != null;

    /// <summary>A planned meeting is pale: it has not happened yet.</summary>
    public double EntryOpacity => IsPlanned ? 0.55 : 1;
}

/// <summary>A day cell of the month: its number and the meetings of the shown list held or planned that day.</summary>
public sealed class MeetingCalendarDay
{
    public required DateTime Date { get; init; }
    public bool IsInMonth { get; init; }
    public bool IsToday { get; init; }
    public IReadOnlyList<MeetingCalendarEntry> Entries { get; init; } = [];

    public string DayText => Date.Day.ToString(CultureInfo.InvariantCulture);
    public bool HasEntries => Entries.Count > 0;

    /// <summary>Days of the neighbouring months are dimmed.</summary>
    public double DayOpacity => IsInMonth ? 1 : 0.45;
}

/// <summary>
/// «Календарь» on the meetings list (Arteom 2026-11-29): the month as a grid, each day with the time and name of its
/// meetings, so one sees when and how often a group met. The same meetings as the list (group, «Без группы», «Все
/// встречи», search); a click opens the meeting. Meetings planned in the connected calendar (MainViewModel.Calendar.cs)
/// for this list are shown pale; a click joins the call when the event has a link.
/// </summary>
public partial class MainViewModel
{
    private bool _isSessionsCalendar;
    private DateTime _meetingCalendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private bool _meetingCalendarQueued;

    public ObservableCollection<MeetingCalendarDay> MeetingCalendarDays { get; } = [];

    public RelayCommand ToggleSessionsCalendarCommand { get; private set; } = null!;
    public RelayCommand PreviousCalendarMonthCommand { get; private set; } = null!;
    public RelayCommand NextCalendarMonthCommand { get; private set; } = null!;
    public RelayCommand CalendarThisMonthCommand { get; private set; } = null!;
    public RelayCommand OpenCalendarEntryCommand { get; private set; } = null!;

    /// <summary>The meetings are shown as a month instead of a list.</summary>
    public bool IsSessionsCalendar
    {
        get => _isSessionsCalendar;
        set
        {
            if (_isSessionsCalendar == value)
            {
                return;
            }

            _isSessionsCalendar = value;
            if (value)
            {
                // The calendar has no bulk actions: «Выбрать несколько» belongs to the list.
                IsSelectionMode = false;
                RebuildMeetingCalendar();
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSessionsList));
            OnPropertyChanged(nameof(SessionsViewToggleText));
            OnPropertyChanged(nameof(SessionsViewToggleTip));
        }
    }

    public bool IsSessionsList => !_isSessionsCalendar;

    public string SessionsViewToggleText => L[_isSessionsCalendar ? "MeetingCalendarShowList" : "MeetingCalendarShow"];

    public string SessionsViewToggleTip => L[_isSessionsCalendar ? "TipMeetingCalendarShowList" : "TipMeetingCalendarShow"];

    /// <summary>«Ноябрь 2026».</summary>
    public string MeetingCalendarMonthTitle
    {
        get
        {
            string month = CalendarCulture.DateTimeFormat.GetMonthName(_meetingCalendarMonth.Month);
            return char.ToUpper(month[0], CalendarCulture) + month[1..] + " " + _meetingCalendarMonth.Year.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The week from Monday: «Пн … Вс».</summary>
    public IReadOnlyList<string> MeetingCalendarWeekdays
    {
        get
        {
            string[] names = CalendarCulture.DateTimeFormat.AbbreviatedDayNames;
            return Enumerable.Range(1, 7).Select(i => Capitalize(names[i % 7])).ToList();
        }
    }

    public bool IsMeetingCalendarThisMonth => _meetingCalendarMonth == new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

    private CultureInfo CalendarCulture => CultureInfo.GetCultureInfo(IsRussianUi ? "ru-RU" : "en-US");

    private void InitializeMeetingCalendar()
    {
        ToggleSessionsCalendarCommand = new RelayCommand(() => IsSessionsCalendar = !IsSessionsCalendar);
        PreviousCalendarMonthCommand = new RelayCommand(() => ShowCalendarMonth(_meetingCalendarMonth.AddMonths(-1)));
        NextCalendarMonthCommand = new RelayCommand(() => ShowCalendarMonth(_meetingCalendarMonth.AddMonths(1)));
        CalendarThisMonthCommand = new RelayCommand(
            () => ShowCalendarMonth(new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1)),
            () => !IsMeetingCalendarThisMonth);
        OpenCalendarEntryCommand = new RelayCommand(OpenCalendarEntry);
        CompletedSessions.CollectionChanged += (_, _) => QueueMeetingCalendarRebuild();
    }

    private void ShowCalendarMonth(DateTime month)
    {
        _meetingCalendarMonth = month;
        RebuildMeetingCalendar();
        CalendarThisMonthCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// The list changed (a meeting added or renamed, another group, a search): the month is rebuilt once, after the
    /// change, not for each of the meetings a refresh adds one by one.
    /// </summary>
    private void QueueMeetingCalendarRebuild()
    {
        if (!_isSessionsCalendar || _meetingCalendarQueued)
        {
            return;
        }

        _meetingCalendarQueued = true;
        RunOnUi(() =>
        {
            _meetingCalendarQueued = false;
            if (_isSessionsCalendar)
            {
                RebuildMeetingCalendar();
            }
        });
    }

    private void RebuildMeetingCalendar()
    {
        DateTime month = _meetingCalendarMonth;
        int lead = ((int)month.DayOfWeek + 6) % 7;
        DateTime first = month.AddDays(-lead);
        int weeks = (int)Math.Ceiling((lead + DateTime.DaysInMonth(month.Year, month.Month)) / 7.0);
        DateTime end = first.AddDays(weeks * 7);

        var byDay = new Dictionary<DateTime, List<MeetingCalendarEntry>>();
        void Add(MeetingCalendarEntry entry)
        {
            if (!byDay.TryGetValue(entry.Start.Date, out List<MeetingCalendarEntry>? list))
            {
                byDay[entry.Start.Date] = list = [];
            }

            list.Add(entry);
        }

        foreach (SessionSummary session in CompletedSessions.Where(s => s.StartedAt >= first && s.StartedAt < end && FilterSessionItem(s)))
        {
            string time = session.StartedAt.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (session.EndedAt is { } ended && ended > session.StartedAt)
            {
                time += "–" + ended.ToString("HH:mm", CultureInfo.InvariantCulture);
            }

            Add(new MeetingCalendarEntry
            {
                Start = session.StartedAt,
                Title = session.Title,
                Tooltip = time + " · " + session.Title,
                Session = session
            });
        }

        foreach (CalendarEvent planned in PlannedMeetingsBetween(first, end))
        {
            string time = planned.Start.ToString("HH:mm", CultureInfo.InvariantCulture) + "–" + planned.End.ToString("HH:mm", CultureInfo.InvariantCulture);
            Add(new MeetingCalendarEntry
            {
                Start = planned.Start,
                Title = planned.Title,
                Tooltip = time + " · " + planned.Title + " · " + L[planned.JoinUrl.Length > 0 ? "MeetingCalendarPlannedJoin" : "MeetingCalendarPlanned"],
                Planned = planned
            });
        }

        DateTime today = DateTime.Today;
        MeetingCalendarDays.Clear();
        for (DateTime day = first; day < end; day = day.AddDays(1))
        {
            MeetingCalendarDays.Add(new MeetingCalendarDay
            {
                Date = day,
                IsInMonth = day.Month == month.Month,
                IsToday = day == today,
                Entries = byDay.TryGetValue(day, out List<MeetingCalendarEntry>? entries)
                    ? entries.OrderBy(e => e.Start).ToList()
                    : []
            });
        }

        OnPropertyChanged(nameof(MeetingCalendarMonthTitle));
        OnPropertyChanged(nameof(MeetingCalendarWeekdays));
        OnPropertyChanged(nameof(IsMeetingCalendarThisMonth));
    }

    /// <summary>
    /// Meetings still ahead in the connected calendar for the shown list: a group's by its people (as a recording
    /// would be put there), «Без группы» those no group claims, «Все встречи» all. A search shows held meetings only.
    /// </summary>
    private IEnumerable<CalendarEvent> PlannedMeetingsBetween(DateTime from, DateTime to)
    {
        if (!string.IsNullOrWhiteSpace(SessionQuery))
        {
            return [];
        }

        DateTime now = DateTime.Now;
        IEnumerable<CalendarEvent> ahead = AllCalendarEvents().Where(e => e.IsMeeting && e.Start > now && e.Start >= from && e.Start < to);
        return _selectedTopicItem?.Kind switch
        {
            TopicItemKind.Topic => ahead.Where(e => GuessTopicForEvent(e) == SelectedTopic),
            TopicItemKind.Unsorted => ahead.Where(e => GuessTopicForEvent(e) == null),
            _ => ahead
        };
    }

    private void OpenCalendarEntry(object? parameter)
    {
        switch (parameter)
        {
            case MeetingCalendarEntry { Session: { } session }:
                OpenSessionCommand.Execute(session);
                break;
            case MeetingCalendarEntry { Planned: { } planned }:
                JoinCalendarMeeting(planned);
                break;
        }
    }

    /// <summary>The interface language changed: month and weekday names follow it.</summary>
    private void OnMeetingCalendarLanguageChanged()
    {
        OnPropertyChanged(nameof(SessionsViewToggleText));
        OnPropertyChanged(nameof(SessionsViewToggleTip));
        if (_isSessionsCalendar)
        {
            RebuildMeetingCalendar();
        }
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
