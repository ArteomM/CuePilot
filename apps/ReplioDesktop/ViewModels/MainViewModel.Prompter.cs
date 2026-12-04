using System.Globalization;
using System.Net.Http;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A row of «Суфлёр (удерживать)»: the key code kept in Settings and its name.</summary>
public sealed record PrompterKeyOption(string Code, string Title)
{
    public override string ToString() => Title;
}

/// <summary>
/// «Суфлёр» and «Микрофон Replio для звонков» (Arteom 2026-11-26: the other side must never see the microphone go off).
/// • The call always uses «CABLE Output»; MicBridgeService feeds it with the real microphone, or with a quiet room tone
///   while the prompter key is held.
/// • The other side's lines are translated into Russian for the floating bar (and saved with the line).
/// • A phrase said in Russian while the key is held is recognised on its own (DesktopCapture «prompter …»), translated
///   into the other side's language and shown large for the user to read out; it is saved once, as a prompter line.
/// The key itself is the platform's business (a low-level hook on Windows): it calls <see cref="HandlePrompterInput"/>
/// on its own thread, and the gate is switched from there without waiting for the UI.
/// </summary>
public partial class MainViewModel
{
    private static readonly string[] PrompterKeyCodes = ["RightCtrl", "RightAlt", "RightShift", "CapsLock", "F7", "F8", "F9", "Pause", "ScrollLock"];

    private readonly MicBridgeService _micBridge = new();
    private PrompterController _prompterController = null!;
    private readonly SemaphoreSlim _prompterTranslations = new(3);
    private bool _prompterArmed;
    private bool _replioCableSeen;
    private string _partnerLanguage = string.Empty;
    private string _systemSpeechLanguage = string.Empty;
    private int _prompterPhraseSerial;
    private IReadOnlyList<PrompterKeyOption> _prompterKeyOptions = [];

    public PrompterViewModel Prompter { get; private set; } = null!;

    /// <summary>The prompter key should be watched now (prompter on and a recording runs); see <see cref="PrompterKeyCode"/>.</summary>
    public bool IsPrompterArmed => _prompterArmed;

    /// <summary>«RightCtrl», «F8»…: the key the platform layer watches.</summary>
    public string PrompterKeyCode => string.IsNullOrWhiteSpace(_settings.PrompterKey) ? "RightCtrl" : _settings.PrompterKey;

    /// <summary>Raised when the key must start or stop being watched, or another key was chosen.</summary>
    public event Action? PrompterHookChanged;

    private void InitializePrompter()
    {
        _prompterController = new PrompterController(
            closed => _micBridge.SetGate(closed),
            verb => _captureOrchestrator.SendCommand("prompter " + verb));
        _prompterController.PhaseChanged += phase => RunOnUi(() => OnPrompterPhase(phase));
        Prompter = new PrompterViewModel(
            L,
            _settings.PrompterEnabled,
            _settings.PrompterLanguage,
            enabled =>
            {
                _settings.PrompterEnabled = enabled;
                PersistSettingsQuietly();
                AppendLog("[prompter] " + (enabled ? "On." : "Off."));
                UpdatePrompterArming();
                if (enabled)
                {
                    // Without VB-CABLE the first press offers «Микрофон Replio для звонков» (Windows, once).
                    _ = OfferMicSetupAsync();
                }
            },
            code =>
            {
                _settings.PrompterLanguage = code;
                PersistSettingsQuietly();
                AppendLog("[prompter] Other side's language: " + code + ".");
            },
            HandlePrompterInput,
            CopyPrompterPhrase);
        Prompter.HoldHint = PrompterHoldHint();
        _captureOrchestrator.PrompterLine += line => RunOnUi(() => OnPrompterLine(line));
        _captureOrchestrator.LogLine += (_, line) =>
        {
            // «[stt-lang][system] en»: what the other side speaks, for «Авто» before any line is translated.
            if (line.StartsWith("[stt-lang][system]", StringComparison.Ordinal))
            {
                string code = line["[stt-lang][system]".Length..].Trim();
                RunOnUi(() => _systemSpeechLanguage = code);
            }
            else if (line.StartsWith("[mic-", StringComparison.Ordinal) || line.StartsWith("[system-", StringComparison.Ordinal))
            {
                RunOnUi(() => OnCaptureDeviceLine(line));
            }
            else if (line.StartsWith("[stt-error]", StringComparison.Ordinal) && line.Contains("too_many_sessions", StringComparison.Ordinal))
            {
                // The Replio server refuses this recording while two others count as running: nothing is transcribed.
                RunOnUi(() =>
                {
                    if (DateTime.UtcNow - _recordingsLimitNoticeAt > TimeSpan.FromMinutes(1))
                    {
                        _recordingsLimitNoticeAt = DateTime.UtcNow;
                        OverlayNoticeRequested?.Invoke(L["RecordingsLimitNotice"]);
                    }
                });
            }
        };
        _micBridge.StateChanged += () => RunOnUi(OnMicBridgeStateChanged);
        _micBridge.LogLine += line => RunOnUi(() => AppendLog(line));
        if (_settings.MicBridgeEnabled && MicBridgeService.IsSupported)
        {
            _micBridge.Start(CaptureWorkingDirectory(), _settings.MicDeviceId ?? string.Empty);
        }
    }

