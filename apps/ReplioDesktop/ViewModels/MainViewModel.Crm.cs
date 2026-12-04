using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// Битрикс24 and amoCRM (plan v2, stage 3, item 17; plans «Про», «Команда» and «Приватный»): a group of meetings is
/// tied to a deal («Как помогать» → «Сделка в CRM»), and each meeting's summary goes to the deal's history and its
/// open tasks become the deal's tasks, by themselves after the summary or with «В CRM» by hand. Settings →
/// Интеграции connects the CRM: a Битрикс24 incoming webhook or an amoCRM long-lived token. The app talks to the CRM
/// itself (CrmClient); the address and the key stay on this device.
/// </summary>
public partial class MainViewModel
{
    private bool _crmBusy;
    private string _crmStatus = string.Empty;
    private string _crmKindChoice = CrmBitrixSoon ? CrmClient.AmoCrm : CrmClient.Bitrix24;
    private string _crmAddressInput = string.Empty;
    private string _crmTokenInput = string.Empty;
    private string _crmDealSearch = string.Empty;
    private string _crmSearchStatus = string.Empty;

    public ObservableCollection<CrmDeal> CrmDealResults { get; } = [];

    public RelayCommand ConnectCrmCommand { get; private set; } = null!;
    public RelayCommand DisconnectCrmCommand { get; private set; } = null!;
    public RelayCommand SearchCrmDealsCommand { get; private set; } = null!;
    public RelayCommand BindCrmDealCommand { get; private set; } = null!;
    public RelayCommand UnbindCrmDealCommand { get; private set; } = null!;

    /// <summary>The plan has the CRM and the user is signed in.</summary>
    public bool IsCrmAvailable => IsSignedIn && _account?.Crm == true;

    /// <summary>«Битрикс24 и amoCRM — в тарифах Про и Команда» (signed in, a plan without them).</summary>
    public bool IsCrmLocked => IsSignedIn && _account != null && !_account.Crm;

    public bool IsCrmSignInNeeded => !IsSignedIn;

    public bool IsCrmConnected => _settings.CrmKind.Length > 0 && _settings.CrmAddress.Length > 0;

    public bool IsCrmReady => IsCrmAvailable && IsCrmConnected;

    public bool ShowCrmConnect => IsCrmAvailable && !IsCrmConnected;

    /// <summary>
    /// Битрикс24 is not tried on a real portal yet (Arteom 2026-11-30): in 1.1.5 it shows «Битрикс24 (скоро)» and cannot
    /// be chosen; amoCRM is the one to connect. A portal connected before keeps working.
    /// </summary>
    public const bool CrmBitrixSoon = true;

    public bool IsCrmBitrixEnabled => !CrmBitrixSoon;

    public string CrmBitrixLabel => CrmBitrixSoon ? L["CrmBitrixSoon"] : "Битрикс24";

    public bool IsCrmBitrixChoice
    {
        get => _crmKindChoice == CrmClient.Bitrix24;
        set { if (value && !CrmBitrixSoon) SetCrmKindChoice(CrmClient.Bitrix24); }
    }

    public bool IsCrmAmoChoice
    {
        get => _crmKindChoice == CrmClient.AmoCrm;
        set { if (value) SetCrmKindChoice(CrmClient.AmoCrm); }
    }

    public string CrmAddressLabel => L[IsCrmAmoChoice ? "CrmAmoAddress" : "CrmBitrixAddress"];

    public string CrmAddressPlaceholder => IsCrmAmoChoice ? "firma.amocrm.ru" : "https://firma.bitrix24.ru/rest/1/…/";

    public string CrmHowTo => L[IsCrmAmoChoice ? "CrmAmoHowTo" : "CrmBitrixHowTo"];

    public string CrmAddressInput
    {
        get => _crmAddressInput;
        set { _crmAddressInput = value ?? string.Empty; OnPropertyChanged(); CrmStatus = string.Empty; }
    }

    public string CrmTokenInput
    {
        get => _crmTokenInput;
        set { _crmTokenInput = value ?? string.Empty; OnPropertyChanged(); CrmStatus = string.Empty; }
    }

    /// <summary>«Подключено: Битрикс24 · firma.bitrix24.ru».</summary>
    public string CrmConnectedText => string.Format(L["CrmConnected"], CrmName(_settings.CrmKind), _settings.CrmAccountName);

