using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ReplioDesktop.Services;
using ReplioDesktop.ViewModels;

namespace ReplioDesktop.Views;

/// <summary>
/// «Микрофон Replio для звонков» (Windows): why → install VB-CABLE → choose «CABLE Output» in the call → check → done.
/// Replio notices VB-CABLE itself (the device list every 2 s) and turns «Микрофон Replio» on; the step «waiting for
/// VB-CABLE» is remembered, so after a restart the set-up opens on it again. The check listens to the microphone and to
/// «CABLE Output» (DesktopCapture «--meter --meter-cable») while the prompter key closes the bridge's gate.
/// </summary>
public partial class MicSetupWindow : Window
{
    private readonly MicSetupViewModel _model;

    public MicSetupWindow(MainViewModel viewModel, int resumeStep)
    {
        InitializeComponent();
        _model = new MicSetupViewModel(viewModel, Dispatcher, Close);
        DataContext = _model;
        ScreenShareProtection.Track(this);
        _model.Start(resumeStep);
        Closed += (_, _) => _model.Dispose();
    }

    private void Window_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}

public enum MicSetupStep
{
    Why = 0,
    Install = 1,
    Call = 2,
    Check = 3,
    Done = 4
}

public sealed class MicSetupViewModel : ObservableObject, IDisposable
{
    private static readonly Brush WaitingBrush = Frozen("#F5C451");
    private static readonly Brush DoneBrush = Frozen("#5EF0C1");
    private static readonly Brush QuietBrush = Frozen("#8A96A8");
    private const double BarWidth = 380;

    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher;
    private readonly Action _close;
    private readonly DispatcherTimer _devicesTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private MicSetupStep _step;
    private DateTime _waitingSince = DateTime.UtcNow;
    private bool _listing;
    private bool _cableInstalled;
    private bool _renderIsCable;
    private bool _captureIsCable;
    private double _micLevel;
    private double _callLevel;
    private int _openSeen;
    private int _closedSeen;
    private bool _checkPassed;
    private Process? _meter;
    private bool _disposed;

    public MicSetupViewModel(MainViewModel main, Dispatcher dispatcher, Action close)
    {
        _main = main;
        _dispatcher = dispatcher;
        _close = close;
        L = main.L;
        PrimaryCommand = new RelayCommand(OnPrimary, () => CanPrimary);
        SecondaryCommand = new RelayCommand(OnSecondary);
        CloseCommand = new RelayCommand(() => Finish(_step == MicSetupStep.Install ? MicSetupStep.Install : MicSetupStep.Why));
        DownloadCommand = new RelayCommand(() => Open("https://vb-audio.com/Cable/"));
        OpenSoundSettingsCommand = new RelayCommand(() => Open("ms-settings:sound"));
        _devicesTimer.Tick += async (_, _) => await CheckDevicesAsync();
    }

    public LocalizationService L { get; }

    public RelayCommand PrimaryCommand { get; }
    public RelayCommand SecondaryCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand DownloadCommand { get; }
    public RelayCommand OpenSoundSettingsCommand { get; }

    public string WindowTitle => L["MicSetupTitle"];

    public bool IsWhy => _step == MicSetupStep.Why;
    public bool IsInstall => _step == MicSetupStep.Install;
    public bool IsCall => _step == MicSetupStep.Call;
    public bool IsCheck => _step == MicSetupStep.Check;
    public bool IsDone => _step == MicSetupStep.Done;

    public string StepLabel => _step is MicSetupStep.Install or MicSetupStep.Call or MicSetupStep.Check
        ? string.Format(L["MicSetupStepOf"], (int)_step, 3)
        : string.Empty;

    public bool HasStepLabel => StepLabel.Length > 0;

    public string Title => _step switch
    {
        MicSetupStep.Install => L["MicSetupInstallTitle"],
        MicSetupStep.Call => L["MicSetupCallTitle"],
        MicSetupStep.Check => L["MicSetupCheckTitle"],
        MicSetupStep.Done => L["MicSetupDoneTitle"],
        _ => L["MicSetupTitle"]
    };

    /// <summary>The key the user holds, in the words of Settings («правый Ctrl»).</summary>
    private string KeyName
    {
        get
        {
            string title = _main.SelectedPrompterKey?.Title ?? "Ctrl";
            return title.Length > 1 && char.IsLetter(title[0]) && title[0] > 'z' ? char.ToLowerInvariant(title[0]) + title[1..] : title;
        }
    }

    public string WhyText => string.Format(L["MicSetupWhyText"], KeyName);

    public string CheckText => string.Format(L["MicSetupCheckText"], KeyName);

    public string InstallStatus => _cableInstalled ? L["MicSetupInstalled"] : L["MicSetupWaiting"];

    public Brush StatusDotBrush => _cableInstalled ? DoneBrush : WaitingBrush;

