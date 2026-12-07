using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A choice of «куда присылать»: a chat, «Не присылать» (0) or, in a group, «Как для всех встреч» (-1).</summary>
public sealed record TelegramTargetOption(int Id, string Title)
{
    public override string ToString() => Title;
}

/// <summary>
/// Telegram (plan v2, stage 3, item 15): summaries, the follow-up email, tasks and «Итоги дня» go to the user's chat
/// or to a team group with the Replio bot. Settings → Интеграции connects chats (the bot's link opens in Telegram,
/// the app waits until the chat appears) and says where every meeting's summary and the evening «Итоги дня» go;
/// a group can send its meetings elsewhere («Как помогать»). «Сохранить ▾», «Задачи» and «Итоги дня» send by hand.
/// The text goes through the Replio server (ReplioClient.Telegram.cs), which keeps nothing.
/// </summary>
public partial class MainViewModel
{
    public const string SettingsIntegrations = "integrations";
    public const string ShareTasks = "tasks";
    public const string ShareDay = "day";

    private const int TelegramInherit = -1;
    // Long enough to find the bot and send the code by hand; the code itself works for half an hour.
    private static readonly TimeSpan TelegramConnectWait = TimeSpan.FromMinutes(10);

    private bool _telegramLoaded;
    private bool _telegramBusy;
    private bool _telegramWaiting;
    private string _telegramBot = string.Empty;
    private string _telegramCode = string.Empty;
    private bool _telegramGroupLink;
    private string _telegramError = string.Empty;
    private CancellationTokenSource? _telegramWait;
    private UiTimer? _telegramDayTimer;
    private DateTime _telegramDayTriedAt = DateTime.MinValue;

    public ObservableCollection<TelegramChat> TelegramChats { get; } = [];

    /// <summary>«Не присылать» and the chats: for every meeting and for «Итоги дня».</summary>
    public ObservableCollection<TelegramTargetOption> TelegramTargets { get; } = [];

    /// <summary>«Как для всех встреч», «Не присылать» and the chats: for one group.</summary>
    public ObservableCollection<TelegramTargetOption> TopicTelegramTargets { get; } = [];

    public RelayCommand ConnectTelegramCommand { get; private set; } = null!;
    public RelayCommand ConnectTelegramGroupCommand { get; private set; } = null!;
    public RelayCommand RemoveTelegramChatCommand { get; private set; } = null!;
    public RelayCommand ShareToTelegramCommand { get; private set; } = null!;
    public RelayCommand CopyTelegramCodeCommand { get; private set; } = null!;
    public RelayCommand TestTelegramChatCommand { get; private set; } = null!;
    public RelayCommand ResumeTelegramChatCommand { get; private set; } = null!;

    /// <summary>«Чаты привязываются к аккаунту Артём»: the same name the bot says in Telegram.</summary>
    public string TelegramAccountText => IsTelegramAvailable && (_account?.UserName.Trim() ?? string.Empty) is { Length: > 0 } name
        ? string.Format(L["TelegramAccountHint"], name)
        : string.Empty;

    public bool HasTelegramAccountText => TelegramAccountText.Length > 0;

    public bool IsSettingsIntegrations { get => SettingsSection == SettingsIntegrations; set { if (value) SettingsSection = SettingsIntegrations; } }

    /// <summary>The Replio server has its bot and the user is signed in.</summary>
    public bool IsTelegramAvailable => IsSignedIn && _account?.Telegram == true;

    public bool HasTelegramChats => IsTelegramAvailable && TelegramChats.Count > 0;

    public bool CanConnectTelegram => IsTelegramAvailable && !_telegramBusy;

    public bool IsTelegramWaiting => _telegramWaiting;

