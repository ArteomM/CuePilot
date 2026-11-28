using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ReplioDesktop.Services;

/// <summary>
/// «Кто говорит» on a computer: DesktopCapture <c>--separate-voices</c> in a process of its own (below normal priority,
/// half of the cores), so the voice models' memory goes away with it and a recording meanwhile keeps its speed.
/// </summary>
public sealed class VoiceSeparationProcess : IVoiceSeparator
{
    private static readonly Regex VoiceLine = new(@"^\[voice\]\s+(?<start>[\d.]+)\s+(?<end>[\d.]+)\s+(?<n>\d+)", RegexOptions.Compiled);
    private static readonly Regex ProgressLine = new(@"^\[voices-progress\]\s+(?<done>[\d.]+)\s+(?<total>[\d.]+)", RegexOptions.Compiled);

    private readonly string _captureDirectory;

    public VoiceSeparationProcess(string captureDirectory)
    {
        _captureDirectory = captureDirectory;
    }

    public async Task<IReadOnlyList<VoiceStretch>> SeparateAsync(
        string soundPath,
        int speakers,
        IProgress<double>? progress,
        Action<string>? log,
        CancellationToken token)
    {
        string? executable = CaptureOrchestratorService.FindCaptureExecutable(_captureDirectory);
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable ?? "dotnet",
                WorkingDirectory = _captureDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            }
        };
        if (executable == null)
        {
            foreach (string part in PlatformPaths.CaptureDotnetRunPrefix.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                process.StartInfo.ArgumentList.Add(part);
            }
        }

        process.StartInfo.ArgumentList.Add("--separate-voices");
        process.StartInfo.ArgumentList.Add(soundPath);
        process.StartInfo.ArgumentList.Add("--voice-models");
        process.StartInfo.ArgumentList.Add(VoiceModels.Folder);
        if (speakers > 0)
        {
            process.StartInfo.ArgumentList.Add("--voices");
            process.StartInfo.ArgumentList.Add(speakers.ToString(CultureInfo.InvariantCulture));
        }

        process.StartInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        var stretches = new List<VoiceStretch>();
        string error = string.Empty;
        bool done = false;
        using (process)
        {
            process.Start();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            using CancellationTokenRegistration registration = token.Register(() =>
            {
                try
                {
                    process.StandardInput.WriteLine("stop");
                    process.StandardInput.Flush();
                }
                catch (Exception)
                {
                }

                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                    catch (Exception)
                    {
                    }
                });
            });

            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                Match match;
                if ((match = VoiceLine.Match(line)).Success)
                {
                    stretches.Add(new VoiceStretch(
                        double.Parse(match.Groups["start"].Value, CultureInfo.InvariantCulture),
                        double.Parse(match.Groups["end"].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture)));
                }
                else if ((match = ProgressLine.Match(line)).Success)
                {
                    double total = double.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
                    double part = double.Parse(match.Groups["done"].Value, CultureInfo.InvariantCulture);
                    progress?.Report(total > 0 ? Math.Clamp(part / total, 0, 1) : 0);
                }
                else if (line.StartsWith("[voices-done]", StringComparison.Ordinal))
                {
                    done = true;
                    log?.Invoke("[voices] " + line);
                }
                else if (line.StartsWith("[voices-error]", StringComparison.Ordinal))
                {
                    error = line["[voices-error]".Length..].Trim();
                    log?.Invoke("[voices] " + line);
                }
            }

            await process.WaitForExitAsync(CancellationToken.None);
        }

        token.ThrowIfCancellationRequested();
        if (!done)
        {
            throw new InvalidOperationException(string.IsNullOrEmpty(error) ? "DesktopCapture ended without the voices." : error);
        }

        return stretches;
    }
}
