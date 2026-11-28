using System.Globalization;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// The limit bar (Arteom: «видеть полосу индикации, чтобы понимать, что я упираюсь в лимит»). It shows the tightest
/// remainder of the plan: today's limit (a fifth of the month's AI budget), the month's AI budget and, on plans with
/// hours, the minutes of meetings. Values come from GET /account (quota) and, between those reads, from the
/// X-Replio-*-Left headers of every AI answer. Mint above 20 %, yellow at 20 % and below, red at 5 % and below;
/// «Без лимита» for unlimited accounts, hidden on plans with own providers. A click opens the personal account on replio.ru.
/// The recording indicator shows a thin line of the same colour once the remainder is 20 % or less.
/// The text is in hours only, never a percent of the budget (Arteom 2026-11-27, «Часы за запись»): «Осталось 9 ч 12 мин
/// из 15 ч»; near the daily limit «Сегодня осталось около 40 мин»; when summaries and group refreshes have eaten the
/// AI budget faster than the hours, «Хватит ещё на 5 итогов».
/// </summary>
public partial class MainViewModel
{
    public const double LimitTrackWidth = 120;
    private const int LimitWarnPercent = 20;
    private const int LimitCriticalPercent = 5;

    private int? _limitDay;
    private int? _limitMonth;
    private int? _limitMinutesLeft;
    private int? _limitMinutesTotal;
    private bool _limitUnlimited;
    private DateTime? _limitDayResetsAt;
    private DateTime? _limitPeriodEnd;
    private int? _limitAiMinutesTotal;
    private int? _limitAiMinutesLeft;
    private int? _limitDayMinutesLeft;
    private int? _limitSummariesLeft;
    private double? _limitRecordFactor;
    private const int DayWarnMinutes = 60;
    private const int SummariesWarn = 10;

    /// <summary>The bar changed: the recording indicator (a window of its own) repaints its line.</summary>
    public event Action? LimitChanged;

    private enum LimitKind
    {
        Day,
        Month,
        Minutes
    }

    private void InitializeLimits()
    {
        ReplioApi.QuotaSeen += hint => RunOnUi(() => ApplyQuotaHint(hint));
        ApplyAccountLimits(_account);
    }

    /// <summary>A fresh /account answer (or none after signing out).</summary>
    private void ApplyAccountLimits(ReplioAccountInfo? account)
    {
        _limitDay = account?.DayLeftPercent;
        _limitMonth = account?.AiLeftPercent;
        _limitMinutesLeft = account?.MinutesLeft;
        _limitMinutesTotal = account?.MinutesTotal;
        _limitUnlimited = account?.Unlimited == true;
        _limitDayResetsAt = account?.DayResetsAt;
        _limitPeriodEnd = account?.PeriodEnd;
        _limitAiMinutesTotal = account?.AiMinutesTotal;
        _limitAiMinutesLeft = account?.AiMinutesLeft;
        _limitDayMinutesLeft = account?.DayMinutesLeft;
        _limitSummariesLeft = account?.SummariesLeft;
        _limitRecordFactor = account?.RecordFactor;
        OnLimitChanged();
    }

    private void ApplyQuotaHint(ReplioQuotaHint hint)
    {
        if (!IsManagedAi || !IsSignedIn)
        {
            return;
        }

        _limitUnlimited = hint.Unlimited;
        _limitDay = hint.DayLeft ?? _limitDay;
        _limitMonth = hint.MonthLeft ?? _limitMonth;
        _limitMinutesLeft = hint.MinutesLeft ?? _limitMinutesLeft;
        // From an older server only the percents come: the minutes are then worked out from them (see AiMinutesLeft).
        _limitAiMinutesLeft = hint.AiMinutesLeft ?? (hint.MonthLeft != null ? null : _limitAiMinutesLeft);
        _limitDayMinutesLeft = hint.DayMinutesLeft ?? (hint.DayLeft != null ? null : _limitDayMinutesLeft);
        _limitSummariesLeft = hint.SummariesLeft ?? _limitSummariesLeft;
        // After midnight in Moscow the day starts over: the next answer brings the new remainder.
        if (_limitDayResetsAt is DateTime resets && DateTime.Now >= resets)
        {
            _limitDayResetsAt = resets.AddDays(1);
        }

        OnLimitChanged();
    }

    private int? MinutesPercent =>
        _limitMinutesLeft is int left && _limitMinutesTotal is int total && total > 0
            ? (int)Math.Clamp(Math.Floor(100.0 * left / total), 0, 100)
            : null;

