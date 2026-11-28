using System.Diagnostics;
using System.IO;
using System.Text;

namespace ReplioDesktop.Services;

public enum MicBridgeState
{
    Off,
    Starting,
    Ready,
    CableMissing,
    NoMicrophone,
    Error,
    Unsupported
}

/// <summary>
/// «Микрофон Replio для звонков»: keeps «DesktopCapture --mic-bridge» running while the setting is on (not only during a
/// recording). The call app uses «CABLE Output» all the time; the bridge feeds it with the real microphone, or with a quiet
/// room tone while the prompter key is held (<see cref="SetGate"/>). A bridge that exits is started again with a growing
/// pause. Everything here runs off the UI thread; <see cref="StateChanged"/> comes on any thread.
/// When Replio closes, the bridge's stdin closes and it quits: then «CABLE Output» is silent.
/// </summary>
public sealed class MicBridgeService : IDisposable
{
    private static readonly int[] RestartDelaysSeconds = [1, 2, 5, 10];

    private readonly object _sync = new();
    private Process? _process;
    private bool _wanted;
    private string _workingDirectory = string.Empty;
    private string _micId = string.Empty;
    private bool _gateClosed;
    private int _failures;
    private CancellationTokenSource? _restartDelay;

    public MicBridgeState State { get; private set; } = MicBridgeState.Off;

    /// <summary>The microphone in use (Ready) or what went wrong (Error).</summary>
    public string Detail { get; private set; } = string.Empty;

    /// <summary>True while the call actually gets Replio's microphone, so the prompter key can hide the voice.</summary>
    public bool IsActive => State == MicBridgeState.Ready;

    public event Action? StateChanged;

