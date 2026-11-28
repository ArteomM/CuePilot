using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Replio.Avalonia.Platform;
using Replio.Avalonia.Views.Dialogs;
using ReplioDesktop.Services;
using ReplioDesktop.ViewModels;

namespace Replio.Avalonia.Views;

/// <summary>
/// Main window: the same pages as on Windows (Home with topics, a session, modes, settings).
/// Library and topic workspace behaviour live in MainWindow.Library.cs and MainWindow.TopicWorkspace.cs.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = null!;
    private readonly IVisualContextCapture _visualContextCapture = null!;
    private readonly MiniOverlayWindow _assistOverlayWindow = null!;
    private readonly IndicatorWindow _indicatorWindow = null!;
    private TrayIcon? _trayIcon;
    private bool _allowRealClose;
    private DateTime _deactivatedAt = DateTime.MinValue;
    private DateTime _auxPressAt = DateTime.MinValue;
    private bool _inFrontAtAuxPress;
    private bool _auxWindowsPositioned;
    private string _shownPage = string.Empty;

    // Design-time and XAML loader constructor.
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(string projectRoot)
        : this()
    {
        var settingsService = new JsonSettingsService();
        AppSettings settings = settingsService.Load();

        var localizationService = new LocalizationService();
        localizationService.SetLanguage(settings.UiLanguage);

        var diagnostics = new DiagnosticsViewModel(new EnvironmentDiagnosticsService(projectRoot));
        var captureOrchestrator = new CaptureOrchestratorService();
        _visualContextCapture = new MacVisualContextCapture();

        _assistOverlayWindow = new MiniOverlayWindow(new OverlayPositionStore(), localizationService);
        _indicatorWindow = new IndicatorWindow(localizationService);
        _viewModel = new MainViewModel(projectRoot, captureOrchestrator, _visualContextCapture, diagnostics, settingsService, localizationService);
        _assistOverlayWindow.ConfigureActions(
            () =>
            {
                if (FoldIfInFront())
                {
                    return;
                }

                Execute(_viewModel.OpenActiveSessionCommand);
                RestoreFromTray();
            },
            () => Execute(_viewModel.SuggestNextQuestionCommand),
            () => Execute(_viewModel.SuggestReplyCommand),
            question =>
            {
                // The overlay has its own input: hand its text to the view model before asking.
                if (!string.IsNullOrWhiteSpace(question))
                {
                    _viewModel.OverlayPrompt = question;
                }

                Execute(_viewModel.WhatShouldISayCommand);
            },
            () => Execute(_viewModel.FollowUpQuestionCommand),
            () => Execute(_viewModel.RecapCommand),
            enabled => _viewModel.SmartModeEnabled = enabled);
        _assistOverlayWindow.SetSmartMode(_viewModel.SmartModeEnabled);
        _assistOverlayWindow.HotkeyHint = HotkeyDisplay.Format(_viewModel.ToggleOverlayHotkeyText);

        _viewModel.ToggleOverlayRequested += ToggleAssistOverlay;
        _viewModel.ShowOverlayRequested += ShowAssistOverlay;
        _viewModel.HideOverlayRequested += HideAssistOverlay;
        _viewModel.WindowModeRequested += ApplyWindowMode;
        // Back from the personal account in the browser: pick up a new plan without waiting for the timer.
        Activated += (_, _) => _viewModel.RefreshAccountIfStale(120);
        _viewModel.RestartRequested += () => global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (Environment.ProcessPath is { Length: > 0 } exe)
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--restart") { UseShellExecute = false })?.Dispose();
                }
            }
            catch (Exception)
            {
            }

            ExitFromTray();
        });
        _viewModel.OverlayCaptureStateChanged += OnOverlayCaptureStateChanged;
        _viewModel.OverlaySuggestionChanged += text => OnUi(() => _assistOverlayWindow.SetSuggestionPreview(text));
        _viewModel.OverlayQuestionAsked += text => OnUi(() => _assistOverlayWindow.AddUserQuestion(text));
        _viewModel.OverlayAnswerFailed += () => OnUi(() => _assistOverlayWindow.HideThinking());
        _viewModel.OverlayStatsChanged += text => OnUi(() => _assistOverlayWindow.SetStats(text));
        _viewModel.OverlayNoticeRequested += text => OnUi(() =>
        {
            _assistOverlayWindow.ShowNotice(text);
            if (!_assistOverlayWindow.IsVisible)
            {
                // During a call the overlay is usually hidden: the recording indicator shows the message instead.
                _indicatorWindow.ShowNotice(text);
            }
        });
        _viewModel.SnapshotStageChanged += (stage, number) => OnUi(() => _indicatorWindow.SetSnapshotStage(stage, number));
        _viewModel.MarkAdded += number => OnUi(() => _indicatorWindow.ShowMarkAdded(number));
        void ShowLimitOnIndicator() => _indicatorWindow.SetLimit(_viewModel.IsLimitLow, _viewModel.LimitLeftPercent, _viewModel.LimitBarColorOnDark, _viewModel.LimitBarTooltip);
        _viewModel.LimitChanged += () => OnUi(ShowLimitOnIndicator);
        ShowLimitOnIndicator();
        _viewModel.MainWindowAttentionRequested += FocusMainWindowAfterAsk;
        _viewModel.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.OverlayPrompt):
                    OnUi(() => _assistOverlayWindow.OverlayPrompt = _viewModel.OverlayPrompt);
                    break;
                case nameof(MainViewModel.SmartModeEnabled):
                    OnUi(() => _assistOverlayWindow.SetSmartMode(_viewModel.SmartModeEnabled));
                    break;
                case nameof(MainViewModel.ToggleOverlayHotkeyText):
                    OnUi(() => _assistOverlayWindow.HotkeyHint = HotkeyDisplay.Format(_viewModel.ToggleOverlayHotkeyText));
                    break;
                case nameof(MainViewModel.SelectedMainPage):
                    OnUi(AnimatePageSwitch);
                    break;
                case nameof(MainViewModel.SelectedSessionTab):
                    OnUi(SyncSessionTab);
                    break;
                case nameof(MainViewModel.SettingsSection):
                    // Each settings section opens from its top.
                    OnUi(() => SettingsScroll.Offset = default);
                    break;
            }
        };
        _viewModel.OverlayMoveRequested += (dx, dy) => OnUi(() => MoveOverlay(dx, dy));
        if (OperatingSystem.IsMacOS())
        {
            // macOS reports its permissions itself: they are checked before each recording, no wizard.
            _viewModel.PlatformPermissionCheckRequested += () => Dispatcher.UIThread.Invoke(CheckMacPermissions);
        }

        // First start, as on Windows: sign in → sound check (MainViewModel.Welcome.cs).
        _viewModel.WelcomePromptRequested += step => Dispatcher.UIThread.Invoke(() => EchoDialog.Choose(
            this, _viewModel.WelcomeTitle(step), _viewModel.WelcomeText(step), _viewModel.WelcomeAccept(step), _viewModel.WelcomeDecline(step)) == 1);
        Opened += (_, _) => Dispatcher.UIThread.Post(_viewModel.StartWelcomeIfNeeded, DispatcherPriority.Background);
        _viewModel.ConfirmationRequested += ShowConfirmationDialog;
        // Add-ons (MainViewModel.Addons.cs), as on Windows: «Подробнее» brings this window forward with the card, a question
        // with two answers before a recording. (The VB-CABLE set-up is Windows only.)
        _viewModel.RestoreMainWindowRequested += () => OnUi(RestoreFromTray);
        _viewModel.ChoiceRequested += (title, message, first, second) =>
            Dispatcher.UIThread.Invoke(() => EchoDialog.Choose(IsVisible ? this : null, title, message, first, second));
        _viewModel.NotificationRequested += ShowNotification;
        // «Начать запись?»: a card in the corner of the screen when a call app takes the microphone.
        _viewModel.CallPromptRequested += prompt => Dispatcher.UIThread.Post(() => CallPromptWindow.ShowPrompt(prompt));
        _viewModel.CallPromptCloseRequested += () => Dispatcher.UIThread.Post(CallPromptWindow.CloseCurrent);
        _viewModel.HelpWindowRequested += () => Dispatcher.UIThread.Post(() => Dialogs.HelpWindow.ShowFor(this, _viewModel));

        _indicatorWindow.HideRequested += HideAssistOverlay;
        _indicatorWindow.AskRequested += ShowAssistOverlay;
        _indicatorWindow.WhatToSayRequested += () =>
        {
            ShowAssistOverlay();
            _viewModel.HandleHotkey(HotkeyIds.Ask);
        };
        _indicatorWindow.ToggleCaptureRequested += () => Execute(_viewModel.ToggleCaptureCommand);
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
                OnUi(() => _indicatorWindow.SetSpeechOnComputer(_viewModel.IsSpeechOnComputer));
            }
        };
        // The Replio mark of the floating bar moves with the sound that is heard.
        _viewModel.LiveLevelChanged += level => OnUi(() => _indicatorWindow.SetLevel(level));
        // The microphone button's hint names the microphone and the output device in use (a headset just put on).
        _viewModel.ActiveDevicesChanged += () => OnUi(() => _indicatorWindow.SetActiveDevices(_viewModel.ActiveMicName, _viewModel.ActiveOutputName));
        // A press on a floating window takes the focus from this one: remember first whether this window was in front.
        _indicatorWindow.AddHandler(PointerPressedEvent, (_, _) => RememberFrontStateAtAuxPress(), RoutingStrategies.Tunnel, handledEventsToo: true);
        _assistOverlayWindow.AddHandler(PointerPressedEvent, (_, _) => RememberFrontStateAtAuxPress(), RoutingStrategies.Tunnel, handledEventsToo: true);

        DataContext = _viewModel;
        // The badge in the header switches «Скрывать Replio при демонстрации экрана».
        ShareBadge.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
            {
                Execute(_viewModel.ToggleScreenShareCommand);
            }
        };
        _shownPage = _viewModel.SelectedMainPage;
        SessionTabs.SelectionChanged += SessionTabs_OnSelectionChanged;
        SyncSessionTab();
        InitializeLibraryUi();
        InitializeTopicWorkspaceUi();
        InitializeRecordingDropUi();
        InitializeTrayIcon();
        InitializeMacIntegration(settings);
        Deactivated += (_, _) => _deactivatedAt = DateTime.UtcNow;
        SessionTitleTextBlock.PointerPressed += SessionTitleTextBlock_OnPointerPressed;
        SessionTitleEditTextBox.KeyDown += SessionTitleEditTextBox_OnKeyDown;
        SessionTitleEditTextBox.LostFocus += SessionTitleEditTextBox_OnLostFocus;
        SessionAskTextBox.PointerEntered += (_, _) => ClearSessionAskPlaceholder();
        // A long comment makes the meeting's page scroll instead of squeezing its tabs.
        SessionPageScroll.SizeChanged += (_, _) => UpdateSessionPageHeight();
        SessionCommentTextBox.SizeChanged += (_, _) => UpdateSessionPageHeight();
        SessionAskTextBox.GotFocus += (_, _) => ClearSessionAskPlaceholder();
        // Search everything: the results list reopens on focus; Enter opens the first result, Esc closes the list.
        SearchBox.GotFocus += (_, _) => _viewModel.ReopenSearchResults();
        SearchBox.AddHandler(KeyDownEvent, (_, e) =>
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
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>Replio was started again while running: show this window instead.</summary>
    public void BringToFront()
    {
        RestoreFromTray();
    }

    private static void Execute(System.Windows.Input.ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private void ShowNotification(string title, string message, bool isError)
    {
        Dispatcher.UIThread.Invoke(() => EchoDialog.Notify(this, _viewModel.L, title, message, isError));
    }

    /// <summary>Every confirmation in the app is a delete, so the dialog uses the red confirm button.</summary>
    private bool ShowConfirmationDialog(string title, string message)
    {
        return Dispatcher.UIThread.Invoke(() => EchoDialog.Confirm(this, _viewModel.L, title, message, destructive: true));
    }

    private void ApplyWindowMode(string mode)
    {
        OnUi(() =>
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
        });
    }

    private void ToggleAssistOverlay()
    {
        OnUi(() =>
        {
            if (_assistOverlayWindow.IsVisible)
            {
                HideAssistOverlay();
            }
            else
            {
                ShowAssistOverlay();
            }
        });
    }

    /// <summary>Pages fade and rise into place instead of switching abruptly.</summary>
    private void AnimatePageSwitch()
    {
        if (_shownPage == _viewModel.SelectedMainPage)
        {
            return;
        }

        _shownPage = _viewModel.SelectedMainPage;
        var shift = new TranslateTransform();
        MainPages.RenderTransform = shift;
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(260),
            Easing = new CubicEaseOut(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0d), new Setter(TranslateTransform.YProperty, 10d) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d), new Setter(TranslateTransform.YProperty, 0d) } }
            }
        };
        _ = animation.RunAsync(MainPages);
    }

    /// <summary>Session tabs carry their name in Tag, like SelectedValuePath="Tag" on Windows.</summary>
    private void SyncSessionTab()
    {
        foreach (object? item in SessionTabs.Items)
        {
            if (item is TabItem { Tag: string tag } tab && tag == _viewModel.SelectedSessionTab)
            {
                SessionTabs.SelectedItem = tab;
                return;
            }
        }
    }

    private void SessionTabs_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, SessionTabs) && SessionTabs.SelectedItem is TabItem { Tag: string tag } && tag != _viewModel.SelectedSessionTab)
        {
            _viewModel.SelectedSessionTab = tag;
        }
    }

    private void ShowAssistOverlay()
    {
        OnUi(() =>
        {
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
        });
    }

    private void HideAssistOverlay()
    {
        OnUi(() =>
        {
            if (_assistOverlayWindow.IsVisible)
            {
                _assistOverlayWindow.Hide();
            }

            if (_indicatorWindow.IsVisible)
            {
                _indicatorWindow.SetOverlayHidden(true);
            }
        });
    }

    private void OnOverlayCaptureStateChanged(bool isActive)
    {
        OnUi(() =>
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

    /// <summary>Working area of the screen in window units (DIPs).</summary>
    private Rect WorkArea()
    {
        Screen? screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null)
        {
            return new Rect(0, 0, 1440, 900);
        }

        PixelRect area = screen.WorkingArea;
        double scale = screen.Scaling;
        return new Rect(area.X / scale, area.Y / scale, area.Width / scale, area.Height / scale);
    }

    private static void Place(Window window, double left, double top)
    {
        double scale = window.Screens.ScreenFromWindow(window)?.Scaling ?? window.Screens.Primary?.Scaling ?? 1;
        window.Position = new PixelPoint((int)(left * scale), (int)(top * scale));
    }

    private static Point PlaceOf(Window window)
    {
        double scale = window.Screens.ScreenFromWindow(window)?.Scaling ?? window.Screens.Primary?.Scaling ?? 1;
        return new Point(window.Position.X / scale, window.Position.Y / scale);
    }

    private readonly IndicatorPositionStore _indicatorPositionStore = new();
    private readonly Task<IndicatorPlacement?> _indicatorPlacementLoad = Task.FromResult<IndicatorPlacement?>(null);

    /// <summary>
    /// First showing: the overlay at the bottom centre; the bar where the user left it last time (fitted into the visible
    /// screen), or at the bottom centre. After that the bar stays where it is put: opening Replio, the transcript or a
    /// menu never moves it.
    /// </summary>
    private void PositionAuxWindows()
    {
        Rect area = WorkArea();
        Place(_assistOverlayWindow, area.Left + (area.Width - _assistOverlayWindow.Width) / 2, area.Bottom - _assistOverlayWindow.Height - 110);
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
            _indicatorWindow.PlaceAt(area.Left + (area.Width - _indicatorWindow.Width) / 2, area.Bottom - 28);
        }
    }

    /// <summary>A meeting's tabs keep at least this height; a longer comment makes the whole page scroll instead.</summary>
    private const double SessionTabsMinHeight = 300;

    /// <summary>
    /// The meeting's page is as tall as the window, unless the title, the comment and the bottom bar leave the tabs less
    /// than <see cref="SessionTabsMinHeight"/>: then it is taller and scrolls. Its height is always set, so the tabs are
    /// never measured without a limit.
    /// </summary>
    private void UpdateSessionPageHeight()
    {
        Thickness margin = SessionPage.Margin;
        // Whole pixels: a rounding sliver must not show a scroll bar on a page that fits.
        double available = Math.Floor(SessionPageScroll.Viewport.Height > 0 ? SessionPageScroll.Viewport.Height : SessionPageScroll.Bounds.Height) - margin.Top - margin.Bottom;
        if (available <= 0)
        {
            return;
        }

        double rest = 0;
        for (int i = 0; i < SessionPage.RowDefinitions.Count; i++)
        {
            if (Grid.GetRow(SessionTabs) != i)
            {
                rest += SessionPage.RowDefinitions[i].ActualHeight;
            }
        }

        double height = Math.Max(available, rest + SessionTabs.Margin.Top + SessionTabsMinHeight);
        if (double.IsNaN(SessionPage.Height) || Math.Abs(SessionPage.Height - height) > 0.5)
        {
            SessionPage.Height = height;
        }
    }

    /// <summary>
    /// The Replio icon of the floating windows works as a switch: a second click folds the window it opened.
    /// The click itself takes the focus from this window, so «in front» means «was active when the button was pressed»,
    /// remembered at the press. A fixed «active a moment ago» window folded the main window right after a click on the
    /// overlay, so the button had to be pressed twice.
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
        OnUi(() =>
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
        Rect area = WorkArea();
        if (_assistOverlayWindow.IsVisible)
        {
            Point at = PlaceOf(_assistOverlayWindow);
            double width = _assistOverlayWindow.Bounds.Width > 0 ? _assistOverlayWindow.Bounds.Width : _assistOverlayWindow.Width;
            double height = _assistOverlayWindow.Bounds.Height > 0 ? _assistOverlayWindow.Bounds.Height : _assistOverlayWindow.Height;
            Place(_assistOverlayWindow,
                Math.Clamp(at.X + dx, area.Left, Math.Max(area.Left, area.Right - width)),
                Math.Clamp(at.Y + dy, area.Top, Math.Max(area.Top, area.Bottom - height)));
        }

        if (_indicatorWindow.IsVisible)
        {
            // The new place is kept, like a drag.
            _indicatorWindow.MoveBy(dx, dy);
        }
    }

    private void SessionTitleTextBlock_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel.StartRenameSessionCommand.CanExecute(null))
        {
            _viewModel.StartRenameSessionCommand.Execute(null);
            Dispatcher.UIThread.Post(() =>
            {
                SessionTitleEditTextBox.Focus();
                SessionTitleEditTextBox.SelectAll();
            }, DispatcherPriority.Input);
        }
    }

    private void SessionTitleEditTextBox_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitSessionTitleRename();
            FocusManager?.ClearFocus();
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.CancelRenameSessionTitle();
            FocusManager?.ClearFocus();
        }
    }

    private void SessionTitleEditTextBox_OnLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.IsEditingSessionTitle)
        {
            CommitSessionTitleRename();
        }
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
        OnUi(() =>
        {
            WindowState = WindowState.Normal;
            Show();
            Activate();
        });
    }

    /// <summary>
    /// The tray icon of Windows; on macOS it is the icon in the menu bar. While a recording runs it blinks a red dot,
    /// and its menu has «Открыть транскрипт», «Остановить запись» and «Снимок экрана», so the folded app can be driven
    /// from there; the tooltip says that a click opens the live transcript.
    /// </summary>
    private void InitializeTrayIcon()
    {
        var menu = new NativeMenu();
        _trayOpenItem = new NativeMenuItem(_viewModel.L["TrayOpen"]);
        _trayOpenItem.Click += (_, _) => OpenMainHome();
        _trayCaptureItem = new NativeMenuItem(_viewModel.L["TrayStartRecording"]);
        _trayCaptureItem.Click += (_, _) => OnUi(() => Execute(_viewModel.ToggleCaptureCommand));
        _traySnapshotItem = new NativeMenuItem(_viewModel.L["TraySnapshot"]) { IsEnabled = false };
        _traySnapshotItem.Click += (_, _) => OnUi(_viewModel.TakeSnapshot);
        _trayMarkItem = new NativeMenuItem(_viewModel.L["TrayMark"]) { IsEnabled = false };
        _trayMarkItem.Click += (_, _) => OnUi(() => _viewModel.MarkImportant());
        var exit = new NativeMenuItem(_viewModel.L["TrayExit"]);
        exit.Click += (_, _) => OnUi(ExitFromTray);
        menu.Items.Add(_trayOpenItem);
        menu.Items.Add(_trayCaptureItem);
        menu.Items.Add(_traySnapshotItem);
        menu.Items.Add(_trayMarkItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        _trayIdleIcon = new WindowIcon(AssetLoader.Open(new Uri("avares://Replio/Assets/replio-icon.png")));
        _trayRecordingIcon = MakeRecordingTrayIcon() ?? _trayIdleIcon;
        _trayIcon = new TrayIcon
        {
            ToolTipText = "Replio",
            Icon = _trayIdleIcon,
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => OpenMainHome();
        if (Application.Current is { } app)
        {
            TrayIcon.SetIcons(app, [_trayIcon]);
        }

        _trayBlinkTimer.Tick += (_, _) =>
        {
            if (_trayIcon == null)
            {
                return;
            }

            _trayBlinkOn = !_trayBlinkOn;
            _trayIcon.Icon = _trayBlinkOn ? _trayRecordingIcon : _trayIdleIcon;
        };
    }

    private NativeMenuItem? _trayOpenItem;
    private NativeMenuItem? _trayCaptureItem;
    private NativeMenuItem? _traySnapshotItem;
    private NativeMenuItem? _trayMarkItem;
    private WindowIcon? _trayIdleIcon;
    private WindowIcon? _trayRecordingIcon;
    private bool _trayBlinkOn;
    private readonly DispatcherTimer _trayBlinkTimer = new() { Interval = TimeSpan.FromMilliseconds(650) };

    /// <summary>Menu, tooltip and the blinking icon follow the recording.</summary>
    private void UpdateTrayForCapture(bool isActive)
    {
        if (_trayIcon == null)
        {
            return;
        }

        if (_trayOpenItem != null)
        {
            // «Открыть Replio» also during a recording (it opens the live transcript then).
            _trayOpenItem.Header = _viewModel.L["TrayOpen"];
        }

        if (_trayCaptureItem != null)
        {
            _trayCaptureItem.Header = _viewModel.L[isActive ? "TrayStopRecording" : "TrayStartRecording"];
        }

        if (_traySnapshotItem != null)
        {
            _traySnapshotItem.IsEnabled = isActive;
        }

        if (_trayMarkItem != null)
        {
            _trayMarkItem.IsEnabled = isActive;
        }

        _trayIcon.ToolTipText = isActive ? _viewModel.L["TrayTooltipRecording"] : "Replio";
        if (isActive)
        {
            _trayBlinkOn = true;
            _trayIcon.Icon = _trayRecordingIcon;
            _trayBlinkTimer.Start();
        }
        else
        {
            _trayBlinkTimer.Stop();
            _trayBlinkOn = false;
            _trayIcon.Icon = _trayIdleIcon;
        }
    }

    /// <summary>The app icon with a red «recording» dot in the corner, drawn once.</summary>
    private static WindowIcon? MakeRecordingTrayIcon()
    {
        try
        {
            using var source = new global::Avalonia.Media.Imaging.Bitmap(AssetLoader.Open(new Uri("avares://Replio/Assets/replio-icon.png")));
            var size = new PixelSize(64, 64);
            using var target = new global::Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96, 96));
            using (DrawingContext dc = target.CreateDrawingContext())
            {
                dc.DrawImage(source, new Rect(0, 0, 64, 64));
                dc.DrawEllipse(Brushes.White, null, new Point(49, 49), 15, 15);
                dc.DrawEllipse(new SolidColorBrush(Color.Parse("#FF4D4F")), null, new Point(49, 49), 12, 12);
            }

            var stream = new MemoryStream();
            target.Save(stream);
            stream.Position = 0;
            return new WindowIcon(stream);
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

    private void ExitFromTray()
    {
        _allowRealClose = true;
        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _assistOverlayWindow.AllowClose = true;
        _indicatorWindow.AllowClose = true;
        _assistOverlayWindow.Close();
        _indicatorWindow.Close();
        Close();
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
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

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Quit from the app menu (⌘Q), the Dock or a system shutdown really quits.
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            _allowRealClose = true;
        }

        if (_allowRealClose || _viewModel == null)
        {
            base.OnClosing(e);
            return;
        }

        // Closing the window keeps Replio running in the menu bar, as the tray does on Windows. During a recording the
        // floating bar stays on screen, with its stop button and the Replio mark that opens the window again.
        e.Cancel = true;
        HideAssistOverlay();
        if (_viewModel.IsCapturing)
        {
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
        _trayIcon?.Dispose();
        _trayIcon = null;
        if (_viewModel != null)
        {
            _viewModel.Shutdown();
            (_visualContextCapture as IDisposable)?.Dispose();
            _assistOverlayWindow.AllowClose = true;
            _indicatorWindow.AllowClose = true;
            _assistOverlayWindow.Close();
            _indicatorWindow.Close();
        }

        base.OnClosed(e);
    }

    /// <summary>
    /// Repository root when running from source (bin/... below apps/Replio.Avalonia);
    /// the app folder when running an installed copy (DesktopCapture, tools/ and models/ next to the executable).
    /// </summary>
    public static string ResolveProjectRoot()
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