    /// <summary>
    /// «Локально» (speech on this computer): the bar shows the month's AI limit only, no hours of meetings (Arteom
    /// 2026-11-27); the day's limit still stops requests on the server and is named in the tooltip.
    /// </summary>
    private bool MonthLimitOnly => CanUseLocalStt && !IsDeveloperMode;

    /// <summary>The tightest of the known remainders and which one it is.</summary>
    private (int Percent, LimitKind Kind)? TightestLimit
    {
        get
        {
            var known = new List<(int Percent, LimitKind Kind)>();
            if (MonthLimitOnly)
            {
                return _limitMonth is int onlyMonth ? (Math.Clamp(onlyMonth, 0, 100), LimitKind.Month) : null;
            }

            if (_limitDay is int day)
            {
                known.Add((Math.Clamp(day, 0, 100), LimitKind.Day));
            }

            if (_limitMonth is int month)
            {
                known.Add((Math.Clamp(month, 0, 100), LimitKind.Month));
            }

            if (MinutesPercent is int minutes)
            {
                known.Add((minutes, LimitKind.Minutes));
            }

            return known.Count == 0 ? null : known.MinBy(item => item.Percent);
        }
    }

    /// <summary>Unlimited accounts (the owner of the service) see «Без лимита» with a full bar.</summary>
    public bool ShowLimitBar => IsManagedAi && IsSignedIn && (_limitUnlimited || TightestLimit != null);

    public int LimitLeftPercent => _limitUnlimited ? 100 : TightestLimit?.Percent ?? 100;

    public bool IsLimitLow => ShowLimitBar && !_limitUnlimited && LimitLeftPercent <= LimitWarnPercent;

    public double LimitBarWidth => LimitLeftPercent <= 0 ? 0 : Math.Max(3, LimitTrackWidth * LimitLeftPercent / 100.0);

    public string LimitBarColor
    {
        get
        {
            bool dark = SelectedThemeMode != "light";
            int percent = LimitLeftPercent;
            if (percent <= LimitCriticalPercent)
            {
                return dark ? "#FF6B7A" : "#D33A4F";
            }

            if (percent <= LimitWarnPercent)
            {
                return dark ? "#F5C451" : "#B7791F";
            }

            return dark ? "#5EF0C1" : "#0B8A65";
        }
    }

    /// <summary>The label: ordinary text, the bar's colour once the remainder is low.</summary>
    public string LimitTextColor => IsLimitLow ? LimitBarColor : SelectedThemeMode != "light" ? "#C9D2DE" : "#2E3A45";

    /// <summary>The recording indicator is always dark.</summary>
    public string LimitBarColorOnDark => LimitLeftPercent <= LimitCriticalPercent ? "#FF6B7A" : LimitLeftPercent <= LimitWarnPercent ? "#F5C451" : "#5EF0C1";

    /// <summary>Minutes of meetings the plan gives this month: the hours of the plan, or what the AI budget covers («Локально»).</summary>
    private int? LimitTotalMinutes => !MonthLimitOnly && _limitMinutesTotal is int hours ? hours : _limitAiMinutesTotal ?? _limitMinutesTotal;

    /// <summary>How many minutes of meetings the AI budget still covers this month (from the percent on older servers).</summary>
    private int? AiMinutesLeft =>
        _limitAiMinutesLeft ?? (_limitMonth is int month && LimitTotalMinutes is int total ? total * Math.Clamp(month, 0, 100) / 100 : null);

    /// <summary>How many minutes today's limit still covers: the day may use a fifth of the month.</summary>
    private int? DayMinutesLeft =>
        _limitDayMinutesLeft ?? (_limitDay is int day && LimitTotalMinutes is int total ? total / 5 * Math.Clamp(day, 0, 100) / 100 : null);

    /// <summary>Minutes of meetings left: the plan's hours, unless the AI budget runs out sooner.</summary>
    private int? LimitMinutesLeftNow
    {
        get
        {
            int? hours = MonthLimitOnly ? null : _limitMinutesLeft;
            int? ai = AiMinutesLeft;
            return hours is int h && ai is int a ? Math.Min(h, a) : hours ?? ai;
        }
    }

    /// <summary>Summaries and group refreshes have used the budget faster than the hours: say how many are left.</summary>
    private bool SummariesRunningLow =>
        _limitSummariesLeft is int summaries && summaries <= SummariesWarn &&
        (MonthLimitOnly || _limitMinutesLeft is not int hours || (AiMinutesLeft is int ai && ai < hours));

