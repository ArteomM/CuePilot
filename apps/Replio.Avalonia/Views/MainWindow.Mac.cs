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

    private void InitializeMacIntegration(AppSettings settings)
    {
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
    /// Screen &amp; System Audio Recording is needed for the other side of the call; macOS applies it after a restart.
    /// </summary>
    private bool CheckMacPermissions()
    {
        if (MacPermissions.Microphone == MacPermissions.MicrophoneState.NotDetermined)
        {
            WaitForExit(MacPermissions.StartMicrophoneRequest(Path.Combine(AppContext.BaseDirectory, "replio-audio")));
        }

        if (MacPermissions.Microphone is MacPermissions.MicrophoneState.Denied or MacPermissions.MicrophoneState.Restricted)
        {
            _viewModel.AppendLog("[permissions] Microphone access is off.");
            if (EchoDialog.Ask(this, _viewModel.L, _viewModel.L["MacPermissionsTitle"], _viewModel.L["MacPermissionMicDenied"], _viewModel.L["MacPermissionOpenSettings"]))
            {
                MacPermissions.OpenMicrophoneSettings();
            }

            return false;
        }

        if (!MacPermissions.ScreenCaptureGranted)
        {
            _viewModel.AppendLog("[permissions] Screen & System Audio Recording is off.");
            // The first request shows the system prompt and adds Replio to the list in System Settings.
            MacPermissions.RequestScreenCapture();
            if (EchoDialog.Ask(this, _viewModel.L, _viewModel.L["MacPermissionsTitle"], _viewModel.L["MacPermissionScreenDenied"], _viewModel.L["MacPermissionOpenSettings"]))
            {
                MacPermissions.OpenScreenCaptureSettings();
            }

            return false;
        }

        return true;
    }

    /// <summary>Waits for the macOS prompt without freezing the window: the UI keeps running in a nested frame.</summary>
    private static void WaitForExit(Process? process)
    {
        if (process == null)
        {
            return;
        }

        using (process)
        {
            var frame = new DispatcherFrame();
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Dispatcher.UIThread.Post(() => frame.Continue = false);
            if (process.HasExited)
            {
                return;
            }

            // After two minutes without an answer the recording start goes on and the state is read as it is.
            var timeout = DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMinutes(2));
            Dispatcher.UIThread.PushFrame(frame);
            timeout.Dispose();
        }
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
