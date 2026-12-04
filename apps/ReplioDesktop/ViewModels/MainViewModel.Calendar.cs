using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A calendar in Settings → Интеграции: its name and what Replio last read from it.</summary>
public sealed record CalendarLinkItem(string Url, string Name, string Status, bool IsError);

/// <summary>
/// The calendar (plan v2, stage 3, item 16): a private ICS link of Яндекс Календарь or Google Календарь. A recording
/// started during a meeting of the calendar gets the meeting's name; started outside a group, it goes to the group
/// whose meetings had the same people (learned from where meetings end up) or whose name is in the meeting's name.
/// Five minutes before a meeting with other people or a call link a card reminds of it («Подключиться», «Записать»).
/// The link is read from this device only, every 15 minutes, and never leaves it (it is a secret address).
/// </summary>
public partial class MainViewModel
{
    private const int MaxCalendarLinks = 5;
    private const int MaxTopicCalendarPeople = 100;
    private static readonly TimeSpan CalendarRefreshEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CalendarRemindBefore = TimeSpan.FromMinutes(5);
    private static readonly HttpClient CalendarHttp = CreateCalendarHttp();

    // «Встреча», «Созвон»: such a meeting is named from its summary instead.
    private static readonly Regex GenericEventTitle = new(
        @"^\s*(встреча|созвон|звонок|совещание|обсуждение|синк|планёрка|планерка|meeting|call|sync|catch[- ]?up|1[:-]1|one[- ]on[- ]one|busy|занят[оа]?)\s*[.!]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dictionary<string, (string Name, List<CalendarEvent> Events, string Error)> _calendarFeeds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _calendarReminded = [];
    private UiTimer? _calendarTimer;
    private DateTime _calendarReadAt = DateTime.MinValue;
    private bool _calendarReading;
    private bool _calendarAdding;
    private string _newCalendarLink = string.Empty;
    private string _calendarAddStatus = string.Empty;

    /// <summary>A reminder for the phone, which shows it as a notification (the computer shows the card).</summary>
    public event Action<CalendarEvent>? MeetingSoonRequested;

    public ObservableCollection<CalendarLinkItem> CalendarLinks { get; } = [];

    public RelayCommand AddCalendarLinkCommand { get; private set; } = null!;
    public RelayCommand RemoveCalendarLinkCommand { get; private set; } = null!;

    public bool HasCalendarLinks => CalendarLinks.Count > 0;

    public bool CanAddCalendarLink => !_calendarAdding && CalendarLinks.Count < MaxCalendarLinks;

    public string NewCalendarLink
    {
        get => _newCalendarLink;
        set
        {
            if (_newCalendarLink == value)
            {
                return;
            }

            _newCalendarLink = value ?? string.Empty;
            OnPropertyChanged();
            CalendarAddStatus = string.Empty;
        }
    }

    /// <summary>«Проверяю ссылку…» or why the link was not added.</summary>
    public string CalendarAddStatus
    {
        get => _calendarAddStatus;
        private set
        {
            if (_calendarAddStatus == value)
            {
                return;
            }

            _calendarAddStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCalendarAddStatus));
        }
    }

    public bool HasCalendarAddStatus => _calendarAddStatus.Length > 0;

    public bool CalendarRemind
    {
        get => _settings.CalendarRemind;
        set
        {
            if (_settings.CalendarRemind == value)
            {
                return;
            }

            _settings.CalendarRemind = value;
            PersistSettingsQuietly();
            OnPropertyChanged();
        }
    }

    /// <summary>«Ближайшая встреча: завтра в 10:00 — Планёрка», under the calendars.</summary>
    public string CalendarNextText
    {
        get
        {
            DateTime now = DateTime.Now;
            CalendarEvent? next = AllCalendarEvents().Where(e => e.IsMeeting && e.Start > now).MinBy(e => e.Start);
            return next == null
                ? (HasCalendarLinks && _calendarFeeds.Count > 0 ? L["CalendarNoneSoon"] : string.Empty)
                : string.Format(L["CalendarNext"], WhenText(next.Start), next.Title);
        }
    }

    public bool HasCalendarNextText => CalendarNextText.Length > 0;

    private static HttpClient CreateCalendarHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Replio-Calendar/1.0");
        return client;
    }

    private void InitializeCalendar()
    {
        AddCalendarLinkCommand = new RelayCommand(() => _ = AddCalendarLinkAsync(), () => CanAddCalendarLink);
        RemoveCalendarLinkCommand = new RelayCommand(p => { if (p is CalendarLinkItem item) RemoveCalendarLink(item); }, p => p is CalendarLinkItem);
        RebuildCalendarLinks();
        _calendarTimer = new UiTimer { Interval = TimeSpan.FromSeconds(30) };
        _calendarTimer.Tick += (_, _) => OnCalendarTick();
        _calendarTimer.Start();
        if (_settings.CalendarLinks.Count > 0)
        {
            _ = ReadCalendarsAsync();
        }
    }

    private void OnCalendarTick()
    {
        if (_settings.CalendarLinks.Count == 0)
        {
            return;
        }

        if (DateTime.Now - _calendarReadAt > CalendarRefreshEvery)
        {
            _ = ReadCalendarsAsync();
        }

        RemindOfMeetings();
    }

    /// <summary>Settings → Интеграции opened: the calendars again when last read more than a minute ago.</summary>
    private void OnCalendarSectionOpened()
    {
        if (_settings.CalendarLinks.Count > 0 && DateTime.Now - _calendarReadAt > TimeSpan.FromMinutes(1))
        {
            _ = ReadCalendarsAsync();
        }
    }

    /// <summary>The meetings of all calendars; one in two calendars (work and personal) counts once.</summary>
    private IEnumerable<CalendarEvent> AllCalendarEvents() =>
        _calendarFeeds.Values.SelectMany(f => f.Events).DistinctBy(e => (e.Start, e.Title.Trim().ToLowerInvariant()));

    // ---------- the links ----------

    private async Task AddCalendarLinkAsync()
    {
        string link = NormalizeCalendarLink(NewCalendarLink);
        if (link.Length == 0)
        {
            CalendarAddStatus = L["CalendarBadLink"];
            return;
        }

        if (_settings.CalendarLinks.Contains(link, StringComparer.Ordinal))
        {
            CalendarAddStatus = L["CalendarAlready"];
            return;
        }

        _calendarAdding = true;
        AddCalendarLinkCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddCalendarLink));
        CalendarAddStatus = L["CalendarChecking"];
        try
        {
            (string name, List<CalendarEvent> events, string error) = await ReadCalendarAsync(link);
            if (error.Length > 0)
            {
                CalendarAddStatus = error;
                return;
            }

            _settings.CalendarLinks.Add(link);
            PersistSettingsQuietly();
            _calendarFeeds[link] = (name, events, string.Empty);
            NewCalendarLink = string.Empty;
            CalendarAddStatus = string.Empty;
            RebuildCalendarLinks();
            AppendLog($"[calendar] Calendar added ({HostOf(link)}): {events.Count} event(s) around now.");
        }
        finally
        {
            _calendarAdding = false;
            AddCalendarLinkCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanAddCalendarLink));
        }
    }

    private void RemoveCalendarLink(CalendarLinkItem item)
    {
        _settings.CalendarLinks.RemoveAll(l => l == item.Url);
        _calendarFeeds.Remove(item.Url);
        PersistSettingsQuietly();
        RebuildCalendarLinks();
        AppendLog($"[calendar] Calendar removed ({HostOf(item.Url)}).");
    }

    /// <summary>webcal:// is the same address over https; anything but a web address is not a calendar link.</summary>
    private static string NormalizeCalendarLink(string text)
    {
        string link = text.Trim().Trim('"', '\'', '<', '>');
        if (link.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) || link.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase))
        {
            link = "https://" + link[(link.IndexOf("://", StringComparison.Ordinal) + 3)..];
        }

        return Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.AbsoluteUri
            : string.Empty;
    }

    /// <summary>Only the host goes to the log: the rest of the address is the key to the calendar.</summary>
    private static string HostOf(string link) => Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) ? uri.Host : "?";

    private void RebuildCalendarLinks()
    {
        // The meetings read anew also change the planned ones on the meetings calendar.
        QueueMeetingCalendarRebuild();
        CalendarLinks.Clear();
        DateTime now = DateTime.Now;
        foreach (string link in _settings.CalendarLinks)
        {
            if (!_calendarFeeds.TryGetValue(link, out var feed))
            {
                CalendarLinks.Add(new CalendarLinkItem(link, HostOf(link), L["CalendarReading"], false));
                continue;
            }

            int week = feed.Events.Count(e => e.IsMeeting && e.Start >= now && e.Start < now.AddDays(7));
            string status = feed.Error.Length > 0
                ? feed.Error
                : week == 0 ? L["CalendarWeekNone"] : string.Format(L["CalendarWeek"], week);
            CalendarLinks.Add(new CalendarLinkItem(link, feed.Name.Length > 0 ? feed.Name : HostOf(link), status, feed.Error.Length > 0));
        }

        OnPropertyChanged(nameof(HasCalendarLinks));
        OnPropertyChanged(nameof(CanAddCalendarLink));
        OnPropertyChanged(nameof(CalendarNextText));
        OnPropertyChanged(nameof(HasCalendarNextText));
        AddCalendarLinkCommand?.RaiseCanExecuteChanged();
    }

    // ---------- reading ----------

    private async Task ReadCalendarsAsync()
    {
        if (_calendarReading)
        {
            return;
        }

        _calendarReading = true;
        _calendarReadAt = DateTime.Now;
        try
        {
            foreach (string link in _settings.CalendarLinks.ToList())
            {
                (string name, List<CalendarEvent> events, string error) = await ReadCalendarAsync(link);
                if (!_settings.CalendarLinks.Contains(link))
                {
                    continue;   // removed meanwhile
                }

                if (error.Length > 0 && _calendarFeeds.TryGetValue(link, out var previous) && previous.Events.Count > 0)
                {
                    // The internet is gone for a moment: the meetings read before still count.
                    _calendarFeeds[link] = (previous.Name, previous.Events, error);
                }
                else
                {
                    _calendarFeeds[link] = (name, events, error);
                }
            }

            RebuildCalendarLinks();
        }
        finally
        {
            _calendarReading = false;
        }
    }

    /// <summary>The meetings from two weeks back to a week ahead; an error text instead when the link does not give a calendar.</summary>
    private async Task<(string Name, List<CalendarEvent> Events, string Error)> ReadCalendarAsync(string link)
    {
        try
        {
            using HttpResponseMessage response = await CalendarHttp.GetAsync(link, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                AppendLog($"[calendar] {HostOf(link)} answered {(int)response.StatusCode}.");
                return (string.Empty, [], (int)response.StatusCode is 401 or 403 or 404 or 410
                    ? L["CalendarLinkGone"]
                    : string.Format(L["CalendarReadFailed"], (int)response.StatusCode));
            }

            if (response.Content.Headers.ContentLength is > 20_000_000)
            {
                return (string.Empty, [], L["CalendarTooBig"]);
            }

            string text = await response.Content.ReadAsStringAsync();
            if (!CalendarFeed.LooksLikeCalendar(text))
            {
                return (string.Empty, [], L["CalendarBadLink"]);
            }

            DateTime today = DateTime.Today;
            CalendarFeedResult feed = await Task.Run(() => CalendarFeed.Parse(text, today.AddDays(-14), today.AddDays(8), HostOf(link)));
            return (feed.Name, feed.Events.ToList(), string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            AppendLog($"[calendar] {HostOf(link)} not read: {ex.GetType().Name}.");
            return (string.Empty, [], L["CalendarOffline"]);
        }
        catch (Exception ex)
        {
            AppendLog($"[calendar] {HostOf(link)} not understood: {ex.GetType().Name}: {ex.Message}");
            return (string.Empty, [], L["CalendarBadLink"]);
        }
    }

    // ---------- the meeting now ----------

    /// <summary>The meeting going on at <paramref name="time"/> (or starting within ten minutes): with people first, the nearest start.</summary>
    private CalendarEvent? CalendarEventAt(DateTime time) =>
        AllCalendarEvents()
            .Where(e => e.Start - TimeSpan.FromMinutes(10) <= time && time < e.End && e.End - e.Start < TimeSpan.FromHours(12))
            .OrderByDescending(e => e.IsMeeting)
            .ThenBy(e => Math.Abs((e.Start - time).TotalMinutes))
            .FirstOrDefault();

    /// <summary>
    /// The group of a meeting: the one whose earlier meetings had the most of its people (a person met in many groups
    /// counts less), else the one whose name is in the meeting's name. None when two groups are as likely.
    /// </summary>
    private SessionTopic? GuessTopicForEvent(CalendarEvent meeting)
    {
        var scores = new Dictionary<SessionTopic, double>();
        foreach (CalendarPerson person in meeting.People.Where(p => p.Email.Length > 0))
        {
            List<SessionTopic> with = _topics.Where(t => t.CalendarPeople?.Contains(person.Email) == true).ToList();
            foreach (SessionTopic topic in with)
            {
                scores[topic] = scores.GetValueOrDefault(topic) + 1.0 / with.Count;
            }
        }

        foreach (SessionTopic topic in _topics)
        {
            string name = topic.Name.Trim();
            if (name.Length >= 3 && Regex.IsMatch(meeting.Title, @"(?<![\p{L}\p{N}])" + Regex.Escape(name), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                scores[topic] = scores.GetValueOrDefault(topic) + 1.5;
            }
        }

        List<KeyValuePair<SessionTopic, double>> ranked = scores.OrderByDescending(s => s.Value).ToList();
        if (ranked.Count == 0 || ranked[0].Value < 0.5 || ranked.Count > 1 && ranked[1].Value >= ranked[0].Value - 0.01)
        {
            return null;
        }

        return ranked[0].Key;
    }

    /// <summary>The meeting's people belong to the group it is in: the next meeting with them goes there.</summary>
    private void LearnCalendarPeople(SessionSummary session, SessionTopic? topic)
    {
        if (topic == null || session.CalendarEvent?.People is not { Count: > 0 } people)
        {
            return;
        }

        List<string> known = topic.CalendarPeople ?? [];
        List<string> emails = people.Select(p => p.Email).Where(e => e.Length > 0).Distinct().ToList();
        if (emails.Count == 0 || emails.All(known.Contains) && known.Take(emails.Count).All(emails.Contains))
        {
            return;
        }

        known.RemoveAll(emails.Contains);
        known.InsertRange(0, emails);
        if (known.Count > MaxTopicCalendarPeople)
        {
            known.RemoveRange(MaxTopicCalendarPeople, known.Count - MaxTopicCalendarPeople);
        }

        topic.CalendarPeople = known;
        SaveTopics();
    }

    /// <summary>The meeting of the calendar on a new recording: its name (unless it says nothing) and its people.</summary>
    private void ApplyCalendarEvent(string sessionId, CalendarEvent meeting, SessionTopic? topic)
    {
        var stored = new SessionCalendarEvent
        {
            Title = meeting.Title,
            Start = meeting.Start,
            End = meeting.End,
            People = meeting.People.Select(p => new SessionCalendarPerson { Email = p.Email, Name = p.Name }).ToList()
        };
        _sessionLifecycleService.SetCalendarEvent(sessionId, stored);
        if (meeting.Title.Length > 0 && !GenericEventTitle.IsMatch(meeting.Title))
        {
            string core = meeting.Title.Length > SessionTitles.MaxCoreLength ? meeting.Title[..SessionTitles.MaxCoreLength].TrimEnd() + "…" : meeting.Title;
            _sessionLifecycleService.SetAutoTitle(sessionId, SessionTitles.Compose(topic?.Name, core), core);
        }

        if (_sessionLifecycleService.GetById(sessionId) is { } session)
        {
            LearnCalendarPeople(session, topic);
        }

        AppendLog($"[calendar] Recording in a calendar meeting ({meeting.People.Count} people){(topic != null ? ", group found" : string.Empty)}.");
    }

    /// <summary>Whether the session's name came from its calendar meeting (the summary does not rename it then).</summary>
    private static bool IsNamedByCalendar(SessionSummary session) =>
        session.CalendarEvent is { Title.Length: > 0 } meeting && !string.IsNullOrWhiteSpace(session.AutoTitle) &&
        meeting.Title.StartsWith(session.AutoTitle.TrimEnd('…'), StringComparison.Ordinal);

    // ---------- reminders ----------

    private void RemindOfMeetings()
    {
        if (!_settings.CalendarRemind)
        {
            return;
        }

        DateTime now = DateTime.Now;
        foreach (CalendarEvent meeting in AllCalendarEvents().Where(e => e.IsMeeting && e.Start > now && e.Start - now <= CalendarRemindBefore).OrderBy(e => e.Start).ToList())
        {
            string key = meeting.Uid + "|" + meeting.Start.ToString("O", CultureInfo.InvariantCulture);
            if (!_calendarReminded.Add(key))
            {
                continue;
            }

            if (_calendarReminded.Count > 500)
            {
                _calendarReminded.Clear();
                _calendarReminded.Add(key);
            }

            RemindOfMeeting(meeting, now);
        }
    }

    private void RemindOfMeeting(CalendarEvent meeting, DateTime now)
    {
        int minutes = Math.Max(1, (int)Math.Ceiling((meeting.Start - now).TotalMinutes));
        AppendLog($"[calendar] Reminder: a meeting in {minutes} min.");
        MeetingSoonRequested?.Invoke(meeting);
        string text = meeting.Start.ToString("HH:mm", CultureInfo.InvariantCulture) + " · " + meeting.Title;
        if (meeting.JoinUrl.Length > 0)
        {
            CallPromptRequested?.Invoke(new CallPrompt(
                string.Format(L["CalendarSoonTitle"], minutes), text, L["CalendarJoin"], L["CalendarDismiss"],
                () => OpenUrl(meeting.JoinUrl), null, Sticky: true));
        }
        else if (!IsCapturing)
        {
            CallPromptRequested?.Invoke(new CallPrompt(
                string.Format(L["CalendarSoonTitle"], minutes), text, L["CallOfferRecord"], L["CalendarDismiss"],
                () =>
                {
                    if (!IsCapturing)
                    {
                        StartCaptureCommand.Execute(null);
                    }
                },
                null, Sticky: true));
        }
    }

    /// <summary>Opens the meeting's call (Телемост, Zoom) from the phone's reminder.</summary>
    public void JoinCalendarMeeting(CalendarEvent meeting)
    {
        if (meeting.JoinUrl.Length > 0)
        {
            OpenUrl(meeting.JoinUrl);
        }
    }

    // ---------- text ----------

    /// <summary>«сегодня в 14:00», «завтра в 10:00», «3 декабря в 9:30».</summary>
    private string WhenText(DateTime time)
    {
        string clock = time.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (time.Date == DateTime.Today)
        {
            return string.Format(L["CalendarToday"], clock);
        }

        if (time.Date == DateTime.Today.AddDays(1))
        {
            return string.Format(L["CalendarTomorrow"], clock);
        }

        return string.Format(L["CalendarOnDay"], time.ToString(IsEnglishInterface ? "MMMM d" : "d MMMM", CultureInfo.CurrentUICulture), clock);
    }
}
