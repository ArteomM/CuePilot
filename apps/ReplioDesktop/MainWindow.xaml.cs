using System.IO;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using Forms = global::System.Windows.Forms;
using ReplioDesktop.Services;
using ReplioDesktop.ViewModels;
using ReplioDesktop.Views;

namespace ReplioDesktop;

public partial class MainWindow : Window
{
    private const int WmHotKey = 0x0312;

    private readonly string _projectRoot;
    private readonly MainViewModel _viewModel;
    private readonly VisualContextCaptureService _visualContextCapture;
    private readonly MiniOverlayWindow _assistOverlayWindow;
    private readonly IndicatorWindow _indicatorWindow;
    private readonly PrompterKeyHook _prompterHook;
    private bool _prompterSpaceHeld;
    private Forms.NotifyIcon? _notifyIcon;
    private bool _allowRealClose;
    private HwndSource? _source;
    private HotkeyManager? _hotkeyManager;
    private string _reportedHotkeyFailures = string.Empty;
    // Clear, move and tab keys: they work only inside Replio's windows (see HotkeyIds.IsGlobal).
    private Dictionary<int, HotkeyGesture> _localHotkeys = [];
    private DateTime _deactivatedAt = DateTime.MinValue;
    private DateTime _auxPressAt = DateTime.MinValue;
    private bool _inFrontAtAuxPress;
    private bool _auxWindowsPositioned;

