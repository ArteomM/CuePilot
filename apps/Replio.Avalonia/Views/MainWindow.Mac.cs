using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Replio.Avalonia.Platform;
using Replio.Avalonia.Views.Dialogs;
using ReplioDesktop.Services;
using ReplioDesktop.ViewModels;

namespace Replio.Avalonia.Views;

/// <summary>macOS system integration: global hotkeys, hiding the windows from screen sharing, permissions, the Dock.</summary>
public partial class MainWindow
{
    private MacHotkeyManager? _hotkeyManager;
    private string _reportedHotkeyFailures = string.Empty;
    // Clear, move and tab keys: they work only inside Replio's windows (see HotkeyIds.IsGlobal), so ⌥←/→ keep
    // moving by word in every other app.
    private Dictionary<int, MacHotkeyGesture> _localHotkeys = [];
    // Clearing the permissions an older build left behind (MacPermissions.ResetStaleGrantsAfterUpdate), started at launch.
    private Task? _macStaleGrantsReset;
    // Permissions the user was sent to System Settings for in this run, and the ones already cleared once after that.
    private readonly HashSet<string> _macPermissionsSentToSettings = [];
    private readonly HashSet<string> _macPermissionsCleared = [];

    private static string MacAudioHelperPath => Path.Combine(AppContext.BaseDirectory, "replio-audio");

