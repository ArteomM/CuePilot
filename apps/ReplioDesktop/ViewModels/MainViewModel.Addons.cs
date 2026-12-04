using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// The add-ons «Суфлёр» and «Локально» (Arteom 2026-11-27; plan: .claude/plans/2026-11-27-addons-app.md). Shared by both
/// platforms: the flags, the quiet hints and the «Подробнее» card live here; the windows only show them.
/// • Without the prompter (features.prompter false) the bar has no «Суфлёр», the key is not watched and «Что сказать» is
///   Russian; a recording where the other side speaks another language for about two minutes gets one quiet line about it.
/// • An older server without these fields: everything stays available, nothing is offered.
/// • A running recording keeps what it started with: a lost add-on applies after it (the account is held back), a gained
///   one at once. The server's own refusal (403) of a prompter request ends the prompter for the rest of the recording.
/// • «Локально» or the own AI server ending never switches to the cloud silently: the user confirms it first.
/// </summary>
public partial class MainViewModel
{
    private static readonly TimeSpan AddonHintSnooze = TimeSpan.FromDays(14);
    private static readonly TimeSpan ForeignSpeechBeforeHint = TimeSpan.FromMinutes(2);
    private const int ForeignLinesBeforeHint = 6;

    /// <summary>
    /// «Суфлёр» is hidden for now (Arteom 2026-12-04: «пока скроем функцию суфлёр везде, сосредоточимся на основном»): no
    /// switch on the floating bar, no panel, no key, no hints and no offers, on every platform and whatever the plan says.
    /// The code stays; false brings it all back. «Микрофон Replio для звонков» stays in «Речь» only while it is on (a call
    /// may be using it), so whoever turned it on can still turn it off.
    /// </summary>
    public static bool PrompterHidden => true;

    private bool _prompterRefusedThisRecording;
    private ReplioAccountInfo? _deferredAccount;
    private DateTime? _foreignSpeechSince;
    private int _foreignLines;
    private int _russianLinesInRow;
    private bool _languageHintShown;

    public AddonCardViewModel AddonCard { get; private set; } = null!;

    public RelayCommand OpenAddonCardCommand { get; private set; } = null!;
    public RelayCommand SnoozeAddonHintCommand { get; private set; } = null!;
    public RelayCommand OpenMicSetupCommand { get; private set; } = null!;
    public RelayCommand ConfirmCloudProcessingCommand { get; private set; } = null!;
    public RelayCommand ExtendAddonsCommand { get; private set; } = null!;

    /// <summary>«Подробнее» from the floating bar: the main window comes forward with the card.</summary>
    public event Action? RestoreMainWindowRequested;

    /// <summary>Windows: open «Микрофон Replio для звонков» (the VB-CABLE set-up).</summary>
    public event Action? MicSetupRequested;

    /// <summary>A question with two answers (title, message, first, second): 1 = the first, 2 = the second, 0 = closed.</summary>
    public event Func<string, string, string, string, int>? ChoiceRequested;

    private void InitializeAddons()
    {
        AddonCard = new AddonCardViewModel(L, _ => OpenUrl(AddonsUrl), StartPrompterTrialAsync, DismissAddonHint);
        OpenAddonCardCommand = new RelayCommand(parameter => OpenAddonCard(parameter as string ?? "prompter"));
        SnoozeAddonHintCommand = new RelayCommand(parameter => SnoozeAddonHint(parameter as string ?? string.Empty));
        OpenMicSetupCommand = new RelayCommand(() => MicSetupRequested?.Invoke(), () => HasMicBridge);
        ConfirmCloudProcessingCommand = new RelayCommand(ConfirmCloudProcessing);
        ExtendAddonsCommand = new RelayCommand(() => OpenUrl(AddonsUrl));
        Prompter.HintLinkCommand = new RelayCommand(() => MicSetupRequested?.Invoke());
        OnAddonsChanged();
    }

    // ---------- what the plan allows ----------

    private ReplioAddons Addons => _account?.Addons ?? ReplioAddons.Unknown;

    private string AddonsUrl => Addons.AddonsUrl;

    /// <summary>
    /// The plan has the prompter: features.prompter, or a server that does not report add-ons yet, developer mode or no
    /// account (then nothing changes against before).
    /// </summary>
    public bool IsPrompterAllowed => !PrompterHidden && (IsDeveloperMode || !IsSignedIn || _account == null || !Addons.Known || Addons.Prompter);