    /// <summary>«Проверяю…», a refusal of the CRM, «Отправлено».</summary>
    public string CrmStatus
    {
        get => _crmStatus;
        private set
        {
            if (_crmStatus == value)
            {
                return;
            }

            _crmStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCrmStatus));
        }
    }

    public bool HasCrmStatus => _crmStatus.Length > 0;

    // ---------- the group's deal («Как помогать») ----------

    public bool ShowTopicCrm => IsCrmReady && SelectedTopic != null;

    public bool HasTopicCrmDeal => TopicDealId(SelectedTopic) != null;

    public bool ShowTopicCrmSearch => ShowTopicCrm && !HasTopicCrmDeal;

    public string TopicCrmDealTitle => SelectedTopic?.CrmDealTitle ?? string.Empty;

    public bool TopicCrmAuto
    {
        get => SelectedTopic?.CrmAuto != false;
        set
        {
            if (SelectedTopic is not { } topic || (topic.CrmAuto != false) == value)
            {
                return;
            }

            topic.CrmAuto = value ? null : false;
            SaveTopics();
            OnPropertyChanged();
        }
    }

    public string CrmDealSearch
    {
        get => _crmDealSearch;
        set { _crmDealSearch = value ?? string.Empty; OnPropertyChanged(); }
    }

    public string CrmSearchStatus
    {
        get => _crmSearchStatus;
        private set
        {
            _crmSearchStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCrmSearchStatus));
        }
    }

    public bool HasCrmSearchStatus => _crmSearchStatus.Length > 0;

    public bool HasCrmDealResults => CrmDealResults.Count > 0;

    /// <summary>«В CRM: Поставка трансформаторов» in the summary's menu: the deal of the meeting's group, if any.</summary>
    public string? CrmDealTitleFor(SessionSummary? session) =>
        IsCrmReady && session != null && _topics.FirstOrDefault(t => t.Id == session.TopicId) is { } topic && TopicDealId(topic) != null
            ? topic.CrmDealTitle ?? string.Empty
            : null;

    private void InitializeCrm()
    {
        if (_settings.CrmKind.Length > 0)
        {
            _crmKindChoice = _settings.CrmKind;
        }

        ConnectCrmCommand = new RelayCommand(() => _ = ConnectCrmAsync(), () => !_crmBusy && IsCrmAvailable);
        DisconnectCrmCommand = new RelayCommand(DisconnectCrm, () => IsCrmConnected);
        SearchCrmDealsCommand = new RelayCommand(() => _ = SearchCrmDealsAsync(), () => !_crmBusy && IsCrmReady);
        BindCrmDealCommand = new RelayCommand(p => { if (p is CrmDeal deal) BindCrmDeal(deal); }, p => p is CrmDeal);
        UnbindCrmDealCommand = new RelayCommand(UnbindCrmDeal, () => HasTopicCrmDeal);
    }

    private void SetCrmKindChoice(string kind)
    {
        if (_crmKindChoice == kind)
        {
            return;
        }

        _crmKindChoice = kind;
        CrmStatus = string.Empty;
        foreach (string name in new[] { nameof(IsCrmBitrixChoice), nameof(IsCrmAmoChoice), nameof(CrmAddressLabel), nameof(CrmAddressPlaceholder), nameof(CrmHowTo) })
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>Signed in or out, the plan, the connection or the open group changed.</summary>
    private void OnCrmStateChanged()
    {
        foreach (string name in new[]
        {
            nameof(IsCrmAvailable), nameof(IsCrmLocked), nameof(IsCrmSignInNeeded), nameof(IsCrmConnected), nameof(IsCrmReady),
            nameof(ShowCrmConnect), nameof(CrmConnectedText), nameof(ShowTopicCrm), nameof(HasTopicCrmDeal), nameof(ShowTopicCrmSearch),
            nameof(TopicCrmDealTitle), nameof(TopicCrmAuto)
        })
        {
            OnPropertyChanged(name);
        }

        ConnectCrmCommand?.RaiseCanExecuteChanged();
        DisconnectCrmCommand?.RaiseCanExecuteChanged();
        SearchCrmDealsCommand?.RaiseCanExecuteChanged();
        UnbindCrmDealCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>Another group was opened: its deal, and the search of the last one is forgotten.</summary>
    private void OnTopicCrmChanged()
    {
        CrmDealResults.Clear();
        CrmDealSearch = SelectedTopic?.Name ?? string.Empty;
        CrmSearchStatus = string.Empty;
        OnPropertyChanged(nameof(HasCrmDealResults));
        OnCrmStateChanged();
    }

    private static string CrmName(string kind) => kind == CrmClient.AmoCrm ? "amoCRM" : "Битрикс24";

    private CrmClient CurrentCrm() => new(_settings.CrmKind, _settings.CrmAddress, _settings.CrmToken, IsEnglishInterface);

    /// <summary>The group's deal id in the CRM connected now; null when none or it belongs to another CRM.</summary>
    private string? TopicDealId(SessionTopic? topic)
    {
        if (topic?.CrmDeal is not { Length: > 0 } deal || !IsCrmConnected)
        {
            return null;
        }

        string prefix = _settings.CrmKind + ":";
        return deal.StartsWith(prefix, StringComparison.Ordinal) ? deal[prefix.Length..] : null;
    }

    private void SetCrmBusy(bool busy)
    {
        _crmBusy = busy;
        ConnectCrmCommand.RaiseCanExecuteChanged();
        SearchCrmDealsCommand.RaiseCanExecuteChanged();
    }

    // ---------- connecting ----------

    private async Task ConnectCrmAsync()
    {
        string kind = _crmKindChoice;
        string address = CrmClient.NormalizeAddress(kind, CrmAddressInput);
        string token = CrmTokenInput.Trim();
        if (address.Length == 0)
        {
            CrmStatus = L[kind == CrmClient.AmoCrm ? "CrmAmoBadAddress" : "CrmBitrixBadAddress"];
            return;
        }

        if (kind == CrmClient.AmoCrm && token.Length < 20)
        {
            CrmStatus = L["CrmAmoNoToken"];
            return;
        }

        SetCrmBusy(true);
        CrmStatus = L["CrmChecking"];
        try
        {
            var client = new CrmClient(kind, address, kind == CrmClient.AmoCrm ? token : string.Empty, IsEnglishInterface);
            string name = await client.CheckAsync(CancellationToken.None);
            _settings.CrmKind = kind;
            _settings.CrmAddress = address;
            _settings.CrmToken = kind == CrmClient.AmoCrm ? token : string.Empty;
            _settings.CrmAccountName = name;
            PersistSettingsQuietly();
            CrmAddressInput = string.Empty;
            CrmTokenInput = string.Empty;
            CrmStatus = string.Empty;
            AppendLog($"[crm] {CrmName(kind)} connected.");
            ShowFeedback(string.Format(L["CrmConnectedFeedback"], CrmName(kind)));
        }
        catch (CrmException ex)
        {
            CrmStatus = ex.Message;
            AppendLog($"[crm] {CrmName(kind)} not connected: {ex.Message}");
        }
        finally
        {
            SetCrmBusy(false);
            OnCrmStateChanged();
        }
    }

    private void DisconnectCrm()
    {
        AppendLog($"[crm] {CrmName(_settings.CrmKind)} disconnected.");
        // The deals chosen for groups stay: connected again, the same CRM finds them.
        _settings.CrmKind = string.Empty;
        _settings.CrmAddress = string.Empty;
        _settings.CrmToken = string.Empty;
        _settings.CrmAccountName = string.Empty;
        PersistSettingsQuietly();
        CrmStatus = string.Empty;
        CrmDealResults.Clear();
        OnPropertyChanged(nameof(HasCrmDealResults));
        OnCrmStateChanged();
    }

    // ---------- the group's deal ----------

    private async Task SearchCrmDealsAsync()
    {
        SetCrmBusy(true);
        CrmSearchStatus = L["CrmSearching"];
        try
        {
            IReadOnlyList<CrmDeal> deals = await CurrentCrm().FindDealsAsync(CrmDealSearch, CancellationToken.None);
            CrmDealResults.Clear();
            foreach (CrmDeal deal in deals)
            {
                CrmDealResults.Add(deal.Title.Length > 0 ? deal : deal with { Title = "#" + deal.Id });
            }

            CrmSearchStatus = deals.Count == 0 ? L["CrmNothingFound"] : string.Empty;
        }
        catch (CrmException ex)
        {
            CrmSearchStatus = ex.Message;
        }
        finally
        {
            SetCrmBusy(false);
            OnPropertyChanged(nameof(HasCrmDealResults));
        }
    }

    private void BindCrmDeal(CrmDeal deal)
    {
        if (SelectedTopic is not { } topic)
        {
            return;
        }

        topic.CrmDeal = _settings.CrmKind + ":" + deal.Id;
        topic.CrmDealTitle = deal.Title;
        SaveTopics();
        CrmDealResults.Clear();
        CrmSearchStatus = string.Empty;
        OnPropertyChanged(nameof(HasCrmDealResults));
        OnCrmStateChanged();
        AppendLog("[crm] A deal was chosen for the group.");
    }

    private void UnbindCrmDeal()
    {
        if (SelectedTopic is not { } topic)
        {
            return;
        }

        topic.CrmDeal = null;
        topic.CrmDealTitle = null;
        SaveTopics();
        CrmDealSearch = topic.Name;
        OnCrmStateChanged();
    }

    // ---------- sending ----------

    /// <summary>After a meeting's summary: to the group's deal, unless the group says not to.</summary>
    private async Task SendMeetingToCrmAutomaticallyAsync(string sessionId)
    {
        if (!IsCrmReady || _sessionLifecycleService.GetById(sessionId) is not { } session ||
            _topics.FirstOrDefault(t => t.Id == session.TopicId) is not { } topic || TopicDealId(topic) == null || topic.CrmAuto == false)
        {
            return;
        }

        await SendMeetingToCrmAsync(sessionId, quiet: true);
    }

    /// <summary>
    /// The meeting's summary as a comment in the deal's history and its open tasks (not sent before) as the deal's
    /// tasks, due the next working day at 18:00 (the summary's «Срок» goes into the task's text).
    /// </summary>
    public async Task SendMeetingToCrmAsync(string sessionId, bool quiet)
    {
        SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
        SessionTopic? topic = session == null ? null : _topics.FirstOrDefault(t => t.Id == session.TopicId);
        string? dealId = TopicDealId(topic);
        if (session == null || !IsCrmReady)
        {
            return;
        }

        if (dealId == null || topic == null)
        {
            if (!quiet)
            {
                ShowFeedback(L["CrmNoDeal"]);
            }

            return;
        }

        string summary = session.SummaryText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(summary) || IsEmptyRecording(session))
        {
            if (!quiet)
            {
                ShowFeedback(L["ExportEmpty"]);
            }

            return;
        }

        SetCrmBusy(true);
        try
        {
            CrmClient crm = CurrentCrm();
            string clean = SessionScreenshots.StripLinks(SessionScreenshots.RemoveSection(summary));
            string subtitle = MeetingSubtitle(session);
            string note = SessionExport.ToPlainText(SessionExport.FromMarkdown(L["CrmNoteTitle"] + ": " + session.Title, subtitle, clean)).Trim();
            await crm.AddNoteAsync(dealId, note, CancellationToken.None);

            HashSet<string> done = [.. session.DoneTasks ?? []];
            HashSet<string> sent = [.. session.CrmTaskKeys ?? []];
            List<MeetingTask> tasks = MeetingTasks.Parse(clean).Where(t => !done.Contains(t.Key) && !sent.Contains(t.Key)).ToList();
            DateTime due = NextWorkingEvening(DateTime.Now);
            var made = new List<string>();
            foreach (MeetingTask task in tasks.Take(30))
            {
                string title = task.Owner.Length > 0 ? task.Owner + ": " + task.Text : task.Text;
                var description = new StringBuilder();
                if (task.Due.Length > 0)
                {
                    description.Append(L["CrmTaskDue"]).Append(": ").Append(task.Due).Append('\n');
                }

                description.Append(L["CrmTaskFrom"]).Append(": ").Append(session.Title).Append(" (").Append(subtitle).Append(')');
                await crm.AddTaskAsync(dealId, title, description.ToString(), due, CancellationToken.None);
                made.Add(task.Key);
            }

            if (made.Count > 0)
            {
                _sessionLifecycleService.AddCrmTaskKeys(sessionId, made);
                _sessionLifecycleService.Flush();
            }

            AppendLog($"[crm] Meeting sent to the deal: summary and {made.Count} task(s).");
            string text = made.Count == 0
                ? string.Format(L["CrmSent"], topic.CrmDealTitle)
                : string.Format(L["CrmSentWithTasks"], topic.CrmDealTitle, made.Count);
            if (quiet)
            {
                AppendLog("[crm] " + text);
            }
            else
            {
                ShowFeedback(text);
            }
        }
        catch (CrmException ex)
        {
            AppendLog("[crm] Not sent: " + ex.Message);
            NotificationRequested?.Invoke(L["CrmFailedTitle"], ex.Message, true);
        }
        finally
        {
            SetCrmBusy(false);
        }
    }

    /// <summary>The next working day (Monday to Friday) at 18:00.</summary>
    private static DateTime NextWorkingEvening(DateTime now)
    {
        DateTime day = now.Date.AddDays(1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            day = day.AddDays(1);
        }

        return day.AddHours(18);
    }
}