    /// <summary>One line under the Telegram card title: what to do or what is going on.</summary>
    public string TelegramStateText =>
        !IsSignedIn ? L["TelegramSignIn"]
        : _account?.Telegram != true ? L["TelegramUnavailable"]
        : _telegramWaiting ? L["TelegramWaiting"]
        : _telegramError.Length > 0 ? _telegramError
        : TelegramChats.Count == 0 ? L["TelegramNoChats"]
        : string.Empty;

    public bool HasTelegramStateText => TelegramStateText.Length > 0;

    /// <summary>While waiting: what to send the bot by hand if the link did not open Telegram.</summary>
    public bool HasTelegramManual => _telegramWaiting && _telegramCode.Length > 0 && _telegramBot.Length > 0;

    public string TelegramManualText => string.Format(L[_telegramGroupLink ? "TelegramManualGroup" : "TelegramManualPrivate"], "@" + _telegramBot);

    /// <summary>«/start код» works with every version of the server; in a group the command names the bot.</summary>
    public string TelegramManualCommand => _telegramCode.Length == 0 ? string.Empty
        : _telegramGroupLink ? "/start@" + _telegramBot + " " + _telegramCode
        : "/start " + _telegramCode;

    public TelegramTargetOption? SelectedTelegramAfterMeeting
    {
        get => TargetFor(TelegramTargets, _settings.TelegramAfterMeetingChat);
        set
        {
            if (value == null || value.Id == _settings.TelegramAfterMeetingChat)
            {
                return;
            }

            _settings.TelegramAfterMeetingChat = value.Id;
            PersistSettingsQuietly();
            OnPropertyChanged();
            RebuildTopicTelegramTargets();
            SyncTelegramRules();
        }
    }

    public TelegramTargetOption? SelectedTelegramDayDigest
    {
        get => TargetFor(TelegramTargets, _settings.TelegramDayDigestChat);
        set
        {
            if (value == null || value.Id == _settings.TelegramDayDigestChat)
            {
                return;
            }

            _settings.TelegramDayDigestChat = value.Id;
            // Turned on in the evening: today's summary goes at the next check, not tomorrow.
            _telegramDayTriedAt = DateTime.MinValue;
            PersistSettingsQuietly();
            OnPropertyChanged();
            SyncTelegramRules();
        }
    }

    public string TelegramDayDigestLabel => string.Format(L["TelegramDayDigestLabel"], _settings.TelegramDayDigestHour.ToString("00", CultureInfo.InvariantCulture) + ":00");

    /// <summary>The group's own rule; shown in «Как помогать» once a chat is connected.</summary>
    public bool ShowTopicTelegram => HasTelegramChats && SelectedTopic != null;

    public TelegramTargetOption? SelectedTopicTelegram
    {
        get => SelectedTopic is { } topic ? TargetFor(TopicTelegramTargets, topic.TelegramChat ?? TelegramInherit) : null;
        set
        {
            if (value == null || SelectedTopic is not { } topic)
            {
                return;
            }

            int? chat = value.Id == TelegramInherit ? null : value.Id;
            if (topic.TelegramChat == chat)
            {
                return;
            }

            topic.TelegramChat = chat;
            SaveTopics();
            OnPropertyChanged();
            SyncTelegramRules();
        }
    }

    private void InitializeTelegram()
    {
        ConnectTelegramCommand = new RelayCommand(() => _ = ConnectTelegramAsync(group: false), () => CanConnectTelegram);
        ConnectTelegramGroupCommand = new RelayCommand(() => _ = ConnectTelegramAsync(group: true), () => CanConnectTelegram);
        RemoveTelegramChatCommand = new RelayCommand(p => { if (p is TelegramChat chat) _ = RemoveTelegramChatAsync(chat); }, p => p is TelegramChat && !_telegramBusy);
        ShareToTelegramCommand = new RelayCommand(p => { if (p is string what) _ = ShareToTelegramAsync(what, null); }, _ => HasTelegramChats);
        TestTelegramChatCommand = new RelayCommand(p => { if (p is TelegramChat chat) _ = TelegramChatActionAsync(chat, "test"); }, p => p is TelegramChat { IsWorking: true } && !_telegramBusy);
        ResumeTelegramChatCommand = new RelayCommand(p => { if (p is TelegramChat chat) _ = TelegramChatActionAsync(chat, "resume"); }, p => p is TelegramChat { CanResume: true } && !_telegramBusy);
        CopyTelegramCodeCommand = new RelayCommand(() =>
        {
            if (TelegramManualCommand.Length > 0)
            {
                SetClipboardText(TelegramManualCommand);
                ShowFeedback(L["CopiedFeedback"]);
            }
        });
        RebuildTelegramTargets();
        _telegramDayTimer = new UiTimer { Interval = TimeSpan.FromMinutes(1) };
        _telegramDayTimer.Tick += (_, _) => _ = SendEveningDigestIfDueAsync();
        _telegramDayTimer.Start();
    }