    /// <summary>Allowed and not refused by the server during this recording: the switch, the panel and the key.</summary>
    public bool IsPrompterAvailable => IsPrompterAllowed && !_prompterRefusedThisRecording;

    /// <summary>«Приватный»: no add-on hints at all.</summary>
    private bool IsPrivatePlan => _account is { } account &&
        (account.Addons.PrivateOverride ?? string.Equals(account.PlanId, "private", StringComparison.OrdinalIgnoreCase));

    /// <summary>Hints about add-ons: a signed-in plan whose server knows them, not «Приватный», not developer mode.</summary>
    private bool CanOfferAddons => !IsDeveloperMode && IsSignedIn && _account is { Addons.Known: true } && !IsPrivatePlan;

    /// <summary>
    /// The prompter exists in this app (Windows; the Mac prompter is a later stage): its hints and «Суфлёр отключён» are not
    /// shown where it would sell or end something that is not there.
    /// </summary>
    private static bool PrompterOnThisPlatform => !PrompterHidden && OperatingSystem.IsWindows();

    /// <summary>«Речь»: «Суфлёр для звонков на других языках подключается в тарифе. Подробнее».</summary>
    public bool ShowPrompterAddonHint => PrompterOnThisPlatform && CanOfferAddons && !IsPrompterAllowed && !IsAddonHintHidden("prompter");

    /// <summary>«Речь»: «Нужно, чтобы звук не покидал компьютер? Дополнение «Локально». Подробнее».</summary>
    public bool ShowLocalAddonHint => CanOfferAddons && !CanUseLocalStt && !IsAddonHintHidden("local");

    /// <summary>The «Локально» add-on is on.</summary>
    public bool IsLocalAddon => !IsDeveloperMode && _account?.Addons.LocalActive == true;

    /// <summary>Speech is recognised on this computer now (the floating bar's hint says so).</summary>
    public bool IsSpeechOnComputer => CanUseLocalStt && !EffectiveUseApiStt;

    /// <summary>The title of the «on this computer» card: «Речь распознаётся на этом компьютере» with «Локально».</summary>
    public string LocalSpeechTitle => IsLocalAddon ? L["AddonLocalSpeechTitle"] : L["SttLocalTitle"];

    /// <summary>«Локально» with an own server: «Подсказки и итоги идут через ваш сервер»; «Приватный»: the company's.</summary>
    public string CompanyServiceTitleText => IsLocalAddon ? L["AddonOwnServerTitle"] : L["CompanyServiceTitle"];

    /// <summary>«Микрофон Replio для звонков» in «Речь»: while the prompter is there, and while the bridge is on anyway.</summary>
    public bool ShowMicBridgeCard => HasMicBridge && (IsPrompterAvailable || MicBridgeEnabled);

    /// <summary>The cloud would be used where the computer or the own server was: the user is asked first.</summary>
    public bool IsCloudConfirmPending => !IsDeveloperMode && (_settings.CloudSpeechConfirmPending || _settings.CloudAiConfirmPending);

    public string CloudConfirmText => _settings.CloudSpeechConfirmPending ? L["AddonLocalEndedQuestion"] : L["AddonOwnServerEndedQuestion"];

    private bool IsAddonHintHidden(string key)
    {
        string kind = key.StartsWith("local", StringComparison.Ordinal) ? "local" : "prompter";
        return _settings.AddonHintsDismissed.Contains(kind) ||
               (_settings.AddonHintSnoozedUntil.TryGetValue(key, out DateTime until) && DateTime.Now < until);
    }

    private void OnAddonsChanged()
    {
        foreach (string name in new[]
        {
            nameof(IsPrompterAllowed), nameof(IsPrompterAvailable), nameof(ShowPrompterAddonHint), nameof(ShowLocalAddonHint),
            nameof(IsLocalAddon), nameof(IsSpeechOnComputer), nameof(LocalSpeechTitle), nameof(CompanyServiceTitleText),
            nameof(ShowMicBridgeCard), nameof(IsCloudConfirmPending), nameof(CloudConfirmText)
        })
        {
            OnPropertyChanged(name);
        }

        if (Prompter == null)
        {
            // The account is read before the prompter exists; InitializeAddons repeats this.
            return;
        }

        Prompter.IsAvailable = IsPrompterAvailable;
        UpdatePrompterArming();
    }