    /// <summary>From the key hook (any thread), the hold button or Space in Replio's windows.</summary>
    public void HandlePrompterInput(PrompterInput input)
    {
        // The set-up's check of «Микрофон Replio» uses the key for the gate only (MainViewModel.Addons.cs).
        if (HandleMicTestInput(input))
        {
            return;
        }

        _prompterController.Handle(input);
    }

    // ---------- speed (measured 2026-11-27 through replio.ru, a 6.7 s phrase) ----------
    // Recognition: «replio-speech-pro» 2.9–5.5 s, «replio-speech» (whisper-turbo) 2.3–2.7 s; any request costs ~2 s,
    // so DesktopCapture recognises pieces at pauses while the key is held and only the tail after the release.
    // Translation: Gemini Flash thinks ~4–5 s unless asked for «low» (then ~2.3 s); Claude Haiku answers in 0.9–1.3 s.

    /// <summary>The fastest speech model the plan offers for the prompter phrase; empty = the live one.</summary>
    private string PrompterSttModel() =>
        IsManagedAi && ReplioSttModels.Any(m => m.Id == "replio-speech") ? "replio-speech" : string.Empty;

    /// <summary>
    /// The translation model: the server's defaults.prompter with the add-on or the trial («replio-fast-haiku» on any plan),
    /// otherwise Claude Haiku when the plan offers it, otherwise the plan's fast model.
    /// </summary>
    private string PrompterModel() =>
        IsManagedAi && _account?.Addons.PrompterModel is { Length: > 0 } model ? model
        : IsManagedAi && ReplioFastModels.Any(m => m.Id == "replio-fast-haiku") ? "replio-fast-haiku"
        : EffectiveFastModel;

    /// <summary>
    /// The AI endpoint for the prompter's translations: through the Replio gateway they carry «X-Replio-Purpose: prompter»
    /// (the add-on or the trial pays for them); only these requests do.
    /// </summary>
    private LlmEndpoint PrompterEndpoint() => EndpointWithPurpose("prompter");

    /// <summary>
    /// The AI endpoint with «X-Replio-Purpose» for the Replio gateway: «prompter» (translations of the prompter),
    /// «record» (a meeting made from a file: its hours count at half, MainViewModel.Import.cs), «light» (group «Сводка»
    /// and graph, «Итоги дня», email: answered by Claude Haiku, AssistModelTier.Light). Other services get the usual endpoint.
    /// </summary>
    private LlmEndpoint EndpointWithPurpose(string purpose)
    {
        LlmEndpoint endpoint = BuildLlmEndpoint();
        if (!IsManagedAi)
        {
            return endpoint;
        }

        return new LlmEndpoint
        {
            BaseUrl = endpoint.BaseUrl,
            ApiKey = endpoint.ApiKey,
            EndpointPath = endpoint.EndpointPath,
            ApiKeyHeaderName = endpoint.ApiKeyHeaderName,
            ApiKeyPrefix = endpoint.ApiKeyPrefix,
            ExtraHeaders = [.. endpoint.ExtraHeaders, ("X-Replio-Purpose", purpose)]
        };
    }