    public event Action<string>? LogLine;

    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// «CABLE Input/Output (VB-Audio Virtual Cable)»: Replio's own way into the call, so never a device to record or to
    /// choose as Replio's microphone (that would record the room tone instead of the user).
    /// </summary>
    public static bool IsReplioCable(string? deviceName) =>
        !string.IsNullOrEmpty(deviceName) && deviceName.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);

    public void Start(string workingDirectory, string micId)
    {
        lock (_sync)
        {
            _workingDirectory = workingDirectory;
            _micId = micId ?? string.Empty;
            if (_wanted)
            {
                return;
            }

            _wanted = true;
            _failures = 0;
        }

        if (!IsSupported)
        {
            SetState(MicBridgeState.Unsupported, string.Empty);
            return;
        }

        SetState(MicBridgeState.Starting, string.Empty);
        _ = Task.Run(Launch);
    }

    public void Stop()
    {
        Process? process;
        lock (_sync)
        {
            _wanted = false;
            _restartDelay?.Cancel();
            _restartDelay = null;
            process = _process;
            _process = null;
        }

        SetState(MicBridgeState.Off, string.Empty);
        if (process != null)
        {
            _ = Task.Run(() => Quit(process));
        }
    }

    /// <summary>Closed: the call hears the room tone; open: the microphone. Safe from any thread, returns at once.</summary>
    public void SetGate(bool closed)
    {
        lock (_sync)
        {
            _gateClosed = closed;
            Send(closed ? "close" : "open");
        }
    }

    /// <summary>The call hears the room tone now (the prompter key, or the set-up's check, is held).</summary>
    public bool IsGateClosed
    {
        get
        {
            lock (_sync)
            {
                return _gateClosed;
            }
        }
    }

    public void SetMicrophone(string id)
    {
        lock (_sync)
        {
            _micId = id ?? string.Empty;
            Send("mic " + _micId.Replace("\r", string.Empty).Replace("\n", string.Empty));
        }
    }

    public void Dispose() => Stop();

    private void Launch()
    {
        string? exe;
        string arguments;
        lock (_sync)
        {
            if (!_wanted || _process != null)
            {
                return;
            }

            exe = CaptureOrchestratorService.FindCaptureExecutable(_workingDirectory);
            arguments = "--mic-bridge" +
                (_micId.Length > 0 ? " --mic-device \"" + _micId.Replace("\"", string.Empty) + "\"" : string.Empty) +
                (_gateClosed ? " --bridge-gate closed" : string.Empty);
        }

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe ?? "dotnet",
                Arguments = exe != null ? arguments : PlatformPaths.CaptureDotnetRunPrefix + arguments,
                WorkingDirectory = _workingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };
        process.StartInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                OnLine(e.Data.Trim());
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                LogLine?.Invoke("[bridge] " + e.Data.Trim());
            }
        };
        process.Exited += (_, _) => OnExited(process);

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            process.Dispose();
            LogLine?.Invoke("[bridge] Start failed: " + ex.Message);
            SetState(MicBridgeState.Error, ex.Message);
            ScheduleRestart();
            return;
        }

        bool keep;
        lock (_sync)
        {
            keep = _wanted;
            if (keep)
            {
                _process = process;
                // A gate closed while the bridge was starting is applied now.
                if (_gateClosed)
                {
                    Send("close");
                }
            }
        }

        if (!keep)
        {
            Quit(process);
            return;
        }

        LogLine?.Invoke("[bridge] Started.");
    }

    private void OnLine(string line)
    {
        if (line.StartsWith("[bridge-ready]", StringComparison.Ordinal))
        {
            lock (_sync)
            {
                _failures = 0;
            }

            string text = line["[bridge-ready]".Length..].Trim();
            int arrow = text.IndexOf(" → ", StringComparison.Ordinal);
            string mic = arrow > 0 ? text[..arrow] : text;
            LogLine?.Invoke("[bridge] Ready: " + text);
            SetState(MicBridgeState.Ready, mic);
        }
        else if (line.StartsWith("[bridge-missing]", StringComparison.Ordinal))
        {
            LogLine?.Invoke("[bridge] VB-CABLE not found.");
            SetState(MicBridgeState.CableMissing, string.Empty);
        }
        else if (line.StartsWith("[bridge-nomic]", StringComparison.Ordinal))
        {
            LogLine?.Invoke("[bridge] No microphone: the cable gets the room tone.");
            SetState(MicBridgeState.NoMicrophone, string.Empty);
        }
        else if (line.StartsWith("[bridge-error]", StringComparison.Ordinal))
        {
            string text = line["[bridge-error]".Length..].Trim();
            LogLine?.Invoke("[bridge] " + text);
            // A failed device is reopened by the bridge itself: say so only when nothing works.
            if (State != MicBridgeState.Ready)
            {
                SetState(MicBridgeState.Error, text);
            }
        }
        else
        {
            LogLine?.Invoke("[bridge] " + line);
        }
    }

    private void OnExited(Process process)
    {
        bool restart;
        lock (_sync)
        {
            restart = _wanted && ReferenceEquals(_process, process);
            if (ReferenceEquals(_process, process))
            {
                _process = null;
            }
        }

        int code = -1;
        try
        {
            code = process.ExitCode;
        }
        catch (Exception)
        {
        }

        process.Dispose();
        if (!restart)
        {
            return;
        }

        LogLine?.Invoke("[bridge] Exited with code " + code + ", restarting.");
        SetState(MicBridgeState.Error, "exit " + code);
        ScheduleRestart();
    }

    private void ScheduleRestart()
    {
        CancellationTokenSource delay;
        int seconds;
        lock (_sync)
        {
            if (!_wanted)
            {
                return;
            }

            seconds = RestartDelaysSeconds[Math.Min(_failures, RestartDelaysSeconds.Length - 1)];
            _failures++;
            _restartDelay?.Cancel();
            delay = _restartDelay = new CancellationTokenSource();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), delay.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            SetState(MicBridgeState.Starting, string.Empty);
            Launch();
        });
    }

    /// <summary>Under _sync.</summary>
    private void Send(string command)
    {
        Process? process = _process;
        if (process == null)
        {
            return;
        }

        try
        {
            process.StandardInput.WriteLine(command);
            process.StandardInput.Flush();
        }
        catch (Exception ex)
        {
            LogLine?.Invoke("[bridge] Command failed: " + ex.Message);
        }
    }

    /// <summary>An empty line asks the bridge to stop; it is killed if it does not within two seconds.</summary>
    private static void Quit(Process process)
    {
        try
        {
            process.StandardInput.WriteLine();
            process.StandardInput.Close();
            if (!process.WaitForExit(2000))
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }
        }
    }

    private void SetState(MicBridgeState state, string detail)
    {
        if (State == state && Detail == detail)
        {
            return;
        }

        State = state;
        Detail = detail;
        StateChanged?.Invoke();
    }
}