    // ---------- the account changes ----------

    /// <summary>
    /// A fresh account during a recording that would take something away from it (the prompter, speech on this computer,
    /// the own server, or the other way round for the last two): held back until the recording ends.
    /// </summary>
    private bool HoldBackDuringRecording(ReplioAccountInfo account)
    {
        if (!IsCapturing || _account == null || IsDeveloperMode)
        {
            return false;
        }

        bool losesPrompter = _account.Addons.Prompter && account.Addons.Known && !account.Addons.Prompter;
        bool speechMoves = _account.LocalStt != account.LocalStt;
        bool serverMoves = _account.CustomProviders != account.CustomProviders;
        if (!losesPrompter && !speechMoves && !serverMoves)
        {
            return false;
        }

        _deferredAccount = account;
        AppendLog("[addons] The plan changed during the recording: applied when it ends.");
        return true;
    }

    /// <summary>After the account is applied: what ended since the last one.</summary>
    private void TrackAddonTransitions(ReplioAccountInfo account)
    {
        if (IsDeveloperMode)
        {
            return;
        }

        if (account.Addons.Known)
        {
            bool prompter = account.Addons.Prompter;
            if (_settings.PrompterWasAllowed == true && !prompter && !IsPrivatePlan && PrompterOnThisPlatform)
            {
                // Shown once on the floating bar, at the next recording.
                _settings.PrompterEndedNoticePending = true;
                AppendLog("[addons] The prompter ended.");
            }
            else if (prompter)
            {
                _settings.PrompterEndedNoticePending = false;
            }

            _settings.PrompterWasAllowed = prompter;
        }

        if (_settings.SpeechWasLocal == true && !account.LocalStt)
        {
            _settings.CloudSpeechConfirmPending = true;
            AppendLog("[addons] Speech on this computer ended: Replio asks before using its servers.");
        }
        else if (account.LocalStt)
        {
            _settings.CloudSpeechConfirmPending = false;
        }

        _settings.SpeechWasLocal = account.LocalStt;
        if (_settings.AiWasOwnServer == true && !account.CustomProviders)
        {
            _settings.CloudAiConfirmPending = true;
            AppendLog("[addons] The own AI server ended: Replio asks before using its servers.");
        }
        else if (account.CustomProviders)
        {
            _settings.CloudAiConfirmPending = false;
        }

        _settings.AiWasOwnServer = account.CustomProviders;
        PersistSettingsQuietly();
    }

    // ---------- recordings ----------

    /// <summary>Called by OnPrompterRecordingChanged.</summary>
    private void OnAddonsRecordingChanged(bool running)
    {
        if (running)
        {
            _prompterRefusedThisRecording = false;
            _foreignSpeechSince = null;
            _foreignLines = 0;
            _russianLinesInRow = 0;
            _languageHintShown = false;
            Prompter.ClearBarNotice();
            OnAddonsChanged();
            ShowPendingPrompterEndedNotice();
            return;
        }

        _prompterRefusedThisRecording = false;
        if (_deferredAccount is { } held)
        {
            _deferredAccount = null;
            ApplyAccount(held);
        }

        OnAddonsChanged();
    }

    /// <summary>«Суфлёр отключён…» once, on the bar of the first recording after the prompter ended.</summary>
    private void ShowPendingPrompterEndedNotice()
    {
        if (PrompterHidden || !_settings.PrompterEndedNoticePending || IsPrompterAllowed || IsPrivatePlan)
        {
            return;
        }

        _settings.PrompterEndedNoticePending = false;
        PersistSettingsQuietly();
        Prompter.ShowBarNotice(L[IsMicBridgeFeedingCall ? "AddonPrompterEndedBridge" : "AddonPrompterEnded"], L["AddonExtend"], () => OpenUrl(AddonsUrl), null);
    }

    /// <summary>
    /// The server refused a prompter request (403 feature_not_in_plan: no add-on, the trial is over): its words on the bar,
    /// the prompter is gone for the rest of the recording, the account is read again.
    /// </summary>
    private void OnPrompterRefused(string message)
    {
        if (_prompterRefusedThisRecording)
        {
            return;
        }

        _prompterRefusedThisRecording = true;
        AppendLog("[prompter] Refused by the server: " + message);
        OnAddonsChanged();
        _settings.PrompterEndedNoticePending = false;
        Prompter.ShowBarNotice(message, Addons.TeamMember ? string.Empty : L["AddonExtend"], () => OpenUrl(AddonsUrl), null);
        _ = RefreshAccountAsync();
    }