    private DateTime _prompterReleasedAt = DateTime.MinValue;
    private DateTime _recordingsLimitNoticeAt = DateTime.MinValue;
    private string _endedRecordingId = string.Empty;
    private static readonly HttpClient GatewayHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>
    /// The recording stopped and DesktopCapture has exited (no more requests of it): the Replio server is told at once, so
    /// it stops counting it among the running recordings instead of two more minutes («/v1/session/end»; a server
    /// without it answers 404, which changes nothing).
    /// </summary>
    private async Task EndRecordingOnServerAsync(string sessionId)
    {
        if (!IsManagedAi || !IsSignedIn || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            LlmEndpoint endpoint = BuildLlmEndpoint();
            using var request = new HttpRequestMessage(HttpMethod.Post, ReplioApi.BaseUrl + "/session/end");
            OpenAiAssistClient.AddApiKeyHeader(request, endpoint.ApiKey, "Authorization", "Bearer");
            foreach ((string name, string value) in ReplioApi.Headers(_settings.ReplioDeviceId, sessionId))
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            using HttpResponseMessage response = await GatewayHttp.SendAsync(request);
            AppendLog("[account] Recording end sent: " + (int)response.StatusCode + ".");
        }
        catch (Exception ex)
        {
            AppendLog("[account] Recording end not sent: " + ex.Message);
        }
    }

    private void UpdatePrompterArming()
    {
        // Without the prompter in the plan the key is not watched at all; the set-up's check watches it without a recording.
        bool armed = Prompter.IsEnabled && IsPrompterAvailable && IsCapturing;
        _prompterController.IsArmed = armed;
        armed |= _micTestActive;
        if (_prompterArmed == armed)
        {
            return;
        }

        _prompterArmed = armed;
        OnPropertyChanged(nameof(IsPrompterArmed));
        PrompterHookChanged?.Invoke();
    }

    /// <summary>Called by OnRunningStateChanged: a new recording starts with an empty panel; the key is watched only while recording.</summary>
    private void OnPrompterRecordingChanged(bool running)
    {
        if (running)
        {
            Prompter.Reset();
            _partnerLanguage = string.Empty;
            _systemSpeechLanguage = string.Empty;
        }
        else
        {
            _activeMicName = string.Empty;
            _activeOutputName = string.Empty;
            if (_endedRecordingId.Length > 0)
            {
                _ = EndRecordingOnServerAsync(_endedRecordingId);
                _endedRecordingId = string.Empty;
            }
        }

        OnActiveDevicesChanged();
        OnAddonsRecordingChanged(running);
        UpdatePrompterArming();
    }

    private void ShutdownPrompter()
    {
        _prompterController.IsArmed = false;
        _micBridge.Dispose();
    }

    // ---------- the hold ----------

    private void OnPrompterPhase(PrompterPhase phase)
    {
        switch (phase)
        {
            case PrompterPhase.Listening:
                // Without the bridge the call still hears the microphone: the user has to mute it in the call
                // (Windows: «Настроить микрофон Replio» opens the set-up).
                Prompter.HintLinkText = !_micBridge.IsActive && HasMicBridge ? L["MicSetupLink"] : string.Empty;
                Prompter.SetListening(_micBridge.IsActive ? string.Empty : L["PrompterMuteHint"]);
                // The translation request after the release finds the connection open.
                if (TryValidateAssistSettings(out _))
                {
                    _ = _conversationAssistService.WarmUpAsync(BuildLlmEndpoint());
                }

                break;
            case PrompterPhase.Recognizing:
                _prompterReleasedAt = DateTime.UtcNow;
                Prompter.SetTranslating();
                _ = ExpirePrompterPhraseAsync(++_prompterPhraseSerial);
                break;
            case PrompterPhase.Cancelled:
                Prompter.ShowNotice(L["PrompterCancelled"]);
                break;
            default:
                Prompter.ClearStatus();
                break;
        }
    }