    /// <summary>Two minutes without VB-CABLE: «Не появился? Перезагрузите компьютер…».</summary>
    public bool ShowRebootHint => !_cableInstalled && DateTime.UtcNow - _waitingSince > TimeSpan.FromMinutes(2);

    /// <summary>Windows made VB-CABLE the speakers: the user would not hear the other side.</summary>
    public bool RenderIsCable => _cableInstalled && _renderIsCable;

    public bool CaptureIsCable => _cableInstalled && _captureIsCable;

    public double MicBarWidth => BarWidth * Scale(_micLevel);

    public double CallBarWidth => BarWidth * Scale(_callLevel);

    public Brush CallBarBrush => _main.IsMicGateClosed ? QuietBrush : DoneBrush;

    public string CheckStatus => _checkPassed ? L["MicSetupCheckPassed"]
        : !_main.IsMicBridgeReady ? _main.MicBridgeStatusText.Length > 0 ? _main.MicBridgeStatusText : L["MicBridgeStarting"]
        : _openSeen < 3 ? L["MicSetupCheckSpeak"]
        : L["MicSetupCheckHold"];

    public Brush CheckDotBrush => _checkPassed ? DoneBrush : WaitingBrush;

    public string PrimaryText => _step switch
    {
        MicSetupStep.Why => L["MicSetupSetUp"],
        MicSetupStep.Check => L["MicSetupFinish"],
        MicSetupStep.Done => L["DialogClose"],
        _ => L["MicSetupNext"]
    };

    public string SecondaryText => _step == MicSetupStep.Why ? L["MicSetupNotNow"] : L["MicSetupBack"];

    public bool HasSecondary => _step is MicSetupStep.Why or MicSetupStep.Call or MicSetupStep.Check;

    private bool CanPrimary => _step switch
    {
        MicSetupStep.Install => _cableInstalled && !_renderIsCable,
        MicSetupStep.Check => _checkPassed,
        _ => true
    };

    public void Start(int resumeStep)
    {
        _ = CheckDevicesAsync();
        Go(resumeStep == (int)MicSetupStep.Install ? MicSetupStep.Install : MicSetupStep.Why);
    }

    private void OnPrimary()
    {
        switch (_step)
        {
            case MicSetupStep.Why:
                Go(_cableInstalled ? MicSetupStep.Call : MicSetupStep.Install);
                break;
            case MicSetupStep.Install:
                Go(MicSetupStep.Call);
                break;
            case MicSetupStep.Call:
                Go(MicSetupStep.Check);
                break;
            case MicSetupStep.Check:
                Go(MicSetupStep.Done);
                break;
            default:
                Finish(MicSetupStep.Done);
                break;
        }
    }

    private void OnSecondary()
    {
        switch (_step)
        {
            case MicSetupStep.Why:
                Finish(MicSetupStep.Why);
                break;
            case MicSetupStep.Call:
                Go(_cableInstalled ? MicSetupStep.Why : MicSetupStep.Install);
                break;
            case MicSetupStep.Check:
                Go(MicSetupStep.Call);
                break;
        }
    }

    private void Go(MicSetupStep step)
    {
        if (_step == MicSetupStep.Check && step != MicSetupStep.Check)
        {
            StopCheck();
        }

        _step = step;
        // Only «waiting for VB-CABLE» is reopened after a restart.
        _main.MicSetupStep = step == MicSetupStep.Install ? (int)MicSetupStep.Install : 0;
        if (step == MicSetupStep.Install)
        {
            _waitingSince = DateTime.UtcNow;
            _devicesTimer.Start();
        }
        else
        {
            _devicesTimer.Stop();
        }

        if (step == MicSetupStep.Check)
        {
            StartCheck();
        }

        Refresh();
    }

    /// <summary>Closed: the step to remember (only «waiting for VB-CABLE» comes back after a restart).</summary>
    private void Finish(MicSetupStep remember)
    {
        _main.MicSetupStep = remember == MicSetupStep.Install && !_cableInstalled ? (int)MicSetupStep.Install : 0;
        _close();
    }

    private async Task CheckDevicesAsync()
    {
        if (_listing || _disposed)
        {
            return;
        }

        _listing = true;
        try
        {
            string directory = _main.CaptureDirectoryForTools;
            IReadOnlyList<AudioDeviceInfo> devices = await Task.Run(() => AudioDeviceCatalog.ListAsync(directory));
            if (devices.Count == 0)
            {
                return;
            }

            bool installed = devices.Any(d => MicBridgeService.IsReplioCable(d.Name));
            _renderIsCable = devices.Any(d => !d.IsInput && d.IsDefault && MicBridgeService.IsReplioCable(d.Name));
            _captureIsCable = devices.Any(d => d.IsInput && d.IsDefault && MicBridgeService.IsReplioCable(d.Name));
            if (installed && !_cableInstalled)
            {
                _main.OnMicSetupCableInstalled();
                _main.AppendLog("[bridge] Set-up: VB-CABLE found, «Микрофон Replio» on.");
            }

            _cableInstalled = installed;
        }
        catch (Exception ex)
        {
            _main.AppendLog("[bridge] Set-up: devices not listed: " + ex.Message);
        }
        finally
        {
            _listing = false;
            Refresh();
        }
    }