    private static bool IsPrompterRefusal(Exception ex) =>
        ex is ReplioApiException { Status: 403, Code: "feature_not_in_plan" };

    /// <summary>
    /// Called for every saved line: the other side has spoken another language for about two minutes and the plan has no
    /// prompter — one quiet line on the bar per recording. The language is the one recognition locked onto (no requests).
    /// </summary>
    private void TrackPartnerLanguageForHint(SessionTranscriptItem item)
    {
        if (_languageHintShown || !IsCapturing || item.Source != SessionSource.System || item.IsScreenshot ||
            !PrompterOnThisPlatform || IsPrompterAllowed || !CanOfferAddons || IsAddonHintHidden("prompter-bar"))
        {
            return;
        }

        if (PrompterLanguages.LooksRussian(item.Text))
        {
            if (++_russianLinesInRow >= 3)
            {
                _foreignSpeechSince = null;
                _foreignLines = 0;
            }

            return;
        }

        _russianLinesInRow = 0;
        _foreignSpeechSince ??= DateTime.UtcNow;
        _foreignLines++;
        if (DateTime.UtcNow - _foreignSpeechSince.Value < ForeignSpeechBeforeHint || _foreignLines < ForeignLinesBeforeHint)
        {
            return;
        }

        _languageHintShown = true;
        string code = _systemSpeechLanguage.Length > 0 && _systemSpeechLanguage != "ru" ? _systemSpeechLanguage : string.Empty;
        Prompter.ShowBarNotice(
            string.Format(L["AddonPrompterLanguageHint"], LanguageAdverb(code)),
            L["AddonMore"],
            () => OpenAddonCard("prompter"),
            () => SnoozeAddonHint("prompter-bar"));
        AppendLog("[addons] The other side speaks " + (code.Length > 0 ? code : "another language") + ": the prompter is mentioned on the bar.");
    }

    /// <summary>«по-английски», «по-немецки»…; «не по-русски» when the language is not known.</summary>
    private string LanguageAdverb(string code)
    {
        if (code.Length > 0)
        {
            string key = "LangAdverb_" + code;
            string text = L[key];
            if (!string.IsNullOrWhiteSpace(text) && text != key)
            {
                return text;
            }
        }

        return L["LangAdverbOther"];
    }

    // ---------- hints and the card ----------

    private void OpenAddonCard(string kind)
    {
        AddonCard.Open(kind, kind == "prompter" && Addons.TrialAvailable, Addons.TeamMember);
        RestoreMainWindowRequested?.Invoke();
    }

    /// <summary>«×»: the hint is hidden for 14 days.</summary>
    private void SnoozeAddonHint(string key)
    {
        if (key.Length == 0)
        {
            return;
        }

        _settings.AddonHintSnoozedUntil[key] = DateTime.Now + AddonHintSnooze;
        PersistSettingsQuietly();
        OnAddonsChanged();
    }

    /// <summary>«Больше не показывать».</summary>
    private void DismissAddonHint(string kind)
    {
        if (!_settings.AddonHintsDismissed.Contains(kind))
        {
            _settings.AddonHintsDismissed.Add(kind);
            PersistSettingsQuietly();
        }

        if (kind == "prompter")
        {
            Prompter.ClearBarNotice();
        }

        OnAddonsChanged();
    }

    /// <summary>«Попробовать 30 минут»: an empty string when it started, otherwise the server's words.</summary>
    private async Task<string> StartPrompterTrialAsync()
    {
        if (!IsSignedIn)
        {
            return L["AccountSignInRequired"];
        }

        string key = _replioKey;
        string deviceId = _settings.ReplioDeviceId;
        PrompterTrialResult result = await Task.Run(() => ReplioAddonCalls.StartPrompterTrialAsync(key, deviceId, CancellationToken.None));
        if (result.Error.Length > 0)
        {
            AppendLog("[addons] Prompter trial refused: " + result.Error);
            return result.Error;
        }

        if (result.Account != null)
        {
            ApplyAccount(result.Account);
        }
        else
        {
            await RefreshAccountAsync();
        }

        AppendLog("[addons] Prompter trial started.");
        Prompter.ClearBarNotice();
        ShowFeedback(L["AddonTrialStarted"]);
        return string.Empty;
    }

