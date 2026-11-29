using System.Text.Json.Serialization;

namespace ReplioDesktop.Services;

public class AppSettings
{
    public const string GeneralModeName = "General";
    public const string DefaultModeName = "Default";
    public const int CurrentSettingsVersion = 2;

    public const string PolzaPresetName = "Polza.ai";
    public const string PolzaBaseUrl = "https://polza.ai/api/v1";
    public const string PolzaFastModel = "google/gemini-3.8-flash";
    public const string PolzaAnalysisModel = "anthropic/claude-sonnet-5.5";
    public const string PolzaSttModel = "openai/gpt-4o-mini-transcribe";

    public const string SttProviderLocal = "local";
    public const string SttProviderApi = "api";

    public int SettingsVersion { get; set; }

    public string UiLanguage { get; set; } = "ru";
    public string ThemeMode { get; set; } = "dark";
    /// <summary>Speech language: «auto» (detected per source, then locked) or a code such as «ru», «en».</summary>
    public string CaptureLanguage { get; set; } = "auto";
    public string OutputLanguage { get; set; } = "ru";
    public string MicParticipantName { get; set; } = "Я";
    public string SystemParticipantName { get; set; } = "Собеседник";
    public int ChunkSeconds { get; set; } = 5;
    public int MaxChunkSeconds { get; set; } = 10;
    public int TranscriptBufferLimit { get; set; } = 300;
    public string ToggleOverlayHotkey { get; set; } = "Ctrl+/";
    public string ToggleCaptureHotkey { get; set; } = "Ctrl+Shift+/";
    // Until 1.1.5 «Что сказать» was Ctrl+Enter and the snapshot Ctrl+Shift+S: «Send» in mail and chats and «Save as»
    // everywhere on Windows. Settings saved earlier keep them until the person agrees to switch (HotkeyUpgradeOffered).
    public string AskHotkey { get; set; } = "Ctrl+Shift+Enter";
    public string ClearChatHotkey { get; set; } = "Ctrl+R";
    public string MoveLeftHotkey { get; set; } = "Alt+Left";
    public string MoveRightHotkey { get; set; } = "Alt+Right";
    public string MoveUpHotkey { get; set; } = "Alt+Up";
    public string MoveDownHotkey { get; set; } = "Alt+Down";
    public string ScrollUpHotkey { get; set; } = "Ctrl+Shift+Up";
    public string ScrollDownHotkey { get; set; } = "Ctrl+Shift+Down";
    public string SnapshotHotkey { get; set; } = "Ctrl+Shift+F";
    /// <summary>«Важно» (28.11.2026): marks the moment of the meeting for the summary. B as in bookmark; not taken by Teams or Zoom.</summary>
    public string MarkHotkey { get; set; } = "Ctrl+Shift+B";
    /// <summary>The one-time offer to move off Ctrl+Enter / Ctrl+Shift+S was shown (or was not needed).</summary>
    public bool HotkeyUpgradeOffered { get; set; }
    public bool SmartModeEnabled { get; set; }
    public string ApiPresetName { get; set; } = PolzaPresetName;
    public string ApiProvider { get; set; } = PolzaPresetName;
    public string ApiKeyHeaderName { get; set; } = "Authorization";
    public string ApiKeyPrefix { get; set; } = "Bearer";
    public string ChatCompletionsPath { get; set; } = "/chat/completions";
    // Property names are kept for compatibility with existing settings.json files.
    public string OpenAiModel { get; set; } = PolzaFastModel;
    public string AnalysisModel { get; set; } = PolzaAnalysisModel;
    public string OpenAiBaseUrl { get; set; } = PolzaBaseUrl;
    public string OpenAiApiKey { get; set; } = string.Empty;
    public bool ShowInScreenShare { get; set; }
    public bool ShowInTaskbar { get; set; } = true;
    public bool InvisibilityModeEnabled { get; set; } = true;
    public bool AutoLaunchEnabled { get; set; }
    public bool PermissionsConfirmed { get; set; }
    /// <summary>First start finished: signed in once (and offered the sound check). See MainViewModel.Welcome.</summary>
    public bool WelcomeDone { get; set; }
    /// <summary>The version whose «Что нового» was opened and closed: the header button hides until the next version.</summary>
    public string WhatsNewSeenVersion { get; set; } = string.Empty;
    public bool CaptureScreenContextEnabled { get; set; } = true;
    public string SelectedMonitor { get; set; } = "Primary";
    public string GeneralRealtimePrompt { get; set; } = string.Empty;
    public string GeneralNotesTemplate { get; set; } = string.Empty;
    public string GeneralReferenceFile { get; set; } = string.Empty;
    public string DefaultRealtimePrompt { get; set; } = string.Empty;
    public string DefaultNotesTemplate { get; set; } = string.Empty;
    public string DefaultReferenceFile { get; set; } = string.Empty;
    public string SelectedModeName { get; set; } = GeneralModeName;
    // The fields above belong to the former «Режимы»: kept so nothing the user wrote is lost, no longer used.
    /// <summary>
    /// «Встречи без темы» (Settings): a MeetingPresets id; null until the old modes are carried over at first start.
    /// </summary>
    public string? MeetingPreset { get; set; }
    public string MeetingGuidance { get; set; } = string.Empty;
    public string SummaryFormat { get; set; } = string.Empty;
    /// <summary>When the format above last changed (summaries of meetings without an own topic format made before are out of date).</summary>
    public DateTime? SummaryFormatUpdatedAt { get; set; }
    // Automatic screenshots every 2 s are off for new installs (audit 2026-11-27, №8): a person should choose to send
    // their screen to the AI. Manual snapshots (📷 or the key) work as before; saved settings keep their value.
    public bool VideoContextEnabled { get; set; }
    public int VideoContextIntervalMs { get; set; } = 2000;
    public int VisualContextMaxFrames { get; set; } = 24;
    public int VisualContextMaxImagesPerRequest { get; set; } = 3;
    public string? WhisperBinPath { get; set; }
    public string? WhisperModelPath { get; set; }
    /// <summary>Speech model chosen in Settings (file name from SpeechModelCatalog).</summary>
    public string SpeechModelFileName { get; set; } = SpeechModelCatalog.DefaultFileName;
    public string? SttDirectoryPath { get; set; }
    public string SttProvider { get; set; } = SttProviderLocal;
    public string SttApiPresetName { get; set; } = string.Empty;
    public string SttApiBaseUrl { get; set; } = PolzaBaseUrl;
    public string SttApiModel { get; set; } = PolzaSttModel;
    public string SttApiKey { get; set; } = string.Empty;
    public string SttGlossary { get; set; } = string.Empty;