    /// <summary>Nothing came back in 20 seconds (recognition stuck): the panel does not say «Перевожу…» forever.</summary>
    private async Task ExpirePrompterPhraseAsync(int serial)
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (serial == _prompterPhraseSerial && Prompter.IsTranslating)
        {
            Prompter.ShowNotice(L["PrompterServerNoAnswer"], sticky: true);
            AppendLog("[prompter] No phrase came back in 20 s.");
        }
    }

    private static readonly System.Text.RegularExpressions.Regex GatewayMessage =
        new(@"""message""\s*:\s*""((?:[^""\\]|\\.)*)""", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// What to tell the user about «[prompter-error] …»: the Replio server's own words when it refused (a limit, too many
    /// recordings at once), «did not answer» for a timeout or a lost connection, otherwise that the phrase was not recognised.
    /// </summary>
    private string DescribePrompterError(string error)
    {
        if (error.Contains("too_many_sessions", StringComparison.Ordinal))
        {
            return L["RecordingsLimitNotice"];
        }

        System.Text.RegularExpressions.Match match = GatewayMessage.Match(error);
        if (match.Success)
        {
            string message;
            try
            {
                message = System.Text.RegularExpressions.Regex.Unescape(match.Groups[1].Value);
            }
            catch (ArgumentException)
            {
                message = match.Groups[1].Value;
            }

            if (error.Contains("feature_not_in_plan", StringComparison.Ordinal))
            {
                // No add-on or the trial is over: the server's words as they are, and the prompter ends for this recording.
                OnPrompterRefused(message.Trim());
                return message.Trim();
            }

            return string.Format(L["PrompterServerRefused"], message.Trim());
        }

        if (error.Contains("no microphone", StringComparison.OrdinalIgnoreCase))
        {
            return L["MicUnavailableNotice"];
        }

        if (error.Contains("Timeout", StringComparison.OrdinalIgnoreCase) || error.Contains("canceled", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("did not answer", StringComparison.OrdinalIgnoreCase) || error.Contains("sending the request", StringComparison.OrdinalIgnoreCase) ||
            error.Contains(" 5", StringComparison.Ordinal) && error.Contains("STT API 5", StringComparison.Ordinal))
        {
            return L["PrompterServerNoAnswer"];
        }

        return L["PrompterFailed"];
    }

    private void OnPrompterLine(string line)
    {
        if (line.StartsWith("[prompter-partial] ", StringComparison.Ordinal))
        {
            // Pieces recognised while the key is still held: the user sees what Replio heard so far.
            Prompter.ShowRecognized(TranscriptTextPipeline.CleanRecognizedText(line["[prompter-partial] ".Length..]));
            return;
        }

        if (line.StartsWith("[prompter-timing]", StringComparison.Ordinal))
        {
            AppendLog("[prompter] Recognition: " + line["[prompter-timing]".Length..].Trim());
            return;
        }

        if (line.StartsWith("[prompter-empty]", StringComparison.Ordinal))
        {
            _prompterPhraseSerial++;
            Prompter.ShowNotice(L["PrompterNotHeard"], sticky: true);
            return;
        }

        if (line.StartsWith("[prompter-error]", StringComparison.Ordinal))
        {
            _prompterPhraseSerial++;
            Prompter.ShowNotice(DescribePrompterError(line["[prompter-error]".Length..]), sticky: true);
            return;
        }

        if (line.StartsWith("[prompter] ", StringComparison.Ordinal))
        {
            string russian = TranscriptTextPipeline.CleanRecognizedText(line["[prompter] ".Length..]);
            _prompterPhraseSerial++;
            if (russian.Length == 0)
            {
                Prompter.ShowNotice(L["PrompterNotHeard"]);
                return;
            }

            _ = TranslatePrompterPhraseAsync(russian);
        }
    }

    /// <summary>The Russian phrase into the other side's language: shown large, then saved once as a prompter line.</summary>
    private async Task TranslatePrompterPhraseAsync(string russian)
    {
        string sessionId = _currentSessionId;
        SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
        string code = PartnerLanguageCode();
        if (code == "ru")
        {
            // A Russian-speaking call needs no translation; the prompter falls back to English.
            code = "en";
        }

        string translation = string.Empty;
        if (!TryValidateAssistSettings(out string settingsError))
        {
            Prompter.ShowNotice(settingsError);
        }
        else
        {
            // The Russian text is on screen at once; its translation follows.
            Prompter.SetTranslating();
            Prompter.ShowRecognized(russian);
            double recognizedAfter = (DateTime.UtcNow - _prompterReleasedAt).TotalMilliseconds;
            string model = PrompterModel();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                LlmEndpoint endpoint = PrompterEndpoint();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                AssistResult result = await _conversationAssistService.TranslatePhraseAsync(
                    russian,
                    PrompterLanguages.EnglishName(code),
                    PrompterGlossary(session),
                    PrompterConversation(session, 6),
                    model,
                    endpoint,
                    timeout.Token);
                RecordPrompterUsage(sessionId, result.Usage);
                translation = result.Text.Trim();
            }
            catch (Exception ex) when (IsPrompterRefusal(ex))
            {
                OnPrompterRefused(ex.Message);
                SavePrompterPhrase(sessionId, russian, string.Empty, code);
                return;
            }
            catch (Exception ex)
            {
                AppendLog("[prompter] Phrase translation failed: " + ex.Message);
            }

            AppendLog(string.Format(CultureInfo.InvariantCulture,
                "[prompter] Phrase: {0} chars, text {1:0} ms after the release, translation {2} ms ({3}), on screen {4:0} ms after the release.",
                russian.Length, recognizedAfter, clock.ElapsedMilliseconds, model, (DateTime.UtcNow - _prompterReleasedAt).TotalMilliseconds));

            if (translation.Length > 0)
            {
                Prompter.ShowPhrase(translation, russian, code);
            }
            else
            {
                Prompter.ShowNotice(L["PrompterFailed"]);
            }
        }

        SavePrompterPhrase(sessionId, russian, translation, code);
    }

    private void SavePrompterPhrase(string sessionId, string russian, string translation, string code)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        string speaker = ResolveSpeakerName(TranscriptSource.Mic);
        var item = new SessionTranscriptItem
        {
            Timestamp = DateTime.Now,
            Source = SessionSource.Mic,
            SpeakerName = speaker,
            RawText = russian,
            Text = russian,
            FormattedText = TranscriptTextPipeline.BuildFormattedLine(TranscriptSource.Mic, russian),
            SummaryReadyText = TranscriptTextPipeline.BuildSummaryReadyText(speaker, russian),
            Language = "ru",
            Translation = translation.Length > 0 ? translation : null,
            TranslationLanguage = translation.Length > 0 ? code : null,
            Prompter = true
        };
        if (_sessionLifecycleService.AddTranscriptLine(sessionId, item) != null && SelectedSession?.Id == sessionId)
        {
            AddLineToTranscriptView(item);
        }
    }

    private void CopyPrompterPhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            SetClipboardText(text);
            Prompter.ShowNotice(L["CopiedFeedback"]);
        }
        catch (Exception ex)
        {
            AppendLog("[prompter] Copy failed: " + ex.Message);
        }
    }

    // ---------- the other side's lines ----------

    /// <summary>Called by OnTranscriptReceived for every saved line: the other side's lines get a Russian translation.</summary>
    private void OnTranscriptLineForPrompter(SessionTranscriptItem item)
    {
        if (!Prompter.IsEnabled || !IsPrompterAvailable || !IsCapturing || item.Source != SessionSource.System || item.IsScreenshot)
        {
            return;
        }

        string sessionId = _currentSessionId;
        PrompterSubtitle subtitle = Prompter.AddSubtitle(item.Text);
        if (PrompterLanguages.LooksRussian(item.Text))
        {
            // Russian needs no translation and costs no request.
            _partnerLanguage = "ru";
            subtitle.SetOriginalOnly();
            _sessionLifecycleService.UpdateTranscriptLine(sessionId, item, line => line.Language = "ru");
            return;
        }

        _ = TranslateIncomingAsync(sessionId, item, subtitle);
    }

    private async Task TranslateIncomingAsync(string sessionId, SessionTranscriptItem item, PrompterSubtitle subtitle)
    {
        if (!TryValidateAssistSettings(out _))
        {
            subtitle.SetOriginalOnly();
            return;
        }

        SessionSummary? session = _sessionLifecycleService.GetById(sessionId);
        // Built here, on the UI thread: the endpoint reads the settings and the account.
        LlmEndpoint endpoint = PrompterEndpoint();
        string expected = Prompter.LanguageCode != PrompterLanguages.Auto ? PrompterLanguages.EnglishName(Prompter.LanguageCode)
            : _partnerLanguage.Length > 0 && _partnerLanguage != "ru" ? PrompterLanguages.EnglishName(_partnerLanguage)
            : string.Empty;
        List<string> previous = session?.Transcript
            .TakeWhile(line => !ReferenceEquals(line, item))
            .Where(line => line.Source == SessionSource.System && !line.IsScreenshot)
            .TakeLast(2)
            .Select(line => line.Text)
            .ToList() ?? [];
        string glossary = PrompterGlossary(session);

        await _prompterTranslations.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string model = PrompterModel();
            PrompterTranslation result = await _conversationAssistService.TranslateToRussianAsync(item.Text, expected, glossary, previous, model, endpoint, timeout.Token);
            AppendLog($"[prompter] Line translated in {clock.ElapsedMilliseconds} ms ({model}), {item.Text.Length} chars.");
            RecordPrompterUsage(sessionId, result.Usage);
            if (result.Language.Length > 0)
            {
                _partnerLanguage = result.Language;
            }

            bool russian = result.Language == "ru" || result.Russian.Length == 0;
            if (russian)
            {
                subtitle.SetOriginalOnly();
            }
            else
            {
                subtitle.SetTranslation(result.Russian);
            }

            bool saved = _sessionLifecycleService.UpdateTranscriptLine(sessionId, item, line =>
            {
                line.Language = result.Language.Length > 0 ? result.Language : null;
                line.Translation = russian ? null : result.Russian;
                line.TranslationLanguage = russian ? null : "ru";
            });
            if (saved && !russian)
            {
                RefreshTranscriptLine(item);
            }
        }
        catch (Exception ex)
        {
            subtitle.SetOriginalOnly();
            AppendLog("[prompter] Line translation failed: " + ex.Message);
            if (IsPrompterRefusal(ex))
            {
                RunOnUi(() => OnPrompterRefused(ex.Message));
            }
        }
        finally
        {
            _prompterTranslations.Release();
        }
    }

    /// <summary>The open transcript shows the translation under the line as soon as it arrives.</summary>
    private void RefreshTranscriptLine(SessionTranscriptItem item)
    {
        int index = SelectedSessionTranscript.IndexOf(item);
        if (index >= 0)
        {
            SelectedSessionTranscript[index] = item;
        }
    }

    // ---------- context ----------

    /// <summary>The chosen language, else the one the other side was last heard in, else what recognition locked on, else English.</summary>
    private string PartnerLanguageCode()
    {
        if (Prompter.LanguageCode != PrompterLanguages.Auto)
        {
            return Prompter.LanguageCode;
        }

        if (_partnerLanguage.Length > 0)
        {
            return _partnerLanguage;
        }

        return _systemSpeechLanguage.Length > 0 ? _systemSpeechLanguage : "en";
    }

    /// <summary>«Что сказать» during a recording with the prompter on: in the other side's language (empty = Russian).</summary>
    private string PrompterReplyLanguage()
    {
        if (Prompter == null || !Prompter.IsEnabled || !IsPrompterAvailable || !IsCapturing)
        {
            return string.Empty;
        }

        string code = PartnerLanguageCode();
        return code == "ru" ? string.Empty : PrompterLanguages.EnglishName(code);
    }

    /// <summary>«Имена и термины» of the meeting's group and of Settings: kept as written in every translation.</summary>
    private string PrompterGlossary(SessionSummary? session)
    {
        SessionTopic? topic = session == null || string.IsNullOrWhiteSpace(session.TopicId)
            ? null
            : _topics.FirstOrDefault(t => t.Id == session.TopicId);
        return SttGlossaryFor(topic);
    }

    /// <summary>The last lines of the meeting, «Name: text», for the phrase translation.</summary>
    private static string PrompterConversation(SessionSummary? session, int lines)
    {
        if (session == null)
        {
            return string.Empty;
        }

        IEnumerable<string> recent = session.Transcript
            .Where(line => !line.IsMarker && !string.IsNullOrWhiteSpace(line.Text))
            .TakeLast(lines)
            .Select(line => (string.IsNullOrWhiteSpace(line.SpeakerName) ? line.Source.ToString() : line.SpeakerName.Trim()) + ": " +
                (line.IsPrompter && line.HasTranslation ? line.Translation : line.Text));
        return string.Join("\n", recent);
    }

    private void RecordPrompterUsage(string sessionId, AssistTokenUsage? usage)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        _sessionLifecycleService.UpdateAssistUsage(sessionId, L["PrompterUsageAction"], 0, usage);
    }

    // ---------- Settings: the key ----------

    public IReadOnlyList<PrompterKeyOption> PrompterKeyOptions
    {
        get
        {
            if (_prompterKeyOptions.Count == 0)
            {
                _prompterKeyOptions = PrompterKeyCodes.Select(code => new PrompterKeyOption(code, PrompterKeyTitle(code))).ToList();
            }

            return _prompterKeyOptions;
        }
    }

    public PrompterKeyOption? SelectedPrompterKey
    {
        get => PrompterKeyOptions.FirstOrDefault(o => o.Code == PrompterKeyCode) ?? PrompterKeyOptions[0];
        set
        {
            if (value == null || value.Code == PrompterKeyCode)
            {
                return;
            }

            _settings.PrompterKey = value.Code;
            PersistSettingsQuietly();
            OnPropertyChanged();
            Prompter.HoldHint = PrompterHoldHint();
            AppendLog("[prompter] Key: " + value.Code + ".");
            PrompterHookChanged?.Invoke();
        }
    }

    private string PrompterKeyTitle(string code)
    {
        string title = L["PrompterKey_" + code];
        return string.IsNullOrWhiteSpace(title) || title == "PrompterKey_" + code ? code : title;
    }

    private string PrompterHoldHint() => string.Format(L["PrompterHoldKeyHint"], PrompterKeyTitle(PrompterKeyCode));

    private void OnPrompterLocalized()
    {
        _prompterKeyOptions = [];
        OnPropertyChanged(nameof(PrompterKeyOptions));
        OnPropertyChanged(nameof(SelectedPrompterKey));
        Prompter.HoldHint = PrompterHoldHint();
        OnMicBridgeStateChanged();
    }

    // ---------- Settings: «Микрофон Replio для звонков» ----------

    public bool HasMicBridge => MicBridgeService.IsSupported;

    public bool MicBridgeEnabled
    {
        get => _settings.MicBridgeEnabled;
        set
        {
            if (_settings.MicBridgeEnabled == value)
            {
                return;
            }

            // Saved at once: it is an action (the call's microphone), not a field waiting for «Сохранить».
            _settings.MicBridgeEnabled = value;
            PersistSettingsQuietly();
            OnPropertyChanged();
            AppendLog("[bridge] " + (value ? "Turned on." : "Turned off."));
            if (value)
            {
                _micBridge.Start(CaptureWorkingDirectory(), _settings.MicDeviceId ?? string.Empty);
            }
            else
            {
                _micBridge.Stop();
            }

            OnMicBridgeStateChanged();
        }
    }

    /// <summary>What the bridge is doing, in one or two sentences under the switch.</summary>
    public string MicBridgeStatusText => _micBridge.State switch
    {
        MicBridgeState.Unsupported => L["MicBridgeUnsupported"],
        MicBridgeState.Starting => L["MicBridgeStarting"],
        MicBridgeState.Ready => string.Format(L["MicBridgeReady"], _micBridge.Detail),
        MicBridgeState.CableMissing => L["MicBridgeCableMissing"],
        MicBridgeState.NoMicrophone => L["MicBridgeNoMic"],
        MicBridgeState.Error => string.Format(L["MicBridgeError"], _micBridge.Detail),
        _ => _replioCableSeen || !HasMicBridge ? string.Empty : L["MicBridgeCableMissing"]
    };

    public bool HasMicBridgeStatus => MicBridgeStatusText.Length > 0;

    /// <summary>The status needs the user (no cable, an error): shown in the warning box.</summary>
    public bool IsMicBridgeProblem => _micBridge.State is MicBridgeState.CableMissing or MicBridgeState.Error or MicBridgeState.NoMicrophone ||
        (_micBridge.State == MicBridgeState.Off && HasMicBridgeStatus);

    public bool IsMicBridgeReady => _settings.MicBridgeEnabled && _micBridge.State == MicBridgeState.Ready;

    /// <summary>The call gets its sound from Replio now: quitting Replio leaves «CABLE Output» silent.</summary>
    public bool IsMicBridgeFeedingCall => _settings.MicBridgeEnabled && _micBridge.State is MicBridgeState.Ready or MicBridgeState.NoMicrophone;

    /// <summary>Settings → «Речь» listed the devices: whether VB-CABLE is installed (for the hint while the switch is off).</summary>
    private void OnReplioCableSeen(bool seen)
    {
        if (_replioCableSeen == seen)
        {
            return;
        }

        _replioCableSeen = seen;
        OnMicBridgeStateChanged();
    }

    private void OnMicBridgeStateChanged()
    {
        OnPropertyChanged(nameof(MicBridgeStatusText));
        OnPropertyChanged(nameof(HasMicBridgeStatus));
        OnPropertyChanged(nameof(IsMicBridgeProblem));
        OnPropertyChanged(nameof(IsMicBridgeReady));
        OnPropertyChanged(nameof(IsMicBridgeFeedingCall));
        OnPropertyChanged(nameof(ShowMicBridgeCard));
        OnActiveDevicesChanged();
    }
}