    /// <summary>«Осталось 9 ч 12 мин из 15 ч», «Сегодня осталось около 40 мин», «Хватит ещё на 5 итогов».</summary>
    public string LimitBarText
    {
        get
        {
            if (_limitUnlimited)
            {
                return L["LimitUnlimited"];
            }

            if (LimitMinutesLeftNow is not int left)
            {
                return string.Empty;
            }

            if (left <= 0)
            {
                return L[!MonthLimitOnly && _limitMinutesLeft is int hours && hours <= 0 ? "LimitMinutesOut" : "LimitMonthOut"];
            }

            if (DayMinutesLeft is int today && today < left)
            {
                if (today <= 0)
                {
                    return L["LimitDayOut"];
                }

                if (today <= DayWarnMinutes)
                {
                    return string.Format(L["LimitTodayAbout"], FormatHours(today));
                }
            }

            if (SummariesRunningLow && _limitSummariesLeft is int summaries)
            {
                return string.Format(L["LimitSummariesLeft"], summaries, SummariesWord(summaries));
            }

            return LimitTotalMinutes is int total
                ? string.Format(L["LimitLeftOf"], FormatHours(left), FormatHours(total))
                : string.Format(L["LimitLeft"], FormatHours(left));
        }
    }

    /// <summary>«итог», «итога», «итогов» (English: «summary», «summaries»).</summary>
    private string SummariesWord(int n)
    {
        int mod100 = n % 100, mod10 = n % 10;
        string key = mod100 is >= 11 and <= 14 ? "LimitSummaries5" : mod10 == 1 ? "LimitSummaries1" : mod10 is >= 2 and <= 4 ? "LimitSummaries2" : "LimitSummaries5";
        return L[key];
    }

    /// <summary>Every remainder on its own line, when it starts over, and what a click does.</summary>
    public string LimitBarTooltip
    {
        get
        {
            var lines = new List<string>();
            if (_limitUnlimited)
            {
                return L["LimitTipUnlimited"] + "\n" + L["LimitTipClick"];
            }

            if (LimitMinutesLeftNow is int left)
            {
                string remainder = LimitTotalMinutes is int total
                    ? string.Format(L["LimitTipMinutesOf"], FormatHours(left), FormatHours(total))
                    : string.Format(L["LimitTipMinutes"], FormatHours(left));
                lines.Add(_limitPeriodEnd is DateTime end
                    ? remainder + " " + string.Format(L["LimitTipUntil"], end.ToString("d", CultureInfo.CurrentCulture))
                    : remainder);
                // «Час записи за полчаса»: a file or a call recording without hints counts at half (gateway RECORD_FACTOR).
                if (_limitRecordFactor is double factor && factor is > 0 and < 1 && left > 0)
                {
                    lines.Add(string.Format(L["LimitTipRecords"], FormatHours((int)Math.Floor(left / factor))));
                }
            }

            if (DayMinutesLeft is int today)
            {
                lines.Add(string.Format(L["LimitTipDay"], FormatHours(today), DescribeReset(_limitDayResetsAt)));
            }

            if (_limitSummariesLeft is int summaries)
            {
                lines.Add(string.Format(L["LimitTipSummaries"], summaries, SummariesWord(summaries)));
            }

            lines.Add(L["LimitTipDayRule"]);
            lines.Add(L["LimitTipClick"]);
            return string.Join("\n", lines);
        }
    }

    /// <summary>«в 00:00» today/tomorrow, otherwise with the date.</summary>
    private string DescribeReset(DateTime? resets)
    {
        if (resets is not DateTime at)
        {
            return L["LimitResetMidnight"];
        }

        return at.Date <= DateTime.Today.AddDays(1)
            ? string.Format(L["LimitResetAt"], at.ToString("HH:mm", CultureInfo.CurrentCulture))
            : string.Format(L["LimitResetOn"], at.ToString("g", CultureInfo.CurrentCulture));
    }

    /// <summary>«5 ч 20 мин», «45 мин».</summary>
    private string FormatHours(int minutes)
    {
        minutes = Math.Max(0, minutes);
        return minutes >= 60
            ? string.Format(L[minutes % 60 == 0 ? "LimitHours" : "LimitHoursMinutes"], minutes / 60, minutes % 60)
            : string.Format(L["LimitMinutesOnly"], minutes);
    }

    private void OnLimitChanged()
    {
        foreach (string name in new[]
        {
            nameof(ShowLimitBar), nameof(LimitLeftPercent), nameof(IsLimitLow), nameof(LimitBarWidth), nameof(LimitBarColor),
            nameof(LimitBarColorOnDark), nameof(LimitTextColor), nameof(LimitBarText), nameof(LimitBarTooltip)
        })
        {
            OnPropertyChanged(name);
        }

        LimitChanged?.Invoke();
    }
}
