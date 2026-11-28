using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ReplioDesktop.Services;

public class CaptureOrchestratorService
{
    private Process? _process;

    private const string SttApiKeyEnvironmentVariable = "REPLIO_STT_API_KEY";

    private static readonly Regex StatsRegex = new(
        @"system\.avg=(?<sysAvg>[0-9\.,]+)KB/s.*system\.peak=(?<sysPeak>[0-9\.,]+).*mic\.avg=(?<micAvg>[0-9\.,]+)KB/s.*mic\.peak=(?<micPeak>[0-9\.,]+)(?:.*stt\.queue=(?<sttQueue>\d+))?(?:.*stt\.lag=(?<sttLag>[0-9\.,]+)s)?(?:.*stt\.cost=(?<sttCost>[0-9\.,]+))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LevelRegex = new(
        @"^\[level\]\s+system=(?<s>[0-9.]+)\s+mic=(?<m>[0-9.]+)",
        RegexOptions.Compiled);

    private static readonly Regex SttRegex = new(
        @"^\[stt\]\[(?<source>system|mic)\]\s*(?:\[t=(?<at>[0-9.]+)(?:\+(?<len>[0-9.]+))?\]\s*)?(?<text>.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public event EventHandler<string>? LogLine;
    public event EventHandler<CaptureStats>? StatsUpdated;

    /// <summary>Live levels (system, mic), 0–1, about 8 times a second while recording.</summary>
    public event Action<double, double>? LevelUpdated;
    public event EventHandler<TranscriptLine>? TranscriptReceived;
    public event EventHandler<bool>? RunningStateChanged;

    /// <summary>«[audio] seconds=…»: the meeting's sound files are complete (DesktopCapture, at the end of a recording).</summary>
    public event Action<double>? AudioSaved;

    /// <summary>
    /// The prompter phrase: «[prompter] text», «[prompter-empty]», «[prompter-error] …» (DesktopCapture, after «prompter stop»).
    /// Raised on the reader thread; the phrase itself is never written to the log.
    /// </summary>
    public event Action<string>? PrompterLine;

    private readonly object _stdinLock = new();

    public bool IsRunning
    {
        get
        {
            try
            {
                return _process != null && !_process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    public void Start(CaptureStartOptions options)
    {
        if (IsRunning)
        {
            return;
        }

        string captureArgs = BuildCaptureArguments(options);
        string? captureExe = FindCaptureExecutable(options.WorkingDirectory);
        bool useBuiltExecutable = captureExe != null;
        string fileName = captureExe ?? "dotnet";
        string args = useBuiltExecutable ? captureArgs : PlatformPaths.CaptureDotnetRunPrefix + captureArgs;

        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                WorkingDirectory = options.WorkingDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                // Commands («mic …», «prompter start») go without a BOM, which would spoil the first one.
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };
        _process.StartInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        if (options.UseApiStt)
        {
            // Passed through the environment so the key never shows up in the process command line.
            _process.StartInfo.Environment[SttApiKeyEnvironmentVariable] = options.SttApiKey;
            _process.StartInfo.Environment["REPLIO_STT_HEADERS"] = options.SttExtraHeaders;
        }
        LogLine?.Invoke(this, useBuiltExecutable
            ? "[service] Starting DesktopCapture executable."
            : "[service] Starting DesktopCapture via dotnet run.");

        _process.OutputDataReceived += (_, eventArgs) =>
        {
            if (!string.IsNullOrWhiteSpace(eventArgs.Data))
            {
                HandleLine(eventArgs.Data);
            }
        };
        _process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (!string.IsNullOrWhiteSpace(eventArgs.Data))
            {
                HandleLine("[stderr] " + eventArgs.Data);
            }
        };
        _process.Exited += (sender, _) =>
        {
            RunningStateChanged?.Invoke(this, false);
            LogLine?.Invoke(this, "[service] Capture process exited.");
            if (sender is Process exited)
            {
                exited.Dispose();
            }
        };

        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        RunningStateChanged?.Invoke(this, true);
    }

    /// <summary>Installed copy: DesktopCapture next to the app. Source checkout: the built exe; null means «dotnet run».</summary>
    public static string? FindCaptureExecutable(string workingDirectory) => new[]
    {
        Path.Combine(workingDirectory, PlatformPaths.CaptureExecutableName),
        Path.Combine(workingDirectory, "bin", "Debug", PlatformPaths.CaptureTargetFramework, PlatformPaths.CaptureExecutableName),
        Path.Combine(workingDirectory, "bin", "Release", PlatformPaths.CaptureTargetFramework, PlatformPaths.CaptureExecutableName)
    }.FirstOrDefault(File.Exists);

    /// <summary>
    /// Another microphone («mic») or output device («system») during the recording: DesktopCapture opens it and keeps
    /// the same chunks and session. An empty id means the system default.
    /// </summary>
    public void SwitchDevice(string kind, string id)
    {
        // Outside a recording there is nothing to switch: the next recording starts with the device from Settings.
        SendCommand(kind + " " + (id ?? string.Empty).Replace("\n", string.Empty).Replace("\r", string.Empty));
    }

    /// <summary>
    /// One line to DesktopCapture's stdin («prompter start» and the like). Safe from any thread: the prompter key arrives
    /// on its own thread and must not wait for the UI. False when no recording runs or the pipe is gone.
    /// </summary>
    public bool SendCommand(string command)
    {
        Process? process = _process;
        if (!IsRunning || process == null || string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        try
        {
            lock (_stdinLock)
            {
                process.StandardInput.WriteLine(command);
                process.StandardInput.Flush();
            }

            return true;
        }
        catch (Exception ex)
        {
            LogLine?.Invoke(this, "[service] Command to capture failed: " + ex.Message);
            return false;
        }
    }

    public void Stop()
    {
        Process? process = _process;
        if (!IsRunning || process == null)
        {
            return;
        }

        try
        {
            // DesktopCapture stops on Enter: it drains the STT queue and removes its temp files.
            lock (_stdinLock)
            {
                process.StandardInput.WriteLine();
                process.StandardInput.Flush();
            }
        }
        catch (Exception ex)
        {
            LogLine?.Invoke(this, "[service] Graceful stop failed: " + ex.Message);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    LogLine?.Invoke(this, "[service] Stop failed: " + ex.Message);
                }
            }
            catch (InvalidOperationException)
            {
                // Process already exited and was disposed.
            }
        });
    }