    private void InitializeMacIntegration(AppSettings settings)
    {
        if (OperatingSystem.IsMacOS())
        {
            // After an update the old grants no longer match Replio's signature: cleared before the first recording.
            _macStaleGrantsReset = Task.Run(() => MacPermissions.ResetStaleGrantsAfterUpdate(LogFromAnyThread));
        }

        InitializeMacAppMenu();
        MacScreenShareProtection.Initialize(settings.ShowInScreenShare);
        _viewModel.HotkeysChanged += () => OnUi(RegisterHotkeys);
        _viewModel.HotkeysChanged += () => OnUi(RefreshLocalHotkeys);
        RefreshLocalHotkeys();
        foreach (Window window in new Window[] { this, _assistOverlayWindow, _indicatorWindow })
        {
            AttachLocalHotkeys(window);
        }

        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ShowInScreenShare))
            {
                OnUi(() => MacScreenShareProtection.SetShowInScreenShare(_viewModel.ShowInScreenShare, AllWindows()));
            }
        };

        // A click on the Dock icon while the window is hidden brings it back.
        if (global::Avalonia.Application.Current?.TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e.Kind == ActivationKind.Reopen)
                {
                    OnUi(RestoreFromTray);
                }
            };
        }

        Opened += (_, _) =>
        {
            if (!OperatingSystem.IsMacOS() || _hotkeyManager != null)
            {
                return;
            }

            try
            {
                _hotkeyManager = new MacHotkeyManager(id => _viewModel.HandleHotkey(id));
            }
            catch (Exception ex)
            {
                _viewModel.AppendLog("[hotkey] Hotkeys are unavailable: " + ex.Message);
                return;
            }

            RegisterHotkeys();
        };
    }

    /// <summary>
    /// Before each recording: asks for the microphone the first time, then explains what is missing.
    /// Screen &amp; System Audio Recording is needed for the other side of the call.
    /// </summary>
    private bool CheckMacPermissions()
    {
        // The clean-up after an update must be over before the state is read (it takes a moment after launch).
        WaitFor(_macStaleGrantsReset);

        // Still off after the user was sent to System Settings: the switch may be on for an entry macOS no longer
        // matches to Replio (left by an older build). Cleared once, so macOS asks again and the new answer sticks.
        if (MacPermissions.Microphone is MacPermissions.MicrophoneState.Denied && ShouldClearAfterSettings(MacPermissions.MicrophoneService))
        {
            WaitFor(Task.Run(() => MacPermissions.ResetGrant(MacPermissions.MicrophoneService, LogFromAnyThread)));
        }

        if (MacPermissions.Microphone == MacPermissions.MicrophoneState.NotDetermined)
        {
            WaitForExit(MacPermissions.StartMicrophoneRequest(MacAudioHelperPath));
        }

        if (MacPermissions.Microphone is MacPermissions.MicrophoneState.Denied or MacPermissions.MicrophoneState.Restricted)
        {
            _viewModel.AppendLog("[permissions] Microphone access is off.");
            _macPermissionsSentToSettings.Add(MacPermissions.MicrophoneService);
            if (EchoDialog.Ask(this, _viewModel.L, _viewModel.L["MacPermissionsTitle"], _viewModel.L["MacPermissionMicDenied"], _viewModel.L["MacPermissionOpenSettings"]))
            {
                MacPermissions.OpenMicrophoneSettings();
            }

            return false;
        }

        if (!ScreenCaptureAllowed())
        {
            _viewModel.AppendLog("[permissions] Screen & System Audio Recording is off.");
            // The request shows the system prompt and puts Replio on the list in System Settings.
            MacPermissions.RequestScreenCaptureThroughHelper(MacAudioHelperPath);
            _macPermissionsSentToSettings.Add(MacPermissions.ScreenCaptureService);
            if (EchoDialog.Ask(this, _viewModel.L, _viewModel.L["MacPermissionsTitle"], _viewModel.L["MacPermissionScreenDenied"], _viewModel.L["MacPermissionOpenSettings"]))
            {
                MacPermissions.OpenScreenCaptureSettings();
            }

            return false;
        }

        return true;
    }

    /// <summary>
    /// Replio's own answer stays as it was at launch until a restart; the helper that records the call asks macOS anew,
    /// so a switch turned on a moment ago counts without restarting Replio.
    /// </summary>
    private static bool ScreenCaptureAllowed() =>
        MacPermissions.ScreenCaptureGranted || WaitForExit(MacPermissions.StartScreenCaptureCheck(MacAudioHelperPath)) == 0;

    private bool ShouldClearAfterSettings(string service) =>
        _macPermissionsSentToSettings.Contains(service) && _macPermissionsCleared.Add(service);

    private void LogFromAnyThread(string line) => OnUi(() => _viewModel.AppendLog(line));

    /// <summary>
    /// Waits for the macOS prompt without freezing the window: the UI keeps running in a nested frame.
    /// Returns the helper's exit code, or null when it did not start or gave no answer in two minutes.
    /// </summary>
    private static int? WaitForExit(Process? process)
    {
        if (process == null)
        {
            return null;
        }

        using (process)
        {
            var frame = new DispatcherFrame();
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Dispatcher.UIThread.Post(() => frame.Continue = false);
            if (!process.HasExited)
            {
                // After two minutes without an answer the recording start goes on and the state is read as it is.
                var timeout = DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMinutes(2));
                Dispatcher.UIThread.PushFrame(frame);
                timeout.Dispose();
            }

            return process.HasExited ? process.ExitCode : null;
        }
    }

    /// <summary>Waits for background work without freezing the window (a nested frame, as for the prompts).</summary>
    private static void WaitFor(Task? task)
    {
        if (task == null || task.IsCompleted)
        {
            return;
        }

        var frame = new DispatcherFrame();
        task.ContinueWith(_ => Dispatcher.UIThread.Post(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.UIThread.PushFrame(frame);
    }

    private IEnumerable<Window> AllWindows() =>
        global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows
            : [this, _assistOverlayWindow, _indicatorWindow];

    /// <summary>
    /// The standard Mac app menu in Russian (UX audit 2026-11-27, №34): «О Replio», «Настройки…» ⌘, and «Скрыть» ⌘H,
    /// «Завершить Replio» ⌘Q. Avalonia's own items (English «About Avalonia», «Hide», «Quit») are turned off in Program.cs.
    /// </summary>
    private void InitializeMacAppMenu()
    {
        if (!OperatingSystem.IsMacOS() || global::Avalonia.Application.Current is not { } app)
        {
            return;
        }

        var about = new NativeMenuItem(_viewModel.L["MacMenuAbout"]);
        about.Click += (_, _) => OnUi(ShowMacAbout);
        var settings = new NativeMenuItem(_viewModel.L["MacMenuSettings"]) { Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Meta) };
        settings.Click += (_, _) => OnUi(() =>
        {
            RestoreFromTray();
            _viewModel.SelectedMainPage = "Settings";
        });
        var hide = new NativeMenuItem(_viewModel.L["MacMenuHide"]) { Gesture = new KeyGesture(Key.H, KeyModifiers.Meta) };
        hide.Click += (_, _) => OnUi(Hide);
        var quit = new NativeMenuItem(_viewModel.L["MacMenuQuit"]) { Gesture = new KeyGesture(Key.Q, KeyModifiers.Meta) };
        quit.Click += (_, _) => OnUi(ExitFromTray);

        var menu = new NativeMenu();
        menu.Items.Add(about);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settings);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(hide);
        menu.Items.Add(quit);
        NativeMenu.SetMenu(app, menu);
    }

    private void ShowMacAbout()
    {
        string text = string.Format(_viewModel.L["MacAboutText"], UpdateService.CurrentVersion.ToString(3));
        if (EchoDialog.Choose(IsVisible ? this : null, _viewModel.L["MacMenuAbout"], text, _viewModel.L["MacAboutSite"], _viewModel.L["MacAboutClose"]) == 1)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://replio.ru") { UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex)
            {
                _viewModel.AppendLog("[menu] Browser could not be opened: " + ex.Message);
            }
        }
    }

    private void RegisterHotkeys()
    {
        if (_hotkeyManager == null)
        {
            return;
        }

        _hotkeyManager.UnregisterAll();
        if (!_viewModel.TryBuildHotkeyMap(out Dictionary<int, MacHotkeyGesture> hotkeys, out List<string> errors))
        {
            ShowNotification(_viewModel.L["ErrorTitle"], string.Join(Environment.NewLine, errors), true);
            return;
        }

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

    private void RefreshLocalHotkeys()
    {
        _viewModel.TryBuildHotkeyMap(out Dictionary<int, MacHotkeyGesture> map, out _);
        _localHotkeys = map.Where(pair => !HotkeyIds.IsGlobal(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>
    /// Clear, move and tab keys while one of Replio's windows has focus. Elsewhere the same keys stay with the app in
    /// front (⌥←/→ move by word, ⌃⇧↑/↓ select).
    /// </summary>
    private void AttachLocalHotkeys(Window window) =>
        window.AddHandler(KeyDownEvent, (_, e) => OnLocalHotkey(window, e), RoutingStrategies.Tunnel);

    private void OnLocalHotkey(Window window, KeyEventArgs e)
    {
        if (_localHotkeys.Count == 0 || e.KeyModifiers == KeyModifiers.None)
        {
            return;
        }

        var parts = new List<string>();
        foreach ((KeyModifiers modifier, string name) in new[]
                 {
                     (KeyModifiers.Control, "Ctrl"), (KeyModifiers.Shift, "Shift"), (KeyModifiers.Alt, "Alt"), (KeyModifiers.Meta, "Win")
                 })
        {
            if (e.KeyModifiers.HasFlag(modifier))
            {
                parts.Add(name);
            }
        }

        parts.Add(e.Key.ToString());
        if (!MacHotkeyGesture.TryParse(string.Join('+', parts), out MacHotkeyGesture? pressed, out _) || pressed == null)
        {
            return;
        }

        foreach (var pair in _localHotkeys)
        {
            if (pair.Value.KeyCode != pressed.KeyCode || pair.Value.Modifiers != pressed.Modifiers)
            {
                continue;
            }

            if (HotkeyIds.IsTextEditing(pair.Key) && window.FocusManager?.GetFocusedElement() is TextBox)
            {
                return;
            }

            _viewModel.HandleHotkey(pair.Key);
            e.Handled = true;
            return;
        }
    }
}