    /// <summary>Signed in or out, the plan changed: the chats again (once), the card's texts.</summary>
    private void OnTelegramAccountChanged()
    {
        if (IsTelegramAvailable && !_telegramLoaded)
        {
            _telegramLoaded = true;
            _ = RefreshTelegramChatsAsync();
        }
        else if (!IsTelegramAvailable && TelegramChats.Count > 0)
        {
            TelegramChats.Clear();
            _telegramLoaded = false;
            RebuildTelegramTargets();
        }

        OnTelegramStateChanged();
    }

    /// <summary>Settings → Интеграции opened: the list may have changed in Telegram (/stop, the bot removed).</summary>
    private void OnIntegrationsOpened()
    {
        if (IsTelegramAvailable && !_telegramWaiting)
        {
            _ = RefreshTelegramChatsAsync();
        }
    }

    private void OnTelegramStateChanged()
    {
        foreach (string name in new[]
        {
            nameof(IsTelegramAvailable), nameof(HasTelegramChats), nameof(CanConnectTelegram), nameof(IsTelegramWaiting),
            nameof(TelegramStateText), nameof(HasTelegramStateText), nameof(ShowTopicTelegram), nameof(TelegramDayDigestLabel),
            nameof(HasTelegramManual), nameof(TelegramManualText), nameof(TelegramManualCommand),
            nameof(TelegramAccountText), nameof(HasTelegramAccountText)
        })
        {
            OnPropertyChanged(name);
        }

        ConnectTelegramCommand?.RaiseCanExecuteChanged();
        ConnectTelegramGroupCommand?.RaiseCanExecuteChanged();
        RemoveTelegramChatCommand?.RaiseCanExecuteChanged();
        ShareToTelegramCommand?.RaiseCanExecuteChanged();
        TestTelegramChatCommand?.RaiseCanExecuteChanged();
        ResumeTelegramChatCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>A group was opened: its own Telegram rule.</summary>
    private void OnTopicTelegramChanged()
    {
        RebuildTopicTelegramTargets();
        OnPropertyChanged(nameof(ShowTopicTelegram));
    }

    private static TelegramTargetOption? TargetFor(IEnumerable<TelegramTargetOption> options, int id) =>
        options.FirstOrDefault(o => o.Id == id) ?? options.FirstOrDefault(o => o.Id == 0);

    private void RebuildTelegramTargets()
    {
        TelegramTargets.Clear();
        TelegramTargets.Add(new TelegramTargetOption(0, L["TelegramTargetNone"]));
        foreach (TelegramChat chat in TelegramChats)
        {
            TelegramTargets.Add(new TelegramTargetOption(chat.Id, ChatTitle(chat)));
        }

        OnPropertyChanged(nameof(SelectedTelegramAfterMeeting));
        OnPropertyChanged(nameof(SelectedTelegramDayDigest));
        RebuildTopicTelegramTargets();
        OnTelegramStateChanged();
    }

    private void RebuildTopicTelegramTargets()
    {
        TopicTelegramTargets.Clear();
        TelegramTargetOption? common = TargetFor(TelegramTargets, _settings.TelegramAfterMeetingChat);
        TopicTelegramTargets.Add(new TelegramTargetOption(TelegramInherit, string.Format(L["TelegramTargetInherit"], common?.Title ?? L["TelegramTargetNone"])));
        foreach (TelegramTargetOption option in TelegramTargets)
        {
            TopicTelegramTargets.Add(option);
        }

        OnPropertyChanged(nameof(SelectedTopicTelegram));
    }

    /// <summary>«Анна» or «Отдел продаж (группа)».</summary>
    public string ChatTitle(TelegramChat chat) => chat.IsGroup ? string.Format(L["TelegramGroupTitle"], chat.Title) : chat.Title;

    private void SetTelegramChats(IReadOnlyList<TelegramChat> chats)
    {
        TelegramChats.Clear();
        foreach (TelegramChat chat in chats)
        {
            TelegramChats.Add(chat with { Display = ChatTitle(chat), StateText = ChatState(chat) });
        }

        RebuildTelegramTargets();
        SyncTelegramRules();
    }

    /// <summary>One line under the chat: works (and when it last got something), paused, or the bot stopped there.</summary>
    private string ChatState(TelegramChat chat)
    {
        if (chat.Blocked)
        {
            return L["TelegramChatBlocked"];
        }

        if (chat.Paused)
        {
            return L["TelegramChatPaused"];
        }

        if (chat.LastSent is not { } sent)
        {
            return L["TelegramChatOk"];
        }

        DateTime local = sent.ToLocalTime();
        string when = local.Date == DateTime.Today ? string.Format(L["TelegramChatToday"], local.ToString("HH:mm", CultureInfo.InvariantCulture))
            : local.Date == DateTime.Today.AddDays(-1) ? string.Format(L["TelegramChatYesterday"], local.ToString("HH:mm", CultureInfo.InvariantCulture))
            : local.ToString(IsEnglishInterface ? "MMM d, HH:mm" : "d MMMM, HH:mm", CultureInfo.CurrentUICulture);
        return string.Format(L["TelegramChatOkLast"], when);
    }

    /// <summary>
    /// Tells the server what Replio sends to each chat by itself, so the bot's «Статус» can say it: summaries after every
    /// meeting, only some groups' or none, and the «Итоги дня» hour. Group names and texts stay here.
    /// </summary>
    private void SyncTelegramRules()
    {
        string key = _replioKey;
        if (key.Length == 0 || !IsTelegramAvailable || TelegramChats.Count == 0)
        {
            return;
        }

        var rules = TelegramChats.Select(chat =>
        {
            int everyMeeting = _settings.TelegramAfterMeetingChat;
            bool all = everyMeeting == chat.Id && _topics.All(t => t.TelegramChat is null || t.TelegramChat == chat.Id);
            bool some = everyMeeting == chat.Id || _topics.Any(t => t.TelegramChat == chat.Id);
            return new TelegramRule(chat.Id, all ? "all" : some ? "some" : "none",
                _settings.TelegramDayDigestChat == chat.Id ? _settings.TelegramDayDigestHour : null);
        }).ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                await _replioClient.SendTelegramRulesAsync(key, rules, CancellationToken.None);
            }
            catch (Exception ex)
            {
                AppendLog("[telegram] Rules not sent: " + ex.Message);
            }
        });
    }

    /// <summary>«Проверить» (the bot writes «Replio на связи» there) or «Продолжить» after a pause.</summary>
    private async Task TelegramChatActionAsync(TelegramChat chat, string action)
    {
        string key = _replioKey;
        if (key.Length == 0)
        {
            return;
        }

        _telegramBusy = true;
        OnTelegramStateChanged();
        try
        {
            IReadOnlyList<TelegramChat> chats = await Task.Run(() => _replioClient.TelegramChatActionAsync(key, chat.Id, action, CancellationToken.None));
            SetTelegramChats(chats);
            ShowFeedback(string.Format(L[action == "test" ? "TelegramTestSent" : "TelegramResumed"], ChatTitle(chat)));
        }
        catch (Exception ex)
        {
            AppendLog("[telegram] " + action + " failed: " + ex.Message);
            NotificationRequested?.Invoke(L["ErrorTitle"], ex is ReplioApiException api ? api.Message : L["TelegramOffline"], true);
            _ = RefreshTelegramChatsAsync();
        }
        finally
        {
            _telegramBusy = false;
            OnTelegramStateChanged();
        }
    }

    private async Task RefreshTelegramChatsAsync()
    {
        string key = _replioKey;
        if (key.Length == 0)
        {
            return;
        }

        try
        {
            IReadOnlyList<TelegramChat> chats = await Task.Run(() => _replioClient.GetTelegramChatsAsync(key, CancellationToken.None));
            _telegramError = string.Empty;
            SetTelegramChats(chats);
        }
        catch (Exception ex)
        {
            AppendLog("[telegram] Chats could not be read: " + ex.Message);
            _telegramLoaded = false;
            _telegramError = ex is ReplioApiException api ? api.Message : L["TelegramOffline"];
            OnTelegramStateChanged();
        }
    }

    /// <summary>
    /// The bot's link opens in Telegram («Запустить» there connects the chat); the app waits for it to appear and meanwhile
    /// shows «/start код» to send the bot by hand, in case the link opened nothing.
    /// </summary>
    private async Task ConnectTelegramAsync(bool group)
    {
        string key = _replioKey;
        if (key.Length == 0 || _telegramBusy)
        {
            return;
        }

        _telegramWait?.Cancel();
        var wait = new CancellationTokenSource(TelegramConnectWait);
        _telegramWait = wait;
        _telegramBusy = true;
        _telegramError = string.Empty;
        OnTelegramStateChanged();
        try
        {
            TelegramLink link = await Task.Run(() => _replioClient.LinkTelegramAsync(key, CancellationToken.None));
            // A chat that was already connected and is linked again (the same chat, a new code) also ends the wait.
            Dictionary<int, DateTime?> before = TelegramChats.ToDictionary(c => c.Id, c => c.Linked);
            _telegramBot = link.Bot;
            _telegramCode = link.Code;
            _telegramGroupLink = group;
            OpenTelegramLink(link, group);
            _telegramWaiting = true;
            _telegramBusy = false;
            OnTelegramStateChanged();
            while (!wait.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), wait.Token);
                IReadOnlyList<TelegramChat> chats = await Task.Run(() => _replioClient.GetTelegramChatsAsync(key, wait.Token), wait.Token);
                TelegramChat? added = chats.FirstOrDefault(c =>
                    !before.TryGetValue(c.Id, out DateTime? linked) || (c.Linked != null && c.Linked != linked));
                if (added != null)
                {
                    SetTelegramChats(chats);
                    // The first chat connected: every meeting's summary goes there unless the user says otherwise.
                    if (_settings.TelegramAfterMeetingChat == 0 && TelegramChats.Count == 1)
                    {
                        SelectedTelegramAfterMeeting = TelegramTargets.FirstOrDefault(t => t.Id == added.Id);
                    }

                    ShowFeedback(string.Format(L["TelegramConnected"], ChatTitle(added)));
                    AppendLog("[telegram] Chat connected (" + added.Kind + ").");
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Not pressed in Telegram within three minutes: the link still works for a while, «Подключить» again.
        }
        catch (Exception ex)
        {
            _telegramError = ex is ReplioApiException api ? api.Message : L["TelegramOffline"];
            AppendLog("[telegram] Connect failed: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_telegramWait, wait))
            {
                _telegramWait = null;
                _telegramWaiting = false;
                _telegramCode = string.Empty;
            }

            _telegramBusy = false;
            wait.Dispose();
            OnTelegramStateChanged();
        }
    }

    /// <summary>
    /// Telegram for the computer installed: its own link (tg://) opens the bot right in it, without the browser page that
    /// asks to open Telegram. Otherwise, or if that fails, the t.me link in the browser (on the phone Telegram takes it itself).
    /// </summary>
    private void OpenTelegramLink(TelegramLink link, bool group)
    {
        string web = group && link.GroupUrl.Length > 0 ? link.GroupUrl : link.PrivateUrl;
        if (ExternalUrlOpener == null && link.Bot.Length > 0 && link.Code.Length > 0 && HasTelegramApp())
        {
            string app = "tg://resolve?domain=" + Uri.EscapeDataString(link.Bot) + (group ? "&startgroup=" : "&start=") + Uri.EscapeDataString(link.Code);
            try
            {
                Process.Start(new ProcessStartInfo(app) { UseShellExecute = true })?.Dispose();
                AppendLog("[telegram] Link opened in the Telegram app.");
                return;
            }
            catch (Exception ex)
            {
                AppendLog("[telegram] Telegram app did not open: " + ex.Message);
            }
        }

        OpenUrl(web);
    }
    private async Task RemoveTelegramChatAsync(TelegramChat chat)
    {
        string key = _replioKey;
        if (key.Length == 0)
        {
            return;
        }

        _telegramBusy = true;
        OnTelegramStateChanged();
        try
        {
            IReadOnlyList<TelegramChat> chats = await Task.Run(() => _replioClient.RemoveTelegramChatAsync(key, chat.Id, CancellationToken.None));
            SetTelegramChats(chats);
            if (_settings.TelegramAfterMeetingChat == chat.Id)
            {
                _settings.TelegramAfterMeetingChat = 0;
            }

            if (_settings.TelegramDayDigestChat == chat.Id)
            {
                _settings.TelegramDayDigestChat = 0;
            }

            PersistSettingsQuietly();
            OnPropertyChanged(nameof(SelectedTelegramAfterMeeting));
            OnPropertyChanged(nameof(SelectedTelegramDayDigest));
            RebuildTopicTelegramTargets();
        }
        catch (Exception ex)
        {
            NotificationRequested?.Invoke(L["ErrorTitle"], ex is ReplioApiException api ? api.Message : L["TelegramOffline"], true);
        }
        finally
        {
            _telegramBusy = false;
            OnTelegramStateChanged();
        }
    }

    // ---------- sending ----------

    /// <summary>
    /// By hand: <paramref name="what"/> is «summary», «transcript» or «email» of the open meeting, «tasks» (the open
    /// tasks in view) or «day» (the «Итоги дня» shown). No chat given: the one every meeting goes to, else the first.
    /// </summary>
    public async Task ShareToTelegramAsync(string what, TelegramChat? chat)
    {
        chat ??= TelegramChats.FirstOrDefault(c => c.Id == _settings.TelegramAfterMeetingChat) ?? TelegramChats.FirstOrDefault();
        if (chat == null)
        {
            return;
        }

        IReadOnlyList<string>? parts = what switch
        {
            ExportSummary or ExportTranscript or ExportEmail when SelectedSession is { } session => MeetingMessage(session, what),
            ShareTasks => TasksMessage(),
            ShareDay => DayMessage(),
            ExportReport => ReportMessage(),
            _ => null
        };
        if (parts == null || parts.Count == 0)
        {
            ShowFeedback(L["ExportEmpty"]);
            return;
        }

        if (await SendTelegramAsync(chat.Id, parts))
        {
            ShowFeedback(string.Format(L["TelegramSent"], ChatTitle(chat)));
        }
    }

    private async Task<bool> SendTelegramAsync(int chatId, IReadOnlyList<string> parts, bool quiet = false)
    {
        string key = _replioKey;
        if (key.Length == 0)
        {
            return false;
        }

        try
        {
            await Task.Run(() => _replioClient.SendTelegramAsync(key, chatId, parts, CancellationToken.None));
            AppendLog($"[telegram] Sent {parts.Count} message(s).");
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("[telegram] Send failed: " + ex.Message);
            if (ex is ReplioApiException { Code: "chat_gone" or "chat_not_found" or "chat_blocked" or "chat_paused" })
            {
                _ = RefreshTelegramChatsAsync();
            }

            // «Пауза» is the user's own choice: an automatic summary simply waits, no warning
            if (quiet && ex is ReplioApiException { Code: "chat_paused" })
            {
                return false;
            }

            string message = ex is ReplioApiException api ? api.Message : L["TelegramOffline"];
            NotificationRequested?.Invoke(L[quiet ? "TelegramAutoFailedTitle" : "ErrorTitle"], message, true);
            return false;
        }
    }

    /// <summary>«30 ноября, 13:00 · 42 мин · группа «Продажи»»: when, how long and from which group.</summary>
    private string MeetingSubtitle(SessionSummary session)
    {
        string date = session.StartedAt.ToString(IsEnglishInterface ? "MMMM d, HH:mm" : "d MMMM, HH:mm", CultureInfo.CurrentUICulture);
        string length = session.Usage.SessionDurationMinutes >= 1 ? " · " + session.Usage.SessionDurationText : string.Empty;
        string group = _topics.FirstOrDefault(t => t.Id == session.TopicId)?.Name ?? string.Empty;
        return date + length + (group.Length > 0 ? " · " + string.Format(L["TelegramGroupLine"], group) : string.Empty);
    }

    private IReadOnlyList<string>? MeetingMessage(SessionSummary session, string what)
    {
        string subtitle = MeetingSubtitle(session);
        switch (what)
        {
            case ExportSummary:
                string summary = ReferenceEquals(session, SelectedSession) ? DisplayedSummary : session.SummaryText ?? string.Empty;
                return string.IsNullOrWhiteSpace(summary)
                    ? null
                    : TelegramFormat.Split(TelegramFormat.Header("📝 " + L["TelegramSummaryTitle"] + ": " + session.Title, subtitle),
                        TelegramFormat.FromMarkdown(SessionScreenshots.StripLinks(SessionScreenshots.RemoveSection(summary))));
            case ExportEmail:
                string email = session.FollowUpEmailText ?? string.Empty;
                return string.IsNullOrWhiteSpace(email)
                    ? null
                    : TelegramFormat.Split(TelegramFormat.Header(L["TelegramEmailTitle"] + ": " + session.Title, subtitle), TelegramFormat.FromPlain(email));
            case ExportTranscript:
                var lines = new StringBuilder();
                foreach (SessionTranscriptItem line in session.Transcript.Where(l => !l.IsMarker && !string.IsNullOrWhiteSpace(l.Text)))
                {
                    lines.Append(line.Timestamp.ToString("HH:mm", CultureInfo.InvariantCulture)).Append(' ');
                    if (!string.IsNullOrWhiteSpace(line.SpeakerName))
                    {
                        lines.Append(line.SpeakerName).Append(": ");
                    }

                    lines.AppendLine(line.Text.Trim());
                }

                return lines.Length == 0
                    ? null
                    : TelegramFormat.Split(TelegramFormat.Header(L["ExportKindTranscript"] + ": " + session.Title, subtitle), TelegramFormat.FromPlain(lines.ToString()));
            default:
                return null;
        }
    }

    /// <summary>The open tasks in view, under their meetings.</summary>
    private IReadOnlyList<string>? TasksMessage()
    {
        List<MeetingTaskItem> open = TaskItems.Where(t => !t.IsDone).ToList();
        if (open.Count == 0)
        {
            return null;
        }

        var body = new StringBuilder();
        foreach (IGrouping<SessionSummary, MeetingTaskItem> meeting in open.GroupBy(t => t.Session))
        {
            if (body.Length > 0)
            {
                body.Append('\n');
            }

            body.Append("<i>").Append(TelegramFormat.Escape(meeting.First().MeetingLine)).Append("</i>\n");
            foreach (MeetingTaskItem task in meeting)
            {
                body.Append("☐ ").Append(TelegramFormat.Escape(task.Text));
                if (task.HasDetails)
                {
                    body.Append(" — ").Append(TelegramFormat.Escape(task.Details));
                }

                body.Append('\n');
            }
        }

        string scope = SelectedTopic?.Name ?? L["TopicAllSessions"];
        return TelegramFormat.Split(TelegramFormat.Header(L["TopicTabTasks"] + " · " + scope, string.Format(L["TasksSummary"], open.Count)), body.ToString().TrimEnd());
    }

    private IReadOnlyList<string>? DayMessage() =>
        HasDayDigest ? DigestMessage(_digestDay, DayDigestText) : null;

    private IReadOnlyList<string> DigestMessage(DateTime day, string text) =>
        TelegramFormat.Split(TelegramFormat.Header(L["TopicTabDay"] + " · " + DayTitle(day), null), TelegramFormat.FromMarkdown(text));

    /// <summary>After a meeting's summary (and its name): to the group's chat or the one for every meeting.</summary>
    private async Task ShareMeetingAutomaticallyAsync(string sessionId)
    {
        if (!IsTelegramAvailable || _sessionLifecycleService.GetById(sessionId) is not { } session)
        {
            return;
        }

        SessionTopic? topic = _topics.FirstOrDefault(t => t.Id == session.TopicId);
        int chat = topic?.TelegramChat ?? _settings.TelegramAfterMeetingChat;
        if (chat <= 0 || MeetingMessage(session, ExportSummary) is not { Count: > 0 } parts)
        {
            return;
        }

        if (await SendTelegramAsync(chat, parts, quiet: true))
        {
            AppendLog("[telegram] Meeting summary sent automatically.");
        }
    }

    /// <summary>The name of the meeting comes from its summary first, then the summary goes to Telegram under it.</summary>
    private async Task TitleThenShareAsync(string sessionId, string summary)
    {
        try
        {
            await AutoTitleSessionAsync(sessionId, summary);
        }
        catch (Exception ex)
        {
            AppendLog("[telegram] Title before sending failed: " + ex.Message);
        }

        await ShareMeetingAutomaticallyAsync(sessionId);
        await SendMeetingToCrmAutomaticallyAsync(sessionId);
    }

    /// <summary>
    /// Every evening at the hour set (19:00): today's «Итоги дня» go to the chosen chat, made first when there are
    /// none yet or the meetings changed. Not while recording; a failure is tried again in half an hour.
    /// </summary>
    private async Task SendEveningDigestIfDueAsync()
    {
        DateTime now = DateTime.Now;
        string today = DayKey(now.Date);
        int chat = _settings.TelegramDayDigestChat;
        if (chat <= 0 || !IsTelegramAvailable || IsCapturing || now.Hour < _settings.TelegramDayDigestHour ||
            _settings.TelegramDayDigestSentOn == today || now - _telegramDayTriedAt < TimeSpan.FromMinutes(30))
        {
            return;
        }

        List<SessionSummary> sessions = CompletedSessions.Where(s => s.StartedAt.Date == now.Date).OrderBy(s => s.StartedAt).ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        _telegramDayTriedAt = now;
        DayDigest? digest = _home.Digests.FirstOrDefault(d => d.Date == today);
        if (digest == null || digest.Stamp != DayStamp(sessions))
        {
            digest = await BuildDayDigestCoreAsync(now.Date, sessions, quiet: true);
            if (digest == null)
            {
                return;
            }

            RefreshDayDigest();
        }

        if (await SendTelegramAsync(chat, DigestMessage(now.Date, digest.Text), quiet: true))
        {
            _settings.TelegramDayDigestSentOn = today;
            PersistSettingsQuietly();
            AppendLog("[telegram] Day summary sent in the evening.");
        }
    }
}