    /// <summary>Settings → «Речь» → «Устройства»: the microphone (Windows endpoint id, macOS UID); empty = as in the system.</summary>
    public string MicDeviceId { get; set; } = string.Empty;

    /// <summary>The output device whose sound is recorded (Windows); empty = as in the system.</summary>
    public string OutputDeviceId { get; set; } = string.Empty;

    /// <summary>
    /// «Суфлёр» on the floating bar: the other side's words translated into Russian, and a phrase said in Russian while
    /// the prompter key is held, translated into the other side's language for the user to read out. Off by default.
    /// </summary>
    public bool PrompterEnabled { get; set; }

    /// <summary>The other side's language for the prompter: «auto» (from what they say) or a code such as «en», «de».</summary>
    public string PrompterLanguage { get; set; } = "auto";

    /// <summary>The key held to say a phrase through the prompter (PrompterKeys): «RightCtrl» by default.</summary>
    public string PrompterKey { get; set; } = "RightCtrl";

    /// <summary>
    /// «Микрофон Replio для звонков» (Windows): while Replio runs, the real microphone goes into VB-CABLE («CABLE Input»)
    /// and the call uses «CABLE Output»; while the prompter key is held the call hears a quiet room tone instead.
    /// </summary>
    public bool MicBridgeEnabled { get; set; }

    // ---------- add-ons «Суфлёр» and «Локально» (MainViewModel.Addons.cs); added 2026-11-27, nothing older changed ----------

    /// <summary>What the last account said about the prompter: a change to «no» shows «Суфлёр отключён» once. Null until known.</summary>
    public bool? PrompterWasAllowed { get; set; }

    /// <summary>«Суфлёр отключён…» waits for the floating bar (the next recording).</summary>
    public bool PrompterEndedNoticePending { get; set; }

    /// <summary>Speech was recognised on this computer by the last account («Локально»); null until known.</summary>
    public bool? SpeechWasLocal { get; set; }

    /// <summary>AI went to the user's own server by the last account; null until known.</summary>
    public bool? AiWasOwnServer { get; set; }

    /// <summary>«Локально» ended: speech is not sent to Replio until the user says so (before a recording or in «Речь»).</summary>
    public bool CloudSpeechConfirmPending { get; set; }

    /// <summary>The own AI server ended: hints and summaries are not sent to Replio until the user says so.</summary>
    public bool CloudAiConfirmPending { get; set; }

    /// <summary>
    /// Автоимпорт: a folder whose new audio and video files become meetings by themselves (a dictaphone's sync folder,
    /// the phone's recordings synced to the computer); empty = none (RecordingWatcher.cs).
    /// </summary>
    public string RecordingsWatchFolder { get; set; } = string.Empty;