    public void Kill()
    {
        try
        {
            if (IsRunning)
            {
                _process?.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            LogLine?.Invoke(this, "[service] Kill failed: " + ex.Message);
        }
    }

    private void HandleLine(string line)
    {
        if (line.StartsWith("[level]", StringComparison.Ordinal))
        {
            // Many lines a second: parsed, never logged.
            Match level = LevelRegex.Match(line);
            if (level.Success)
            {
                LevelUpdated?.Invoke(ParseDouble(level.Groups["s"].Value), ParseDouble(level.Groups["m"].Value));
            }

            return;
        }

        if (line.StartsWith("[prompter", StringComparison.Ordinal))
        {
            if (line.StartsWith("[prompter-error]", StringComparison.Ordinal))
            {
                LogLine?.Invoke(this, line);
            }

            PrompterLine?.Invoke(line);
            return;
        }

        var statsMatch = StatsRegex.Match(line);
        if (statsMatch.Success)
        {
            // Stats arrive every second: they are parsed, not logged.
            StatsUpdated?.Invoke(
                this,
                new CaptureStats
                {
                    SystemAverageKb = ParseDouble(statsMatch.Groups["sysAvg"].Value),
                    SystemPeak = ParseDouble(statsMatch.Groups["sysPeak"].Value),
                    MicAverageKb = ParseDouble(statsMatch.Groups["micAvg"].Value),
                    MicPeak = ParseDouble(statsMatch.Groups["micPeak"].Value),
                    SttQueueLength = statsMatch.Groups["sttQueue"].Success ? (int)ParseDouble(statsMatch.Groups["sttQueue"].Value) : 0,
                    SttLagSeconds = statsMatch.Groups["sttLag"].Success ? ParseDouble(statsMatch.Groups["sttLag"].Value) : 0,
                    SttCostRub = statsMatch.Groups["sttCost"].Success ? ParseDouble(statsMatch.Groups["sttCost"].Value) : 0
                });
            return;
        }

        if (line.StartsWith("[audio] seconds=", StringComparison.Ordinal))
        {
            AudioSaved?.Invoke(ParseDouble(line["[audio] seconds=".Length..]));
            LogLine?.Invoke(this, line);
            return;
        }

        var sttMatch = SttRegex.Match(line);
        if (!sttMatch.Success)
        {
            LogLine?.Invoke(this, line);
        }
        else
        {
            string sourceRaw = sttMatch.Groups["source"].Value.ToLowerInvariant();
            string text = sttMatch.Groups["text"].Value.Trim();
            string cleanedText = TranscriptTextPipeline.CleanRecognizedText(text);
            string sourceSpeaker = sourceRaw == "system" ? "SYSTEM" : "MIC";
            if (!string.IsNullOrWhiteSpace(cleanedText))
            {
                TranscriptSource source = sourceRaw == "system" ? TranscriptSource.System : TranscriptSource.Mic;
                string formatted = TranscriptTextPipeline.BuildFormattedLine(source, cleanedText);
                TranscriptReceived?.Invoke(
                    this,
                    new TranscriptLine
                    {
                        Source = source,
                        RawText = text,
                        SpeakerName = sourceSpeaker,
                        Text = cleanedText,
                        FormattedText = formatted,
                        SummaryReadyText = TranscriptTextPipeline.BuildSummaryReadyText(sourceSpeaker, cleanedText),
                        Timestamp = DateTime.Now,
                        AudioAt = sttMatch.Groups["at"].Success ? ParseDouble(sttMatch.Groups["at"].Value) : null,
                        AudioLength = sttMatch.Groups["len"].Success ? ParseDouble(sttMatch.Groups["len"].Value) : null
                    });
            }
        }
    }

    private static string BuildCaptureArguments(CaptureStartOptions options)
    {
        var args = new List<string>
        {
            "--chunk-seconds " + options.ChunkSeconds,
            "--max-chunk-seconds " + options.MaxChunkSeconds,
            "--lang " + options.Language,
            "--silence-threshold " + options.SilenceThreshold.ToString("0.####", CultureInfo.InvariantCulture),
            "--max-stt-lag " + options.MaxSttLagSeconds
        };

        if (!string.IsNullOrWhiteSpace(options.SttDir))
        {
            args.Add("--stt-dir " + Quote(options.SttDir));
        }

        if (options.KeepChunks)
        {
            args.Add("--keep-chunks");
        }

        if (!string.IsNullOrWhiteSpace(options.AudioOutBase))
        {
            args.Add("--audio-out " + Quote(options.AudioOutBase));
        }

        if (!string.IsNullOrWhiteSpace(options.MicDevice))
        {
            args.Add("--mic-device " + Quote(options.MicDevice));
        }

        if (!string.IsNullOrWhiteSpace(options.SystemDevice))
        {
            args.Add("--system-device " + Quote(options.SystemDevice));
        }

        bool hasLocalWhisper = !string.IsNullOrWhiteSpace(options.WhisperBin) &&
            !string.IsNullOrWhiteSpace(options.WhisperModel);
        if (hasLocalWhisper)
        {
            args.Add("--whisper-bin " + Quote(options.WhisperBin));
            args.Add("--whisper-model " + Quote(options.WhisperModel));
        }

        string glossary = string.Join(", ", (options.SttGlossary ?? string.Empty)
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (glossary.Length > 0)
        {
            args.Add("--stt-glossary " + Quote(glossary));
        }

        if (options.UseApiStt)
        {
            args.Add("--stt-provider api");
            args.Add("--stt-api-url " + Quote(options.SttApiUrl));
            args.Add("--stt-api-model " + Quote(options.SttApiModel));
            if (!string.IsNullOrWhiteSpace(options.PrompterSttModel))
            {
                args.Add("--prompter-stt-model " + Quote(options.PrompterSttModel));
            }

            if (options.PrompterPurposeHeader)
            {
                args.Add("--prompter-purpose");
            }
        }

        return string.Join(" ", args);
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", string.Empty) + "\"";
    }

    private static double ParseDouble(string value)
    {
        string normalized = value.Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
            ? parsed
            : 0d;
    }
}

public class CaptureStartOptions
{
    public string WorkingDirectory { get; set; } = string.Empty;
    public string WhisperBin { get; set; } = string.Empty;
    public string WhisperModel { get; set; } = string.Empty;
    public string SttDir { get; set; } = string.Empty;
    public int ChunkSeconds { get; set; } = 5;
    public int MaxChunkSeconds { get; set; } = 10;
    public string Language { get; set; } = "ru";
    public double SilenceThreshold { get; set; } = 0.004;
    public int MaxSttLagSeconds { get; set; } = 60;
    public bool KeepChunks { get; set; }

    /// <summary>The meeting's sound for the player: «&lt;base&gt;.mic.ogg» and «&lt;base&gt;.system.ogg»; empty = not kept.</summary>
    public string AudioOutBase { get; set; } = string.Empty;
    public bool UseApiStt { get; set; }
    public string SttApiUrl { get; set; } = string.Empty;
    public string SttApiModel { get; set; } = string.Empty;
    public string SttApiKey { get; set; } = string.Empty;

    /// <summary>«Name=Value;Name=Value» headers for the Replio gateway (device, app, session).</summary>
    public string SttExtraHeaders { get; set; } = string.Empty;
    public string SttGlossary { get; set; } = string.Empty;

    /// <summary>
    /// A faster speech model for the prompter phrase (the gateway's «replio-speech», whisper-turbo: ~2.3 s instead of
    /// ~3–5 s for «replio-speech-pro»); empty = the same model as the live recognition.
    /// </summary>
    public string PrompterSttModel { get; set; } = string.Empty;

    /// <summary>The prompter phrase goes to the Replio gateway with «X-Replio-Purpose: prompter» (only that request does).</summary>
    public bool PrompterPurposeHeader { get; set; }

    /// <summary>Devices chosen in Settings; empty = as in the system.</summary>
    public string MicDevice { get; set; } = string.Empty;
    public string SystemDevice { get; set; } = string.Empty;
}

public class CaptureStats
{
    public double SystemAverageKb { get; set; }
    public double SystemPeak { get; set; }
    public double MicAverageKb { get; set; }
    public double MicPeak { get; set; }
    public int SttQueueLength { get; set; }
    public double SttLagSeconds { get; set; }

    /// <summary>Cumulative API transcription cost of the current capture process, RUB.</summary>
    public double SttCostRub { get; set; }
}

public class TranscriptLine
{
    public TranscriptSource Source { get; set; }
    public string SpeakerName { get; set; } = string.Empty;
    public string RawText { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string FormattedText { get; set; } = string.Empty;
    public string SummaryReadyText { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }

    /// <summary>Where the line starts in the meeting's kept sound, seconds; null when unknown.</summary>
    public double? AudioAt { get; set; }

    /// <summary>Length of the line's sound, seconds (with <see cref="AudioAt"/>; «Кто говорит» finds its voice by them).</summary>
    public double? AudioLength { get; set; }
}

public enum TranscriptSource
{
    System,
    Mic
}