    public MainWindow()
    {
        string projectRoot = ResolveProjectRoot();
        _projectRoot = projectRoot;
        var settingsService = new JsonSettingsService();
        AppSettings settings = settingsService.Load();

        var localizationService = new LocalizationService();
        localizationService.SetLanguage(settings.UiLanguage);
        ScreenShareProtection.Initialize(settings.ShowInScreenShare);

        var diagnostics = new DiagnosticsViewModel(new EnvironmentDiagnosticsService(projectRoot));
        var captureOrchestrator = new CaptureOrchestratorService();
        _visualContextCapture = new VisualContextCaptureService();

        _assistOverlayWindow = new MiniOverlayWindow(new OverlayPositionStore(), localizationService);
        _indicatorWindow = new IndicatorWindow(localizationService);
        ScreenShareProtection.Track(_assistOverlayWindow);
        ScreenShareProtection.Track(_indicatorWindow);
        _viewModel = new MainViewModel(projectRoot, captureOrchestrator, _visualContextCapture, diagnostics, settingsService, localizationService);
        _assistOverlayWindow.ConfigureActions(
            () =>
            {
                if (FoldIfInFront())
                {
                    return;
                }

                if (_viewModel.OpenActiveSessionCommand.CanExecute(null))
                {
                    _viewModel.OpenActiveSessionCommand.Execute(null);
                }

                RestoreFromTray();
            },
            () =>
            {
                if (_viewModel.SuggestNextQuestionCommand.CanExecute(null))
                {
                    _viewModel.SuggestNextQuestionCommand.Execute(null);
                }
            },
            () =>
            {
                if (_viewModel.SuggestReplyCommand.CanExecute(null))
                {
                    _viewModel.SuggestReplyCommand.Execute(null);
                }
            },
            question =>
            {
                // The overlay has its own input: hand its text to the view model before asking.
                if (!string.IsNullOrWhiteSpace(question))
                {
                    _viewModel.OverlayPrompt = question;
                }

                if (_viewModel.WhatShouldISayCommand.CanExecute(null))
                {
                    _viewModel.WhatShouldISayCommand.Execute(null);
                }
            },
            () =>
            {
                if (_viewModel.FollowUpQuestionCommand.CanExecute(null))
                {
                    _viewModel.FollowUpQuestionCommand.Execute(null);
                }
            },
            () =>
            {
                if (_viewModel.RecapCommand.CanExecute(null))
                {
                    _viewModel.RecapCommand.Execute(null);
                }
            },
            enabled => _viewModel.SmartModeEnabled = enabled);
        _assistOverlayWindow.SetSmartMode(_viewModel.SmartModeEnabled);

        _viewModel.ToggleOverlayRequested += ToggleAssistOverlay;
        _viewModel.ShowOverlayRequested += ShowAssistOverlay;
        _viewModel.HideOverlayRequested += HideAssistOverlay;
        _viewModel.WindowModeRequested += ApplyWindowMode;
        // Back from the personal account in the browser: pick up a new plan without waiting for the timer.
        Activated += (_, _) => _viewModel.RefreshAccountIfStale(120);
        _viewModel.HotkeysChanged += RegisterHotkeys;
        _viewModel.ExitForUpdateRequested += () => Dispatcher.BeginInvoke(new Action(ExitFromTray));
        _viewModel.RestartRequested += () => Dispatcher.BeginInvoke(new Action(RestartApp));
        _viewModel.OverlayCaptureStateChanged += OnOverlayCaptureStateChanged;
        _viewModel.OverlaySuggestionChanged += text => Dispatcher.Invoke(() => _assistOverlayWindow.SetSuggestionPreview(text));
        _viewModel.OverlayQuestionAsked += text => Dispatcher.Invoke(() => _assistOverlayWindow.AddUserQuestion(text));
        _viewModel.OverlayAnswerFailed += () => Dispatcher.Invoke(() => _assistOverlayWindow.HideThinking());
        _viewModel.OverlayStatsChanged += text => Dispatcher.Invoke(() => _assistOverlayWindow.SetStats(text));
        _viewModel.OverlayNoticeRequested += text => Dispatcher.Invoke(() =>
        {
            _assistOverlayWindow.ShowNotice(text);
            if (!_assistOverlayWindow.IsVisible)
            {
                // During a call the overlay is usually hidden: the recording indicator shows the message instead.
                _indicatorWindow.ShowNotice(text);
            }
        });
        _viewModel.SnapshotStageChanged += (stage, number) => Dispatcher.Invoke(() => _indicatorWindow.SetSnapshotStage(stage, number));
        _viewModel.MarkAdded += number => Dispatcher.Invoke(() => _indicatorWindow.ShowMarkAdded(number));
        void ShowLimitOnIndicator() => _indicatorWindow.SetLimit(_viewModel.IsLimitLow, _viewModel.LimitLeftPercent, _viewModel.LimitBarColorOnDark, _viewModel.LimitBarTooltip);
        _viewModel.LimitChanged += () => Dispatcher.Invoke(ShowLimitOnIndicator);
        ShowLimitOnIndicator();
        _assistOverlayWindow.HotkeyHint = _viewModel.ToggleOverlayHotkeyText;
        _viewModel.MainWindowAttentionRequested += FocusMainWindowAfterAsk;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.OverlayPrompt))
            {
                Dispatcher.Invoke(() => _assistOverlayWindow.OverlayPrompt = _viewModel.OverlayPrompt);
            }

            if (e.PropertyName == nameof(MainViewModel.SmartModeEnabled))
            {
                Dispatcher.Invoke(() => _assistOverlayWindow.SetSmartMode(_viewModel.SmartModeEnabled));
            }

            if (e.PropertyName == nameof(MainViewModel.ToggleOverlayHotkeyText))
            {
                Dispatcher.Invoke(() => _assistOverlayWindow.HotkeyHint = _viewModel.ToggleOverlayHotkeyText);
            }

            if (e.PropertyName == nameof(MainViewModel.ShowInScreenShare))
            {
                Dispatcher.Invoke(() => ScreenShareProtection.SetShowInScreenShare(_viewModel.ShowInScreenShare));
            }

            if (e.PropertyName == nameof(MainViewModel.SettingsSection))
            {
                // Each settings section opens from its top.
                Dispatcher.BeginInvoke(() => SettingsScroll.ScrollToTop());
            }
        };
        _viewModel.OverlayMoveRequested += (dx, dy) => Dispatcher.Invoke(() => MoveOverlay(dx, dy));
        _viewModel.WelcomePromptRequested += step => EchoDialog.Choose(
            this, _viewModel.WelcomeTitle(step), _viewModel.WelcomeText(step), _viewModel.WelcomeAccept(step), _viewModel.WelcomeDecline(step)) == 1;
        _viewModel.ConfirmationRequested += ShowConfirmationDialog;
        // Add-ons (MainViewModel.Addons.cs): «Подробнее» brings this window forward with the card; a question with two
        // answers before a recording; «Микрофон Replio для звонков» (the VB-CABLE set-up).
        _viewModel.RestoreMainWindowRequested += () => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
        _viewModel.ChoiceRequested += (title, message, first, second) =>
            Dispatcher.Invoke(() => EchoDialog.Choose(IsVisible ? this : null, title, message, first, second));
        _viewModel.MicSetupRequested += () => Dispatcher.BeginInvoke(new Action(OpenMicSetup));
        _viewModel.NotificationRequested += ShowNotification;
        _viewModel.HelpWindowRequested += () => Views.HelpWindow.ShowFor(this, _viewModel);
        // «Начать запись?»: a card in the corner of the screen when a call app takes the microphone.
        _viewModel.CallPromptRequested += prompt => Dispatcher.BeginInvoke(new Action(() => Views.CallPromptWindow.ShowPrompt(prompt)));
        _viewModel.CallPromptCloseRequested += () => Dispatcher.BeginInvoke(new Action(Views.CallPromptWindow.CloseCurrent));
        InitializeLibraryUi();

        _indicatorWindow.HideRequested += HideAssistOverlay;
        _indicatorWindow.AskRequested += ShowAssistOverlay;
        _indicatorWindow.WhatToSayRequested += () =>
        {
            ShowAssistOverlay();
            _viewModel.HandleHotkey(HotkeyIds.Ask);
        };
        // A press on a floating window takes the focus from this one: remember first whether this window was in front.
        _indicatorWindow.PreviewMouseLeftButtonDown += (_, _) => RememberFrontStateAtAuxPress();
        _assistOverlayWindow.PreviewMouseLeftButtonDown += (_, _) => RememberFrontStateAtAuxPress();
        // «Спросить»/«Скрыть» follows the overlay itself, however it was shown or hidden.
        _assistOverlayWindow.IsVisibleChanged += (_, _) => _indicatorWindow.SetOverlayHidden(!_assistOverlayWindow.IsVisible);
        _indicatorWindow.ToggleCaptureRequested += () =>
        {
            if (_viewModel.ToggleCaptureCommand.CanExecute(null))
            {
                _viewModel.ToggleCaptureCommand.Execute(null);
            }
        };
        // Not through the command: with screenshots off it cannot run and the button would stay silent.
        _indicatorWindow.SnapshotRequested += _viewModel.TakeSnapshot;
        _indicatorWindow.MarkRequested += () => _viewModel.MarkImportant();
        _indicatorWindow.OverlayShown = () => _assistOverlayWindow.IsVisible;
        _indicatorWindow.OpenMainRequested += OpenMainHome;
        // Where the user leaves the bar is kept for the next launch (read and written off the UI thread).
        _indicatorPlacementLoad = Task.Run(_indicatorPositionStore.Load);
        _indicatorWindow.PlacementChanged += _indicatorPositionStore.SaveInBackground;
        // The microphone button of the floating bar: the device lists, a pick is saved and switched during a recording.
        _indicatorWindow.DevicesProvider = async () =>
        {
            (IReadOnlyList<AudioDeviceOption> mics, IReadOnlyList<AudioDeviceOption> outputs) = await _viewModel.GetAudioDevicesForMenuAsync();
            return (mics, outputs, _viewModel.SelectedMicDevice?.Id ?? string.Empty, _viewModel.SelectedOutputDevice?.Id ?? string.Empty);
        };
        _indicatorWindow.DeviceChosen += (microphone, option) => _viewModel.ChooseAudioDevice(microphone, option);
        // «Локально»: the Replio mark's hint says that speech stays on this computer.
        _indicatorWindow.SetSpeechOnComputer(_viewModel.IsSpeechOnComputer);
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsSpeechOnComputer))
            {
                Dispatcher.BeginInvoke(new Action(() => _indicatorWindow.SetSpeechOnComputer(_viewModel.IsSpeechOnComputer)));
            }
        };
        // The Replio mark of the floating bar moves with the sound that is heard.
        _viewModel.LiveLevelChanged += level => Dispatcher.Invoke(() => _indicatorWindow.SetLevel(level));

        // «Суфлёр»: the panel on the floating bar, the held key (a low-level hook while the prompter is on and a recording
        // runs; its events go straight to the prompter on the hook's own thread) and Space inside Replio's own windows.
        _indicatorWindow.AttachPrompter(_viewModel.Prompter);
        // The microphone button's hint names the microphone and the output device in use (a headset just put on).
        _viewModel.ActiveDevicesChanged += () => Dispatcher.BeginInvoke(new Action(() =>
            _indicatorWindow.SetActiveDevices(_viewModel.ActiveMicName, _viewModel.ActiveOutputName)));
        _prompterHook = new PrompterKeyHook(_viewModel.HandlePrompterInput);
        _viewModel.PrompterHookChanged += () => Dispatcher.BeginInvoke(new Action(UpdatePrompterHook));
        AttachPrompterSpace(this);
        AttachPrompterSpace(_indicatorWindow);
        AttachPrompterSpace(_assistOverlayWindow);
        AttachLocalHotkeys(this);
        AttachLocalHotkeys(_indicatorWindow);
        AttachLocalHotkeys(_assistOverlayWindow);

        DataContext = _viewModel;
        // Bindings with StringFormat (dates, minutes, KB/s) follow the UI language instead of en-US.
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(System.Globalization.CultureInfo.CurrentUICulture.IetfLanguageTag);
        InitializeComponent();
        // Needs the named XAML elements (graph view, question box), so it runs after InitializeComponent.
        InitializeTopicWorkspaceUi();
        InitializeTrayIcon();
        Deactivated += (_, _) => _deactivatedAt = DateTime.UtcNow;
        // The set-up waited for VB-CABLE (installed, maybe after a restart): it opens again on that step.
        Loaded += (_, _) =>
        {
            if (_viewModel.MicSetupStep == 1)
            {
                Dispatcher.BeginInvoke(new Action(OpenMicSetup), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            else
            {
                // First start: sign in → sound check; for settings from an older version, the one-time hotkey offer.
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _viewModel.StartWelcomeIfNeeded();
                    OfferHotkeyUpgrade();
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        };
        // Search everything: the results list reopens on focus; Enter opens the first result, Esc closes the list.
        SearchBox.GotKeyboardFocus += (_, _) => _viewModel.ReopenSearchResults();
        SearchBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                _viewModel.OpenFirstSearchResult();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _viewModel.IsSearchPopupOpen = false;
            }
        };
        if (Application.Current != null)
        {
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ScreenShareProtection.Apply(this);
        _source =(HwndSource)PresentationSource.FromVisual(this);
        _source.AddHook(WndProc);
        _hotkeyManager = new HotkeyManager(new WindowInteropHelper(this).Handle);
        RegisterHotkeys();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            _viewModel.HandleHotkey(wParam.ToInt32());
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void RegisterHotkeys()
    {
        if (_hotkeyManager == null)
        {
            return;
        }

        _hotkeyManager.UnregisterAll();

        if (!_viewModel.TryBuildHotkeyMap(out Dictionary<int, HotkeyGesture> hotkeys, out List<string> errors))
        {
            ShowNotification(_viewModel.L["ErrorTitle"], string.Join(Environment.NewLine, errors), true);
            return;
        }

        _localHotkeys = hotkeys.Where(pair => !HotkeyIds.IsGlobal(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
        var failedHotkeys = new List<string>();
        foreach (var pair in hotkeys.Where(pair => HotkeyIds.IsGlobal(pair.Key)))
        {
            if (_hotkeyManager.Register(pair.Key, pair.Value, out string error))
            {
                continue;
            }

            _viewModel.AppendLog($"[hotkey] Not registered {pair.Value.DisplayText}: {error}");
            failedHotkeys.Add(pair.Value.DisplayText);
        }

        // One message for all of them, and only when the set changes: saving other settings must not repeat it.
        string failedKey = string.Join(", ", failedHotkeys);
        if (failedHotkeys.Count > 0 && failedKey != _reportedHotkeyFailures)
        {
            ShowNotification(
                _viewModel.L["ErrorTitle"],
                string.Format(_viewModel.L["HotkeysRegisterFailedMessage"], string.Join(Environment.NewLine, failedHotkeys.Select(h => "• " + h))),
                true);
        }

        _reportedHotkeyFailures = failedKey;
    }

    /// <summary>
    /// Clear, move and tab keys while one of Replio's windows has focus. Elsewhere the same keys stay with the program
    /// in front (Ctrl+R reloads the page, Alt+arrows go back, Ctrl+Shift+arrows select text).
    /// </summary>
    private void AttachLocalHotkeys(Window window)
    {
        window.PreviewKeyDown += (_, e) =>
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            uint modifiers = (uint)Keyboard.Modifiers;
            if (_localHotkeys.Count == 0 || modifiers == 0 || IsModifierKey(key))
            {
                return;
            }

            uint virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
            foreach (var pair in _localHotkeys)
            {
                if (pair.Value.Modifiers != modifiers || pair.Value.VirtualKey != virtualKey)
                {
                    continue;
                }

                if (HotkeyIds.IsTextEditing(pair.Key) && IsTextInput(Keyboard.FocusedElement))
                {
                    return;
                }

                _viewModel.HandleHotkey(pair.Key);
                e.Handled = true;
                return;
            }
        };
    }

    /// <summary>Once, for settings kept from a version that took Ctrl+Enter and Ctrl+Shift+S from every program.</summary>
    private void OfferHotkeyUpgrade()
    {
        if (!_viewModel.ShouldOfferHotkeyUpgrade || !IsVisible)
        {
            return;
        }

        int choice = EchoDialog.Choose(
            this,
            _viewModel.L["HotkeyUpgradeTitle"],
            _viewModel.HotkeyUpgradeMessage,
            _viewModel.L["HotkeyUpgradeAccept"],
            _viewModel.L["HotkeyUpgradeKeep"]);
        if (choice != 0)
        {
            _viewModel.ApplyHotkeyUpgrade(choice == 1);
        }
    }

    private void UpdatePrompterHook()
    {
        if (!_viewModel.IsPrompterArmed)
        {
            _prompterHook.Stop();
            return;
        }

        if (!_prompterHook.Start(_viewModel.PrompterKeyCode))
        {
            _viewModel.AppendLog("[prompter] Key hook was not installed: " + _prompterHook.LastError);
        }
    }

    /// <summary>
    /// Space works as the prompter key only inside Replio's windows: Zoom uses a held Space as push-to-talk, so it is never
    /// taken globally. Typing a space into a text field stays typing.
    /// </summary>
    private void AttachPrompterSpace(Window window)
    {
        window.PreviewKeyDown += (_, e) =>
        {
            if (!_viewModel.IsPrompterArmed)
            {
                return;
            }

            if (e.Key == Key.Space && !IsTextInput(Keyboard.FocusedElement))
            {
                if (!e.IsRepeat && !_prompterSpaceHeld)
                {
                    _prompterSpaceHeld = true;
                    _viewModel.HandlePrompterInput(PrompterInput.Press);
                }

                e.Handled = true;
            }
            else if (_prompterSpaceHeld && e.Key == Key.Escape)
            {
                _viewModel.HandlePrompterInput(PrompterInput.Cancel);
                e.Handled = true;
            }
            else if (_prompterSpaceHeld && !IsModifierKey(e.Key))
            {
                _viewModel.HandlePrompterInput(PrompterInput.Combo);
            }
        };
        window.PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Space && _prompterSpaceHeld)
            {
                _prompterSpaceHeld = false;
                _viewModel.HandlePrompterInput(PrompterInput.Release);
                e.Handled = true;
            }
        };
        // The release would go to another window: the phrase ends when Replio loses the keyboard.
        window.Deactivated += (_, _) =>
        {
            if (_prompterSpaceHeld)
            {
                _prompterSpaceHeld = false;
                _viewModel.HandlePrompterInput(PrompterInput.Release);
            }
        };
    }

    private static bool IsTextInput(IInputElement? element) =>
        element is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox or ComboBox { IsEditable: true };

    private static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System;

    /// <summary>The floating bar sizes itself to its content (the prompter panel): its real size, or the bar's own before it is shown.</summary>
    private double IndicatorWidth => _indicatorWindow.ActualWidth > 0 ? _indicatorWindow.ActualWidth : 346;

    private void ShowNotification(string title, string message, bool isError)
    {
        Dispatcher.Invoke(() => EchoDialog.Notify(this, _viewModel.L, title, message, isError));
    }

    /// <summary>Every confirmation in the app is a delete, so the dialog uses the red confirm button.</summary>
    private bool ShowConfirmationDialog(string title, string message)
    {
        return Dispatcher.Invoke(() => EchoDialog.Confirm(this, _viewModel.L, title, message, destructive: true));
    }

    private void ApplyWindowMode(string mode)
    {
        switch (mode)
        {
            case "Mini":
                ShowAssistOverlay();
                break;
            case "Hidden":
                HideAssistOverlay();
                Hide();
                break;
            default:
                HideAssistOverlay();
                if (!IsVisible)
                {
                    Show();
                }

                Width = 1040;
                Height = 700;
                break;
        }
    }

    private void ToggleAssistOverlay()
    {
        if (_assistOverlayWindow.IsVisible)
        {
            HideAssistOverlay();
        }
        else
        {
            ShowAssistOverlay();
        }
    }

    /// <summary>Pages fade and rise into place instead of switching abruptly.</summary>
    private void MainPages_OnSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // Inner tab controls (session tabs) bubble the same event: only animate the page switch itself.
        if (!ReferenceEquals(e.OriginalSource, MainPages) || !SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(260));
        var shift = new System.Windows.Media.TranslateTransform();
        MainPages.RenderTransform = shift;
        MainPages.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        shift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(10, 0, duration) { EasingFunction = ease });
    }

    private void ShowAssistOverlay()
    {
        // No owner on purpose: an owned overlay disappeared and came back with the main window, so opening the
        // transcript also opened «Что спросить» and folding the main window hid it.
        if (!_assistOverlayWindow.IsVisible)
        {
            _assistOverlayWindow.Show();
        }

        if (!_indicatorWindow.IsVisible)
        {
            _indicatorWindow.Show();
        }

        if (!_auxWindowsPositioned)
        {
            PositionAuxWindows();
            _auxWindowsPositioned = true;
        }
        _assistOverlayWindow.Topmost = true;
        _indicatorWindow.Topmost = true;
        _indicatorWindow.SetOverlayHidden(false);
    }

    private void HideAssistOverlay()
    {
        if (_assistOverlayWindow.IsVisible)
        {
            _assistOverlayWindow.Hide();
        }

        if (_indicatorWindow.IsVisible)
        {
            _indicatorWindow.SetOverlayHidden(true);
        }
    }

    private void OnOverlayCaptureStateChanged(bool isActive)
    {
        Dispatcher.Invoke(() =>
        {
            _assistOverlayWindow.SetCaptureStatus(isActive);
            _indicatorWindow.SetCaptureState(isActive);
            UpdateTrayForCapture(isActive);

            if (isActive)
            {
                _assistOverlayWindow.ResetConversation();
                if (!_indicatorWindow.IsVisible)
                {
                    _indicatorWindow.Show();
                }

                if (_assistOverlayWindow.IsVisible)
                {
                    _assistOverlayWindow.Hide();
                }

                if (!_auxWindowsPositioned)
                {
                    PositionAuxWindows();
                    _auxWindowsPositioned = true;
                }

                _indicatorWindow.Topmost = true;
                _indicatorWindow.SetOverlayHidden(true);
                WindowState = WindowState.Minimized;
            }
            else
            {
                HideAssistOverlay();
                if (_indicatorWindow.IsVisible)
                {
                    _indicatorWindow.Hide();
                }

                WindowState = WindowState.Normal;
                Show();
                Activate();
            }
        });
    }

    private readonly IndicatorPositionStore _indicatorPositionStore = new();
    private readonly Task<IndicatorPlacement?> _indicatorPlacementLoad;

    /// <summary>
    /// First showing: the overlay at the bottom centre; the bar where the user left it last time (fitted into the visible
    /// screen), or at the bottom centre. After that the bar stays where it is put: opening Replio, the transcript, the
    /// prompter or a menu never moves it.
    /// </summary>
    private void PositionAuxWindows()
    {
        var area = SystemParameters.WorkArea;
        _assistOverlayWindow.Left = area.Left + (area.Width - _assistOverlayWindow.Width) / 2;
        _assistOverlayWindow.Top = area.Bottom - _assistOverlayWindow.Height - 110;
        if (_indicatorWindow.IsPlaced)
        {
            return;
        }

        IndicatorPlacement? saved = _indicatorPlacementLoad.IsCompletedSuccessfully ? _indicatorPlacementLoad.Result : null;
        if (saved != null)
        {
            _indicatorWindow.PlaceAt(saved.Left, saved.Bottom);
        }
        else
        {
            _indicatorWindow.PlaceAt(area.Left + (area.Width - IndicatorWidth) / 2, area.Bottom - 28);
        }
    }

    private MicSetupWindow? _micSetupWindow;

    /// <summary>«Микрофон Replio для звонков»: one set-up window at a time, opened on the step it was waiting on.</summary>
    private void OpenMicSetup()
    {
        if (_micSetupWindow is { IsVisible: true })
        {
            _micSetupWindow.Activate();
            return;
        }

        _micSetupWindow = new MicSetupWindow(_viewModel, _viewModel.MicSetupStep);
        _micSetupWindow.Closed += (_, _) => _micSetupWindow = null;
        _micSetupWindow.Show();
    }

    /// <summary>Replio was started again while running: show this window instead.</summary>
    public void BringToFront()
    {
        RestoreFromTray();
    }

    /// <summary>
    /// The Replio icon of the floating windows works as a switch: a second click folds the window it opened.
    /// The click itself takes the focus from this window, so «in front» means «was active when the button was pressed»,
    /// remembered at the press (<see cref="RememberFrontStateAtAuxPress"/>). A fixed «active a moment ago» window used to
    /// fold the main window when the user had just clicked the overlay, so the button had to be pressed twice.
    /// </summary>
    private bool FoldIfInFront()
    {
        bool pressedJustNow = DateTime.UtcNow - _auxPressAt < TimeSpan.FromSeconds(3);
        bool inFront = IsVisible &&
            WindowState != WindowState.Minimized &&
            (IsActive || (pressedJustNow && _inFrontAtAuxPress));
        if (inFront)
        {
            WindowState = WindowState.Minimized;
        }

        return inFront;
    }

    private void RememberFrontStateAtAuxPress()
    {
        _auxPressAt = DateTime.UtcNow;
        _inFrontAtAuxPress = IsVisible &&
            WindowState != WindowState.Minimized &&
            (IsActive || DateTime.UtcNow - _deactivatedAt < TimeSpan.FromMilliseconds(400));
    }

    private void OpenMainHome()
    {
        Dispatcher.Invoke(() =>
        {
            if (FoldIfInFront())
            {
                return;
            }

            if (_viewModel.IsCapturing && _viewModel.OpenActiveSessionCommand.CanExecute(null))
            {
                _viewModel.OpenActiveSessionCommand.Execute(null);
            }
            else
            {
                _viewModel.GoHomeCommand.Execute(null);
            }

            RestoreFromTray();
        });
    }

    private void MoveOverlay(int dx, int dy)
    {
        Rect area = SystemParameters.WorkArea;
        if (_assistOverlayWindow.IsVisible)
        {
            double nextLeft = Math.Clamp(_assistOverlayWindow.Left + dx, area.Left, area.Right - _assistOverlayWindow.Width);
            double nextTop = Math.Clamp(_assistOverlayWindow.Top + dy, area.Top, area.Bottom - _assistOverlayWindow.Height);
            _assistOverlayWindow.Left = nextLeft;
            _assistOverlayWindow.Top = nextTop;
        }

        if (_indicatorWindow.IsVisible)
        {
            // The new place is kept, like a drag.
            _indicatorWindow.MoveBy(dx, dy);
        }
    }

    /// <summary>A meeting's tabs keep at least this height; a longer comment makes the whole page scroll instead.</summary>
    private const double SessionTabsMinHeight = 300;

    /// <summary>
    /// The page is as tall as the window, unless the title, the comment and the bottom bar leave the tabs less than
    /// <see cref="SessionTabsMinHeight"/>: then it is taller and scrolls. Its height is always set, so the tabs are never
    /// measured without a limit (the transcript stays virtualized).
    /// </summary>
    private void SessionPage_OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Thickness margin = SessionPageGrid.Margin;
        // Whole pixels: a rounding sliver must not show a scroll bar on a page that fits.
        double available = Math.Floor(SessionPageScroll.ViewportHeight > 0 ? SessionPageScroll.ViewportHeight : SessionPageScroll.ActualHeight) - margin.Top - margin.Bottom;
        if (available <= 0)
        {
            return;
        }

        double rest = 0;
        for (int i = 0; i < SessionPageGrid.RowDefinitions.Count; i++)
        {
            if (Grid.GetRow(SessionTabs) != i)
            {
                rest += SessionPageGrid.RowDefinitions[i].ActualHeight;
            }
        }

        double height = Math.Max(available, rest + SessionTabs.Margin.Top + SessionTabsMinHeight);
        if (double.IsNaN(SessionPageGrid.Height) || Math.Abs(SessionPageGrid.Height - height) > 0.5)
        {
            SessionPageGrid.Height = height;
        }
    }

    /// <summary>The comment box never scrolls by itself: the wheel over it scrolls the page.</summary>
    private void SessionCommentTextBox_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (SessionPageScroll.ScrollableHeight <= 0)
        {
            return;
        }

        e.Handled = true;
        SessionPageScroll.ScrollToVerticalOffset(SessionPageScroll.VerticalOffset - e.Delta / 3.0);
    }

    /// <summary>Typing at the end of a long comment keeps the caret on screen (the page scrolls, not the box).</summary>
    private void SessionCommentTextBox_OnSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (!SessionCommentTextBox.IsKeyboardFocused || SessionPageScroll.ScrollableHeight <= 0)
        {
            return;
        }

        Rect caret = SessionCommentTextBox.GetRectFromCharacterIndex(SessionCommentTextBox.CaretIndex);
        if (!caret.IsEmpty)
        {
            caret.Inflate(0, 12);
            SessionCommentTextBox.BringIntoView(caret);
        }
    }

    private void SessionTitleTextBlock_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.StartRenameSessionCommand.CanExecute(null))
        {
            _viewModel.StartRenameSessionCommand.Execute(null);
            Dispatcher.BeginInvoke(() =>
            {
                SessionTitleEditTextBox.Focus();
                SessionTitleEditTextBox.SelectAll();
            });
        }
    }

    private void SessionTitleEditTextBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitSessionTitleRename();
            MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.CancelRenameSessionTitle();
            MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }
    }

    private void SessionTitleEditTextBox_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_viewModel.IsEditingSessionTitle)
        {
            return;
        }

        if (e.NewFocus is FrameworkElement element && element == SessionTitleTextBlock)
        {
            return;
        }

        CommitSessionTitleRename();
    }

    private void CommitSessionTitleRename()
    {
        if (_viewModel.SaveSessionTitleCommand.CanExecute(null))
        {
            _viewModel.SaveSessionTitleCommand.Execute(null);
        }
    }

    private void FocusMainWindowAfterAsk()
    {
        Dispatcher.Invoke(() =>
        {
            WindowState = WindowState.Normal;
            Show();
            Activate();
        });
    }

    private void InitializeTrayIcon()
    {
        // While a recording runs: «Открыть Replio» (opens the live transcript), «Остановить запись», «Снимок экрана»;
        // the icon blinks a red dot.
        var menu = new Forms.ContextMenuStrip();
        _trayOpenItem = (Forms.ToolStripMenuItem)menu.Items.Add(_viewModel.L["TrayOpen"], null, (_, _) => Dispatcher.Invoke(OpenFromTray));
        _trayCaptureItem = (Forms.ToolStripMenuItem)menu.Items.Add(_viewModel.L["TrayStartRecording"], null, (_, _) => Dispatcher.Invoke(() =>
        {
            if (_viewModel.ToggleCaptureCommand.CanExecute(null))
            {
                _viewModel.ToggleCaptureCommand.Execute(null);
            }
        }));
        _traySnapshotItem = (Forms.ToolStripMenuItem)menu.Items.Add(_viewModel.L["TraySnapshot"], null, (_, _) => Dispatcher.Invoke(_viewModel.TakeSnapshot));
        _traySnapshotItem.Enabled = false;
        _trayMarkItem = (Forms.ToolStripMenuItem)menu.Items.Add(_viewModel.L["TrayMark"], null, (_, _) => Dispatcher.Invoke(() => _viewModel.MarkImportant()));
        _trayMarkItem.Enabled = false;
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_viewModel.L["TrayExit"], null, (_, _) => Dispatcher.Invoke(QuitFromTrayMenu));

        System.Drawing.Icon trayIcon = SystemIcons.Application;
        try
        {
            // The tray wants the small (16/20/24 px) frame; without a size Icon picks 32 px and Windows blurs it down.
            System.Drawing.Size traySize = Forms.SystemInformation.SmallIconSize;
            string iconPath = Path.Combine(AppContext.BaseDirectory, "replio-favicon.ico");
            if (File.Exists(iconPath))
            {
                trayIcon = new System.Drawing.Icon(iconPath, traySize);
            }
            else
            {
                string projectIconPath = Path.Combine(_projectRoot, "apps", "ReplioDesktop", "replio-favicon.ico");
                if (File.Exists(projectIconPath))
                {
                    trayIcon = new System.Drawing.Icon(projectIconPath, traySize);
                }
                else
                {
                    string? exePath = Environment.ProcessPath;
                    if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                    {
                        System.Drawing.Icon? extracted = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                        if (extracted != null)
                        {
                            trayIcon = extracted;
                        }
                    }
                }
            }
        }
        catch
        {
            trayIcon = SystemIcons.Application;
        }

        _trayIdleIcon = trayIcon;
        _trayRecordingIcon = MakeRecordingTrayIcon(trayIcon) ?? trayIcon;
        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "Replio",
            Icon = trayIcon,
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => Dispatcher.Invoke(OpenFromTray);
        // One click opens the live transcript during a recording (the tooltip says so).
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left && _viewModel.IsCapturing)
            {
                Dispatcher.Invoke(OpenFromTray);
            }
        };
        _trayBlinkTimer.Tick += (_, _) =>
        {
            if (_notifyIcon == null)
            {
                return;
            }

            _trayBlinkOn = !_trayBlinkOn;
            _notifyIcon.Icon = _trayBlinkOn ? _trayRecordingIcon : _trayIdleIcon;
        };
    }

    private Forms.ToolStripMenuItem? _trayOpenItem;
    private Forms.ToolStripMenuItem? _trayCaptureItem;
    private Forms.ToolStripMenuItem? _traySnapshotItem;
    private Forms.ToolStripMenuItem? _trayMarkItem;
    private System.Drawing.Icon? _trayIdleIcon;
    private System.Drawing.Icon? _trayRecordingIcon;
    private bool _trayBlinkOn;
    private readonly System.Windows.Threading.DispatcherTimer _trayBlinkTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };

    /// <summary>During a recording: the session with its live transcript; otherwise the window as it was.</summary>
    private void OpenFromTray()
    {
        if (_viewModel.IsCapturing && _viewModel.OpenActiveSessionCommand.CanExecute(null))
        {
            _viewModel.OpenActiveSessionCommand.Execute(null);
        }

        RestoreFromTray();
    }

    /// <summary>Menu, tooltip and the blinking icon follow the recording.</summary>
    private void UpdateTrayForCapture(bool isActive)
    {
        if (_notifyIcon == null)
        {
            return;
        }

        if (_trayOpenItem != null)
        {
            _trayOpenItem.Text = _viewModel.L["TrayOpen"];
        }

        if (_trayCaptureItem != null)
        {
            _trayCaptureItem.Text = _viewModel.L[isActive ? "TrayStopRecording" : "TrayStartRecording"];
        }

        if (_traySnapshotItem != null)
        {
            _traySnapshotItem.Enabled = isActive;
        }

        if (_trayMarkItem != null)
        {
            _trayMarkItem.Enabled = isActive;
        }

        // NotifyIcon.Text is limited to 127 characters.
        string tip = isActive ? _viewModel.L["TrayTooltipRecording"] : "Replio";
        _notifyIcon.Text = tip.Length > 127 ? tip[..127] : tip;
        if (isActive)
        {
            _trayBlinkOn = true;
            _notifyIcon.Icon = _trayRecordingIcon;
            _trayBlinkTimer.Start();
        }
        else
        {
            _trayBlinkTimer.Stop();
            _trayBlinkOn = false;
            _notifyIcon.Icon = _trayIdleIcon;
        }
    }

    /// <summary>The tray icon with a red «recording» dot in the corner, drawn once.</summary>
    private static System.Drawing.Icon? MakeRecordingTrayIcon(System.Drawing.Icon baseIcon)
    {
        try
        {
            using System.Drawing.Bitmap bitmap = baseIcon.ToBitmap();
            using (System.Drawing.Graphics graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                float size = bitmap.Width * 0.5f;
                float x = bitmap.Width - size, y = bitmap.Height - size;
                using var white = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                using var red = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0xFF, 0x4D, 0x4F));
                graphics.FillEllipse(white, x, y, size, size);
                graphics.FillEllipse(red, x + size * 0.15f, y + size * 0.15f, size * 0.7f, size * 0.7f);
            }

            return System.Drawing.Icon.FromHandle(bitmap.GetHicon());
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    /// <summary>Starts a new copy (it waits for this one to close), then quits: used after the data folder changed.</summary>
    private void RestartApp()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--restart") { UseShellExecute = false })?.Dispose();
            }
        }
        catch (Exception)
        {
            // Without the new copy the user starts Replio again by hand; quitting still applies the change.
        }

        ExitFromTray();
    }

    /// <summary>
    /// «Выход» in the tray. With «Микрофон Replio» feeding the call, «CABLE Output» goes silent once Replio is closed:
    /// the user is told before it happens.
    /// </summary>
    private void QuitFromTrayMenu()
    {
        if (_viewModel.IsMicBridgeFeedingCall)
        {
            EchoDialog.Notify(this, _viewModel.L, _viewModel.L["MicBridgeExitTitle"], _viewModel.L["MicBridgeExitMessage"], false);
        }

        ExitFromTray();
    }

    private void ExitFromTray()
    {
        _allowRealClose = true;
        _notifyIcon?.Dispose();
        _notifyIcon = null;
        _assistOverlayWindow.AllowClose = true;
        _indicatorWindow.AllowClose = true;
        _assistOverlayWindow.Close();
        _indicatorWindow.Close();
        Close();
        Application.Current?.Shutdown();
    }

    private void SessionAskTextBox_OnMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        ClearSessionAskPlaceholder();
    }

    private void SessionAskTextBox_OnGotKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        ClearSessionAskPlaceholder();
    }

    private void ClearSessionAskPlaceholder()
    {
        string placeholder = _viewModel.L["OverlayPrompt"];
        if (string.IsNullOrWhiteSpace(placeholder))
        {
            return;
        }

        string current = _viewModel.OverlayPrompt?.Trim() ?? string.Empty;
        if (string.Equals(current, placeholder, StringComparison.OrdinalIgnoreCase))
        {
            _viewModel.OverlayPrompt = string.Empty;
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_allowRealClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        HideAssistOverlay();
        if (_viewModel.IsCapturing)
        {
            // The window goes to the tray, the recording goes on: the floating bar stays on screen, with its stop button
            // and the Replio mark that opens the window again.
            if (!_indicatorWindow.IsVisible)
            {
                _indicatorWindow.Show();
            }

            if (!_auxWindowsPositioned)
            {
                PositionAuxWindows();
                _auxWindowsPositioned = true;
            }

            _indicatorWindow.Topmost = true;
        }
        else if (_indicatorWindow.IsVisible)
        {
            _indicatorWindow.Hide();
        }

        ShowInTaskbar = false;
        Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        _notifyIcon?.Dispose();
        _notifyIcon = null;
        _prompterHook.Dispose();
        _viewModel.Shutdown();
        _visualContextCapture.Dispose();
        _hotkeyManager?.UnregisterAll();

        _assistOverlayWindow.AllowClose = true;
        _indicatorWindow.AllowClose = true;
        if (_assistOverlayWindow.IsVisible)
        {
            _assistOverlayWindow.Close();
        }

        if (_indicatorWindow.IsVisible)
        {
            _indicatorWindow.Close();
        }

        if (_source != null)
        {
            _source.RemoveHook(WndProc);
        }

        base.OnClosed(e);
    }

    /// <summary>
    /// Repository root when running from source (bin/... below apps/ReplioDesktop);
    /// the install folder when running an installed copy (DesktopCapture.exe, tools/ and models/ next to the exe).
    /// </summary>
    private static string ResolveProjectRoot()
    {
        string baseDir = AppContext.BaseDirectory;
        var dir = new DirectoryInfo(baseDir);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "apps", "DesktopCapture");
            if (Directory.Exists(candidate))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return baseDir;
    }
}