    /// <summary>Asks whether to transcribe the recordings of a dictaphone or flash drive when it is connected.</summary>
    public bool OfferDictaphoneRecordings { get; set; } = true;

    /// <summary>«Начать запись?» when Zoom, Телемост, Teams, Telegram or a browser call takes the microphone (computer only).</summary>
    public bool OfferCallRecording { get; set; } = true;

    /// <summary>
    /// Telegram (Settings → Интеграции): the chat (its id on the Replio server) that gets every meeting's summary, 0 for
    /// none; a group can choose its own (SessionTopic.TelegramChat).
    /// </summary>
    public int TelegramAfterMeetingChat { get; set; }

    /// <summary>The chat that gets «Итоги дня» every evening at <see cref="TelegramDayDigestHour"/>, 0 for none.</summary>
    public int TelegramDayDigestChat { get; set; }

    public int TelegramDayDigestHour { get; set; } = 19;

    /// <summary>The day (yyyy-MM-dd) whose summary was last sent in the evening: one a day.</summary>
    public string TelegramDayDigestSentOn { get; set; } = string.Empty;

    /// <summary>
    /// Settings → Интеграции → «Календарь»: private ICS links of the user's calendars (Яндекс, Google). They are read
    /// from this device only and never sent anywhere else (MainViewModel.Calendar.cs).
    /// </summary>
    public List<string> CalendarLinks { get; set; } = [];

    /// <summary>A card five minutes before a calendar meeting with other people or a call link.</summary>
    public bool CalendarRemind { get; set; } = true;

    /// <summary>
    /// Settings → Интеграции → «CRM»: «bitrix24», «amocrm» or empty; the address (the Битрикс24 webhook, the amoCRM
    /// site) and the amoCRM key. Kept only on this device; the app talks to the CRM itself (MainViewModel.Crm.cs).
    /// </summary>
    public string CrmKind { get; set; } = string.Empty;

    public string CrmAddress { get; set; } = string.Empty;

    public string CrmToken { get; set; } = string.Empty;

    /// <summary>How the CRM named the account when it was connected («firm.bitrix24.ru», the amoCRM account).</summary>
    public string CrmAccountName { get; set; } = string.Empty;

    /// <summary>«Звук встреч»: «30d» (the default), «always» or «never» (MeetingAudioFiles).</summary>
    public string MeetingAudioKeep { get; set; } = "30d";

    /// <summary>«Кто говорит»: look for the voices of a meeting with kept sound after it (MainViewModel.Voices.cs).</summary>
    public bool FindVoices { get; set; } = true;

    /// <summary>An add-on hint closed with «×»: hidden until this time (14 days). Keys: «prompter», «local», «prompter-bar».</summary>
    public Dictionary<string, DateTime> AddonHintSnoozedUntil { get; set; } = [];

    /// <summary>«Больше не показывать»: the add-on («prompter», «local») is not offered again.</summary>
    public List<string> AddonHintsDismissed { get; set; } = [];

    /// <summary>
    /// «Микрофон Replio для звонков» set-up (Windows): 0 none; 1 waiting for VB-CABLE (reopened after a restart); 2 the call's
    /// microphone; 3 the check. Cleared when finished or closed with «Не сейчас».
    /// </summary>
    public int MicSetupStep { get; set; }

    /// <summary>The set-up was offered on the first press of «Суфлёр» without VB-CABLE (offered once).</summary>
    public bool MicSetupOffered { get; set; }

    public double SttSilenceThreshold { get; set; } = 0.004;
    public int SttMaxLagSeconds { get; set; } = 60;
    public bool KeepAudioChunks { get; set; }

    /// <summary>
    /// Opens every setting without a Replio account: own providers and keys, local whisper. Not shown in the UI and
    /// never set by the app: only by hand, «"ReplioDeveloperMode": true» in settings.json, for development.
    /// The earlier «DeveloperMode» key (set by the data import of 1.1.0 test builds) is ignored on purpose.
    /// </summary>
    [JsonPropertyName("ReplioDeveloperMode")]
    public bool DeveloperMode { get; set; }

    /// <summary>This installation's id for the Replio gateway (X-Replio-Device), created on first start.</summary>
    public string ReplioDeviceId { get; set; } = string.Empty;

    /// <summary>Last GET /account answer, so the plan is known before the network answers.</summary>
    public string ReplioAccountJson { get; set; } = string.Empty;

    /// <summary>Prepared models chosen on plans with a model choice; empty = the plan's default.</summary>
    public string ReplioFastModel { get; set; } = string.Empty;
    public string ReplioAnalysisModel { get; set; } = string.Empty;
    public string ReplioSttModel { get; set; } = string.Empty;
}