    // ---------- the check ----------

    private void StartCheck()
    {
        _openSeen = 0;
        _closedSeen = 0;
        _checkPassed = false;
        _main.SetMicTest(true);
        StartMeter();
    }

    private void StopCheck()
    {
        _main.SetMicTest(false);
        Process? meter = _meter;
        _meter = null;
        if (meter != null)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    meter.StandardInput.WriteLine();
                    if (!meter.WaitForExit(2000))
                    {
                        meter.Kill();
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    meter.Dispose();
                }
            });
        }

        _micLevel = _callLevel = 0;
    }

    private void StartMeter()
    {
        string directory = _main.CaptureDirectoryForTools;
        string micId = _main.MicDeviceIdForTools;
        _ = Task.Run(() =>
        {
            string? exe = CaptureOrchestratorService.FindCaptureExecutable(directory);
            string arguments = "--meter 120 --meter-cable" + (micId.Length > 0 ? " --mic-device \"" + micId + "\"" : string.Empty);
            var start = new ProcessStartInfo
            {
                FileName = exe ?? "dotnet",
                Arguments = exe != null ? arguments : PlatformPaths.CaptureDotnetRunPrefix + arguments,
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            Process? process;
            try
            {
                process = Process.Start(start);
            }
            catch (Exception ex)
            {
                _dispatcher.BeginInvoke(() => _main.AppendLog("[bridge] Set-up: the check did not start: " + ex.Message));
                return;
            }

            if (process == null)
            {
                return;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (_step != MicSetupStep.Check || _disposed)
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                    }

                    return;
                }

                _meter = process;
            });
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null && e.Data.StartsWith("[level] ", StringComparison.Ordinal))
                {
                    double cable = Value(e.Data, "cable=");
                    double mic = Value(e.Data, "mic=");
                    _dispatcher.BeginInvoke(() => OnLevels(mic, cable));
                }
            };
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => _dispatcher.BeginInvoke(() =>
            {
                // The meter stops after two minutes: the check goes on with a new one.
                if (ReferenceEquals(_meter, process) && _step == MicSetupStep.Check && !_disposed)
                {
                    _meter = null;
                    StartMeter();
                }
            });
            process.BeginOutputReadLine();
        });
    }

    private void OnLevels(double mic, double call)
    {
        _micLevel = mic;
        _callLevel = call;
        bool speaking = mic > 0.03;
        if (speaking && !_main.IsMicGateClosed && call > 0.02)
        {
            _openSeen++;
        }
        else if (speaking && _main.IsMicGateClosed && call < 0.012)
        {
            _closedSeen++;
        }

        if (!_checkPassed && _openSeen >= 3 && _closedSeen >= 3)
        {
            _checkPassed = true;
            _main.AppendLog("[bridge] Set-up: the check passed (voice through, quiet while the key is held).");
        }

        OnPropertyChanged(nameof(MicBarWidth));
        OnPropertyChanged(nameof(CallBarWidth));
        OnPropertyChanged(nameof(CallBarBrush));
        OnPropertyChanged(nameof(CheckStatus));
        OnPropertyChanged(nameof(CheckDotBrush));
        PrimaryCommand.RaiseCanExecuteChanged();
    }

    private static double Value(string line, string name)
    {
        int at = line.IndexOf(name, StringComparison.Ordinal);
        if (at < 0)
        {
            return 0;
        }

        at += name.Length;
        int end = line.IndexOf(' ', at);
        string text = end < 0 ? line[at..] : line[at..end];
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0;
    }

    /// <summary>A peak of 0–1 on a −60…0 dB scale, so a quiet room still moves the bar a little.</summary>
    private static double Scale(double peak) =>
        peak <= 0.001 ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1);

    private void Refresh()
    {
        foreach (string name in new[]
        {
            nameof(IsWhy), nameof(IsInstall), nameof(IsCall), nameof(IsCheck), nameof(IsDone), nameof(StepLabel), nameof(HasStepLabel),
            nameof(Title), nameof(WhyText), nameof(CheckText), nameof(InstallStatus), nameof(StatusDotBrush), nameof(ShowRebootHint),
            nameof(RenderIsCable), nameof(CaptureIsCable), nameof(PrimaryText), nameof(SecondaryText), nameof(HasSecondary),
            nameof(CheckStatus), nameof(CheckDotBrush), nameof(MicBarWidth), nameof(CallBarWidth)
        })
        {
            OnPropertyChanged(name);
        }

        PrimaryCommand.RaiseCanExecuteChanged();
    }

    private void Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            _main.AppendLog("[bridge] Set-up: could not open " + url + ": " + ex.Message);
        }
    }

    private static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _devicesTimer.Stop();
        StopCheck();
    }
}
