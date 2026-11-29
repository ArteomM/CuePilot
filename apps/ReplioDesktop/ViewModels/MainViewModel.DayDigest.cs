using System.Collections.ObjectModel;
using System.Globalization;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Итоги дня» on «Все встречи»: one summary of a day's meetings (decisions, who promised what, what is still open),
/// made when asked (ConversationAssistService.BuildDayDigestAsync) and kept in home.json. ‹ › go to the days that had
/// meetings; the page opens on today, or on the last day with meetings.
/// </summary>
public partial class MainViewModel
{
    public const string TopicTabDay = "Day";

    private const int MaxSavedDigests = 120;

    private DateTime _digestDay = DateTime.Today;
    private bool _digestDayChosen;
    private bool _isDayDigestBusy;

    public ObservableCollection<SessionSummary> DayMeetings { get; } = [];

    public RelayCommand PreviousDigestDayCommand { get; private set; } = null!;
    public RelayCommand NextDigestDayCommand { get; private set; } = null!;
    public RelayCommand MakeDayDigestCommand { get; private set; } = null!;
    public RelayCommand CopyDayDigestCommand { get; private set; } = null!;

    public bool IsTopicTabDay { get => ShownTopicTab == TopicTabDay; set { if (value) TopicTab = TopicTabDay; } }

    public bool ShowDayPanel => ShownTopicTab == TopicTabDay;

    public string DigestDayTitle => DayTitle(_digestDay);

    /// <summary>«Сегодня, 28 ноября», «Вчера, 27 ноября», «пятница, 21 ноября».</summary>
    private string DayTitle(DateTime day)
    {
        CultureInfo culture = CultureInfo.CurrentUICulture;
        string date = day.ToString(IsEnglishInterface ? "MMMM d" : "d MMMM", culture);
        if (day == DateTime.Today)
        {
            return L["DayToday"] + ", " + date;
        }

        if (day == DateTime.Today.AddDays(-1))
        {
            return L["DayYesterday"] + ", " + date;
        }

        string weekday = day.ToString("dddd", culture);
        string year = day.Year == DateTime.Today.Year ? string.Empty : " " + day.Year;
        return weekday + ", " + date + year;
    }

    private DayDigest? CurrentDigest => _home.Digests.FirstOrDefault(d => d.Date == DayKey(_digestDay));

    public string DayDigestText => CurrentDigest?.Text ?? string.Empty;

    public bool HasDayDigest => DayDigestText.Length > 0;

    public bool HasDayMeetings => DayMeetings.Count > 0;

    /// <summary>The meetings changed since the summary was made (a new one, a redone summary, a deletion).</summary>
    public bool IsDayDigestOutdated => CurrentDigest is { } digest && digest.Stamp != DayStamp(DayMeetings);

    public bool IsDayDigestBusy
    {
        get => _isDayDigestBusy;
        private set
        {
            if (_isDayDigestBusy == value)
            {
                return;
            }

            _isDayDigestBusy = value;
            OnPropertyChanged();
            OnDayDigestChanged();
        }
    }

    public string MakeDayDigestText => HasDayDigest ? L["DayDigestRemake"] : L["DayDigestMake"];

    /// <summary>«3 встречи · итоги собраны в 18:40», «Встречи дня изменились — обновите итоги».</summary>
    public string DayDigestStatus
    {
        get
        {
            if (IsDayDigestBusy)
            {
                return L["DayDigestBusy"];
            }

            if (DayMeetings.Count == 0)
            {
                return L["DayNoMeetings"];
            }

            string meetings = string.Format(L["DayMeetingsCount"], DayMeetings.Count);
            if (CurrentDigest is not { } digest)
            {
                return meetings;
            }

            if (IsDayDigestOutdated)
            {
                return meetings + " · " + L["DayDigestOutdated"];
            }

            string made = digest.MadeAt.Date == DateTime.Today
                ? string.Format(L["DayDigestMadeAt"], digest.MadeAt.ToString("HH:mm", CultureInfo.InvariantCulture))
                : string.Format(L["DayDigestMadeOn"], digest.MadeAt.ToString(IsEnglishInterface ? "MMMM d, HH:mm" : "d MMMM, HH:mm", CultureInfo.CurrentUICulture));
            return meetings + " · " + made;
        }
    }

    public string DayDigestEmptyHint => DayMeetings.Count == 0 ? L["DayNoMeetingsHint"] : L["DayDigestHint"];

    private void InitializeDayDigest()
    {
        PreviousDigestDayCommand = new RelayCommand(() => MoveDigestDay(-1), () => NeighbourMeetingDay(-1) != null);
        NextDigestDayCommand = new RelayCommand(() => MoveDigestDay(1), () => _digestDay < DateTime.Today);
        MakeDayDigestCommand = new RelayCommand(async () => await MakeDayDigestAsync(), () => !IsDayDigestBusy && DayMeetings.Count > 0);
        CopyDayDigestCommand = new RelayCommand(() => CopyToClipboard(DayDigestText), () => HasDayDigest);
    }