    // ---------- the cloud instead of this computer ----------

    /// <summary>«Записывать через Replio»: the user agreed that speech (and hints) go through Replio from now on.</summary>
    private void ConfirmCloudProcessing()
    {
        _settings.CloudSpeechConfirmPending = false;
        _settings.CloudAiConfirmPending = false;
        PersistSettingsQuietly();
        AppendLog("[addons] Speech and hints through Replio confirmed.");
        OnAddonsChanged();
    }

    /// <summary>
    /// Before a recording: «Дополнение «Локально» закончилось…» with «Продлить» and «Записывать через Replio». Without an
    /// answer nothing is recorded, so no sound goes to the internet.
    /// </summary>
    private bool ConfirmCloudBeforeRecording()
    {
        if (!IsCloudConfirmPending)
        {
            return true;
        }

        int answer = ChoiceRequested?.Invoke(L["AddonLocalEndedTitle"], CloudConfirmText, L["AddonExtend"], L["AddonUseReplio"]) ?? 0;
        if (answer == 2)
        {
            ConfirmCloudProcessing();
            return true;
        }

        if (answer == 1)
        {
            OpenUrl(AddonsUrl);
        }

        AppendLog("[addons] Recording not started: waiting for the answer about Replio's servers.");
        return false;
    }

    // ---------- «Микрофон Replio для звонков» ----------

    /// <summary>Windows: the step to reopen the set-up on (it waits for VB-CABLE across a restart); 0 = none.</summary>
    public int MicSetupStep
    {
        get => HasMicBridge ? _settings.MicSetupStep : 0;
        set
        {
            if (_settings.MicSetupStep == value)
            {
                return;
            }

            _settings.MicSetupStep = value;
            PersistSettingsQuietly();
        }
    }

    /// <summary>The first press of «Суфлёр» on a computer without VB-CABLE opens the set-up (once).</summary>
    private async Task OfferMicSetupAsync()
    {
        if (!HasMicBridge || _settings.MicSetupOffered || _replioCableSeen)
        {
            return;
        }

        try
        {
            IReadOnlyList<AudioDeviceInfo> devices = await AudioDeviceCatalog.ListAsync(CaptureWorkingDirectory());
            if (devices.Count == 0 || devices.Any(d => MicBridgeService.IsReplioCable(d.Name)))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            AppendLog("[bridge] Devices not listed: " + ex.Message);
            return;
        }

        _settings.MicSetupOffered = true;
        PersistSettingsQuietly();
        MicSetupRequested?.Invoke();
    }

    /// <summary>The set-up saw VB-CABLE installed: «Микрофон Replio» turns on by itself.</summary>
    public void OnMicSetupCableInstalled()
    {
        OnReplioCableSeen(true);
        if (!MicBridgeEnabled)
        {
            MicBridgeEnabled = true;
        }
    }

    private bool _micTestActive;

    /// <summary>
    /// The set-up's check: the prompter key closes the bridge's gate while held, without a recording, so the user sees the
    /// call's level drop. Off again when the check ends.
    /// </summary>
    public void SetMicTest(bool on)
    {
        if (_micTestActive == on)
        {
            return;
        }

        _micTestActive = on;
        if (!on)
        {
            _micBridge.SetGate(false);
        }

        UpdatePrompterArming();
    }

    /// <summary>The key during the check: the gate only (no recognition, no translation).</summary>
    private bool HandleMicTestInput(PrompterInput input)
    {
        if (!_micTestActive || IsCapturing)
        {
            return false;
        }

        if (input == PrompterInput.Press)
        {
            _micBridge.SetGate(true);
        }
        else if (input is PrompterInput.Release or PrompterInput.Cancel)
        {
            _micBridge.SetGate(false);
        }

        return true;
    }

    /// <summary>Whether the gate is closed now (the set-up shows «вторая почти замирает»).</summary>
    public bool IsMicGateClosed => _micBridge.IsGateClosed;

    /// <summary>Where DesktopCapture is found (the set-up lists devices and meters levels with it).</summary>
    public string CaptureDirectoryForTools => CaptureWorkingDirectory();

    /// <summary>The microphone chosen in «Речь» (empty = as in the system), for the set-up's check.</summary>
    public string MicDeviceIdForTools => _settings.MicDeviceId ?? string.Empty;
}