    private static string DayKey(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string DayStamp(IEnumerable<SessionSummary> sessions) =>
        string.Join("|", sessions.OrderBy(s => s.Id, StringComparer.Ordinal)
            .Select(s => s.Id + ":" + (s.SummaryText?.Length ?? 0) + ":" + (s.SummaryUpdatedAt?.Ticks ?? 0)));

    /// <summary>The nearest earlier (-1) or later (+1) day with meetings; a later step past the last one is today.</summary>
    private DateTime? NeighbourMeetingDay(int direction)
    {
        IEnumerable<DateTime> days = CompletedSessions.Select(s => s.StartedAt.Date).Distinct();
        return direction < 0
            ? days.Where(d => d < _digestDay).OrderByDescending(d => d).Cast<DateTime?>().FirstOrDefault()
            : days.Where(d => d > _digestDay && d <= DateTime.Today).OrderBy(d => d).Cast<DateTime?>().FirstOrDefault();
    }

    private void MoveDigestDay(int direction)
    {
        DateTime? day = NeighbourMeetingDay(direction);
        if (day == null && direction > 0)
        {
            day = DateTime.Today;
        }

        if (day is { } chosen)
        {
            _digestDay = chosen;
            _digestDayChosen = true;
            RefreshDayDigest();
        }
    }

    /// <summary>The page is shown or the meetings changed: the day's meetings and its summary again.</summary>
    private void RefreshDayDigest()
    {
        if (!ShowDayPanel)
        {
            return;
        }

        if (!_digestDayChosen || _digestDay > DateTime.Today)
        {
            // Today, or the last day with meetings when there were none today.
            DateTime today = DateTime.Today;
            _digestDay = CompletedSessions.Any(s => s.StartedAt.Date == today)
                ? today
                : CompletedSessions.Where(s => s.StartedAt.Date <= today).Select(s => s.StartedAt.Date).DefaultIfEmpty(today).Max();
        }

        DayMeetings.Clear();
        foreach (SessionSummary session in CompletedSessions.Where(s => s.StartedAt.Date == _digestDay).OrderBy(s => s.StartedAt))
        {
            DayMeetings.Add(session);
        }

        OnDayDigestChanged();
    }

    private void OnDayDigestChanged()
    {
        OnPropertyChanged(nameof(DigestDayTitle));
        OnPropertyChanged(nameof(DayDigestText));
        OnPropertyChanged(nameof(HasDayDigest));
        OnPropertyChanged(nameof(HasDayMeetings));
        OnPropertyChanged(nameof(IsDayDigestOutdated));
        OnPropertyChanged(nameof(MakeDayDigestText));
        OnPropertyChanged(nameof(DayDigestStatus));
        OnPropertyChanged(nameof(DayDigestEmptyHint));
        PreviousDigestDayCommand?.RaiseCanExecuteChanged();
        NextDigestDayCommand?.RaiseCanExecuteChanged();
        MakeDayDigestCommand?.RaiseCanExecuteChanged();
        CopyDayDigestCommand?.RaiseCanExecuteChanged();
    }

    private async Task MakeDayDigestAsync()
    {
        if (IsDayDigestBusy || DayMeetings.Count == 0)
        {
            return;
        }

        IsDayDigestBusy = true;
        try
        {
            await BuildDayDigestCoreAsync(_digestDay, DayMeetings.ToList(), quiet: false);
        }
        finally
        {
            IsDayDigestBusy = false;
        }
    }

    /// <summary>Makes a day's summary and keeps it; null when it could not be made (said to the user unless quiet).</summary>
    private async Task<DayDigest?> BuildDayDigestCoreAsync(DateTime day, List<SessionSummary> sessions, bool quiet)
    {
        if (!TryValidateAssistSettings(out string settingsError))
        {
            if (!quiet)
            {
                NotificationRequested?.Invoke(L["ErrorTitle"], settingsError, true);
            }

            AppendLog("[home] Day summary not made: " + settingsError);
            return null;
        }

        try
        {
            AssistOptions options = BuildAssistOptions();
            Dictionary<string, string> groups = GroupNames();
            AssistResult result = await Task.Run(() => _conversationAssistService.BuildDayDigestAsync(day, sessions, groups, options));
            if (string.IsNullOrWhiteSpace(result.Text))
            {
                throw new InvalidOperationException(L["TopicKnowledgeEmptyAnswer"]);
            }

            string key = DayKey(day);
            _home.Digests.RemoveAll(d => d.Date == key);
            var digest = new DayDigest
            {
                Date = key,
                Text = result.Text,
                MadeAt = DateTime.Now,
                Stamp = DayStamp(sessions),
                CostRub = result.Usage?.CostRub
            };
            _home.Digests.Add(digest);
            if (_home.Digests.Count > MaxSavedDigests)
            {
                _home.Digests = _home.Digests.OrderByDescending(d => d.Date, StringComparer.Ordinal).Take(MaxSavedDigests).ToList();
            }

            SaveHome();
            string cost = result.Usage?.CostRub is double rub ? $", {rub:0.##} ₽" : string.Empty;
            AppendLog($"[home] Day summary of {key}: {sessions.Count} meeting(s), tokens={result.Usage?.TotalTokens ?? 0}{cost}.");
            OnDayDigestChanged();
            return digest;
        }
        catch (Exception ex)
        {
            if (!quiet)
            {
                NotificationRequested?.Invoke(L["ErrorTitle"], $"{L["OpenAiRequestFailed"]}\n{ex.Message}", true);
            }

            AppendLog("[home] Day summary failed: " + ex.Message);
            return null;
        }
    }
}
