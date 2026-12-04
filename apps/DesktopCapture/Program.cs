using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
#if WINDOWS
using NAudio.CoreAudioApi;
#endif
using NAudio.Wave;

namespace DesktopCapture
{
    partial class Program
    {
        private const int WhisperTargetSampleRate = 16000;
        private const int VadFrameSamples = 480; // 30 ms at 16 kHz
        private const string SttApiKeyEnvironmentVariable = "REPLIO_STT_API_KEY";

        private static readonly HttpClient SttHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly HttpClient LocalWhisperHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        private static volatile string WhisperServerUrl;
        private static Process WhisperServerProcess;
        private static readonly SttMetrics Metrics = new SttMetrics();
        private static volatile bool SttApiUsesJsonBody;

        // Loudest samples since the last «[level]» line (live level thread).
        private static float LiveSystemPeak;
        private static float LiveMicPeak;

        private static void RaisePeak(ref float target, float value)
        {
            float current;
            do
            {
                current = Volatile.Read(ref target);
                if (value <= current)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref target, value, current) != current);
        }

        static void Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                Console.WriteLine("DesktopCapture supports Windows (WASAPI loopback) and macOS (replio-audio helper) only.");
                return;
            }

            var options = ParseOptions(args);
            AudioSources.PreferredMicId = options.MicDevice ?? string.Empty;
            AudioSources.PreferredOutputId = options.SystemDevice ?? string.Empty;
            if (options.ListDevices)
            {
                // Settings → «Речь»: the microphones and output devices to choose from.
                Environment.ExitCode = AudioSources.ListDevices();
                return;
            }

            if (options.MeterSeconds > 0)
            {
                // Sound check: levels only, no recognition and no files (Meter.cs).
                Environment.ExitCode = RunMeter(options.MeterSeconds, options.PlayFile, options.MeterCable);
                return;
            }

            if (!string.IsNullOrWhiteSpace(options.SeparateVoicesPath))
            {
                // «Кто говорит»: the voices of a kept meeting, on this computer (VoiceCommand.cs).
                Environment.ExitCode = SeparateVoices(options);
                return;
            }

            if (options.MicBridge)
            {
                // «Микрофон Replio для звонков»: the real microphone into VB-CABLE, room tone while the prompter key is held (MicBridge.cs).
                Environment.ExitCode = RunMicBridge(options.MicDevice, options.BridgeGateClosed, options.BridgeOutput, options.BridgeStats);
                return;
            }

            if (!string.IsNullOrWhiteSpace(options.OutputPath))
            {
                options.OutputPath = Path.GetFullPath(options.OutputPath);
                Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath));
            }

            if (!string.IsNullOrWhiteSpace(options.WhisperBinPath))
            {
                options.WhisperBinPath = Path.GetFullPath(options.WhisperBinPath);
            }
            if (!string.IsNullOrWhiteSpace(options.WhisperModelPath))
            {
                options.WhisperModelPath = Path.GetFullPath(options.WhisperModelPath);
            }
            if (!string.IsNullOrWhiteSpace(options.SoakReportPath))
            {
                options.SoakReportPath = Path.GetFullPath(options.SoakReportPath);
                Directory.CreateDirectory(Path.GetDirectoryName(options.SoakReportPath));
            }

            if (options.UseApiStt)
            {
                options.SttApiKey = Environment.GetEnvironmentVariable(SttApiKeyEnvironmentVariable);
                if (string.IsNullOrWhiteSpace(options.SttApiKey) || string.IsNullOrWhiteSpace(options.SttApiUrl) || string.IsNullOrWhiteSpace(options.SttApiModel))
                {
                    Console.WriteLine("[stt-error] API transcription needs --stt-api-url, --stt-api-model and " + SttApiKeyEnvironmentVariable + ". Falling back to local whisper.");
                    options.UseApiStt = false;
                }
            }

            if (options.WhisperEnabled)
            {
                if (!File.Exists(options.WhisperBinPath))
                {
                    throw new FileNotFoundException("Whisper binary was not found.", options.WhisperBinPath);
                }

                if (!File.Exists(options.WhisperModelPath))
                {
                    throw new FileNotFoundException("Whisper model was not found.", options.WhisperModelPath);
                }

                StartWhisperServer(options);
            }

            string sttChunksDirectory = Path.GetFullPath(options.SttChunksDirectory ?? Path.Combine(".", "stt-chunks"));
            Directory.CreateDirectory(sttChunksDirectory);

            if (!string.IsNullOrWhiteSpace(options.TranscribeFilePath))
            {
                Environment.ExitCode = TranscribeFile(options, sttChunksDirectory);
                StopWhisperServer();
                return;
            }

            // Local whisper is CPU bound: one shared worker. API calls are I/O bound: one worker per source,
            // so system and mic are transcribed in parallel and do not wait for each other.
            var systemSttJobs = new BlockingCollection<SttJob>(boundedCapacity: 128);
            var micSttJobs = options.UseApiStt ? new BlockingCollection<SttJob>(boundedCapacity: 128) : systemSttJobs;
            bool run = true;
            bool stopRequested = false;
            bool hadSystemCaptureError = false;
            bool hadMicCaptureError = false;
            bool hadSttError = false;
            bool soakAutoStopTriggered = false;
            var stopSignal = new ManualResetEvent(false);
            options.SttErrorCounter = () => { hadSttError = true; };
            var sttWorkers = new List<Thread>
            {
                new Thread(() => SttWorkerLoop(systemSttJobs, options)) { IsBackground = true }
            };
            if (!ReferenceEquals(micSttJobs, systemSttJobs))
            {
                sttWorkers.Add(new Thread(() => SttWorkerLoop(micSttJobs, options)) { IsBackground = true });
            }

            foreach (Thread worker in sttWorkers)
            {
                worker.Start();
            }

            using (IWaveIn firstSystemCapture = AudioSources.CreateSystemCapture())
            using (var renderEndpoint = new RenderEndpointProbe())
            {
                // Replaced when the app switches the output device during the recording («system <id>» on stdin).
                IWaveIn systemCapture = firstSystemCapture;
                AudioEndpointSnapshot renderBefore = null;
                AudioEndpointSnapshot renderAfter = null;
                bool deviceCheckPass = false;
                bool deviceCheckEvaluated = false;
                try
                {
                    renderBefore = renderEndpoint.Read();
                    Console.WriteLine(
                        "[device-check][before] id={0} name=\"{1}\" vol={2:0.0}% muted={3} mix={4}Hz/{5}ch/{6}bit",
                        renderBefore.DeviceId,
                        renderBefore.DeviceName,
                        renderBefore.MasterVolumePercent,
                        renderBefore.IsMuted,
                        renderBefore.SampleRate,
                        renderBefore.Channels,
                        renderBefore.BitsPerSample);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[device-check] failed to read render endpoint before capture: " + ex.Message);
                }

                var systemStats = new StreamStats();
                var micStats = new StreamStats();
                var systemChunkState = new ChunkState(systemCapture.WaveFormat);
                ChunkState micChunkState = null;
                object sync = new object();
                DateTime startedAt = DateTime.UtcNow;

                // One clock for the kept sound and the chunks: «[stt][mic][t=12.3]» is a second of «<base>.mic.ogg».
                var recordingClock = Stopwatch.StartNew();
                double ClockNow() => recordingClock.Elapsed.TotalSeconds;
                MeetingAudioTrack systemTrack = null;
                MeetingAudioTrack micTrack = null;
                if (!string.IsNullOrWhiteSpace(options.AudioOutBase))
                {
                    try
                    {
                        systemTrack = new MeetingAudioTrack(options.AudioOutBase + ".system.ogg");
                        micTrack = new MeetingAudioTrack(options.AudioOutBase + ".mic.ogg");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[audio-error] " + ex.Message);
                        systemTrack = null;
                        micTrack = null;
                    }
                }
                int systemChunkIndex = 0;
                int micChunkIndex = 0;

                // The prompter phrase («prompter start» … «prompter stop» on stdin): the microphone between the press and
                // the release of the prompter key goes into a phrase of its own instead of the chunks, so the Russian phrase
                // never shows up in the ordinary transcript. Pieces are cut at pauses and recognised while the key is still
                // held; after the release only the tail is left.
                PrompterPhrase phrase = null;
                int prompterIndex = 0;

                // A device that stops with an error (unplugged, Bluetooth gone) is replaced by the device follower below
                // (Windows; the macOS helper follows the system devices itself).
#pragma warning disable CS0219
                bool micFailed = false;
                bool systemFailed = false;
#pragma warning restore CS0219
                var followSignal = new AutoResetEvent(false);

                // A microphone that sends only digital zeros for half a minute is muted in Windows or silenced by a privacy
                // switch (real microphones always have some noise): «[mic-zero]» tells the app once per microphone.
                long micSamplesSeen = 0;
                bool micHeard = false;
                bool micZeroReported = false;

                IWaveIn micCapture = null;
                try
                {
                    micCapture = AudioSources.CreateMicCapture();
                    micChunkState = new ChunkState(micCapture.WaveFormat);
                }
                catch (Exception ex)
                {
                    // Before the general line, so the app says where to allow the microphone (MicAccess.cs). The device
                    // follower below keeps trying it and the recording picks it up by itself («[mic-restored]»).
                    MicAccess.ReportIfDenied(AudioSources.LastMicRefused);
                    Console.WriteLine("Microphone capture is unavailable: " + ex.Message);
                }

                WaveFileWriter systemWriter = null;
                WaveFileWriter micWriter = null;
                if (!string.IsNullOrWhiteSpace(options.OutputPath))
                {
                    string systemPath = options.OutputPath;
                    string micPath = BuildMicPath(options.OutputPath);

                    systemWriter = new WaveFileWriter(systemPath, systemCapture.WaveFormat);
                    if (micCapture != null)
                    {
                        micWriter = new WaveFileWriter(micPath, micCapture.WaveFormat);
                    }
                }

                void AttachSystem(IWaveIn capture, bool first)
                {
                capture.DataAvailable += (sender, eventArgs) =>
                {
                    if (first && systemWriter != null)
                    {
                        systemWriter.Write(eventArgs.Buffer, 0, eventArgs.BytesRecorded);
                    }

                    var monoSamples = DecodeToMonoFloat(eventArgs.Buffer, eventArgs.BytesRecorded, capture.WaveFormat);
                    float localPeak = FindPeak(monoSamples);
                    RaisePeak(ref LiveSystemPeak, localPeak);

                    lock (sync)
                    {
                        systemStats.TotalBytes += eventArgs.BytesRecorded;
                        systemStats.Peak = localPeak > systemStats.Peak ? localPeak : systemStats.Peak;
                        double now = ClockNow();
                        systemChunkState.Add(monoSamples, now);
                        systemTrack?.Append(monoSamples, capture.WaveFormat.SampleRate, now);
                    }
                };

                capture.RecordingStopped += (sender, eventArgs) =>
                {
                    if (first && systemWriter != null)
                    {
                        systemWriter.Dispose();
                    }

                    if (eventArgs.Exception != null)
                    {
                        hadSystemCaptureError = true;
                        Console.WriteLine("System capture stopped with error: " + eventArgs.Exception.Message);
                        if (ReferenceEquals(capture, systemCapture))
                        {
                            systemFailed = true;
                            followSignal.Set();
                        }
                    }
                };
                }

                AttachSystem(systemCapture, true);

                void AttachMic(IWaveIn capture, bool first)
                {
                    capture.DataAvailable += (sender, eventArgs) =>
                    {
                        if (first && micWriter != null)
                        {
                            micWriter.Write(eventArgs.Buffer, 0, eventArgs.BytesRecorded);
                        }

                        var monoSamples = DecodeToMonoFloat(eventArgs.Buffer, eventArgs.BytesRecorded, capture.WaveFormat);
                        float localPeak = FindPeak(monoSamples);
                        RaisePeak(ref LiveMicPeak, localPeak);
                        lock (sync)
                        {
                            micStats.TotalBytes += eventArgs.BytesRecorded;
                            micSamplesSeen += monoSamples.Length;
                            micHeard |= localPeak > 0f;
                            micStats.Peak = localPeak > micStats.Peak ? localPeak : micStats.Peak;
                            double now = ClockNow();
                            micTrack?.Append(monoSamples, capture.WaveFormat.SampleRate, now);
                            if (phrase != null)
                            {
                                phrase.Add(monoSamples);
                            }
                            else
                            {
                                micChunkState.Add(monoSamples, now);
                            }
                        }
                    };

                    capture.RecordingStopped += (sender, eventArgs) =>
                    {
                        if (first && micWriter != null)
                        {
                            micWriter.Dispose();
                        }

                        if (eventArgs.Exception != null)
                        {
                            hadMicCaptureError = true;
                            Console.WriteLine("Mic capture stopped with error: " + eventArgs.Exception.Message);
                            if (ReferenceEquals(capture, micCapture))
                            {
                                micFailed = true;
                                followSignal.Set();
                            }
                        }
                    };
                }

                if (micCapture != null)
                {
                    AttachMic(micCapture, true);
                }

                // «mic <id>» / «system <id>» on stdin: another device during the recording, same session and chunks.
                // The new device is opened first; if it does not open, the current one keeps recording.
                // follow = true: the device follower moves to what Windows uses now; the choice in Settings stays as it is.
                object switchGate = new object();
                // quiet: the follower retrying a refused microphone every few seconds writes no error line each time.
                void SwitchDevice(string kind, string id, bool follow = false, bool quiet = false)
                {
                    lock (switchGate)
                    {
                        bool mic = kind == "mic";
                        if (!follow && mic)
                        {
                            AudioSources.PreferredMicId = id;
                        }
                        else if (!follow)
                        {
                            AudioSources.PreferredOutputId = id;
                        }

                        IWaveIn next;
                        try
                        {
                            next = mic ? AudioSources.CreateMicCapture(quiet) : AudioSources.CreateSystemCapture();
                        }
                        catch (Exception ex)
                        {
                            if (!quiet)
                            {
                                Console.WriteLine("[" + kind + "-error] " + ex.Message);
                            }

                            return;
                        }

                        IWaveIn old = mic ? micCapture : systemCapture;
                        try
                        {
                            old?.StopRecording();
                        }
                        catch (Exception)
                        {
                        }

                        float[] pending = null;
                        int pendingRate = 0;
                        double pendingStart = -1;
                        lock (sync)
                        {
                            // Samples waiting for the next chunk stay unless the new device has another rate; then they are
                            // sent for recognition now, so nothing said before the switch is lost.
                            if (mic && (micChunkState == null || micChunkState.SampleRate != next.WaveFormat.SampleRate))
                            {
                                if (micChunkState != null && micChunkState.Samples.Count > 0)
                                {
                                    pending = micChunkState.Samples.ToArray();
                                    pendingRate = micChunkState.SampleRate;
                                    pendingStart = micChunkState.StartSeconds;
                                }

                                micChunkState = new ChunkState(next.WaveFormat);
                                // A phrase cannot mix two sample rates: it starts again on the new microphone (only an explicit
                                // switch gets here mid-phrase; the follower waits for the release).
                                phrase?.Restart(micChunkState.SampleRate);
                            }
                            else if (!mic && systemChunkState.SampleRate != next.WaveFormat.SampleRate)
                            {
                                if (systemChunkState.Samples.Count > 0)
                                {
                                    pending = systemChunkState.Samples.ToArray();
                                    pendingRate = systemChunkState.SampleRate;
                                    pendingStart = systemChunkState.StartSeconds;
                                }

                                systemChunkState = new ChunkState(next.WaveFormat);
                            }
                        }

                        if (pending != null)
                        {
                            int index = mic ? Interlocked.Increment(ref micChunkIndex) : Interlocked.Increment(ref systemChunkIndex);
                            EnqueueChunk(mic ? micSttJobs : systemSttJobs, options, sttChunksDirectory, kind, index, pending, pendingRate, pendingStart);
                        }

                        if (mic)
                        {
                            AttachMic(next, false);
                            micCapture = next;
                            micFailed = false;
                            lock (sync)
                            {
                                micSamplesSeen = 0;
                                micHeard = false;
                                micZeroReported = false;
                            }
                        }
                        else
                        {
                            AttachSystem(next, false);
                            systemCapture = next;
                            systemFailed = false;
                        }

                        try
                        {
                            next.StartRecording();
                            string name = mic ? AudioSources.CurrentMicName : AudioSources.CurrentOutputName;
                            Console.WriteLine(follow ? "[" + kind + "-follow] " + name : "[" + kind + "-switched] " + id);
                            Console.WriteLine("[" + kind + "-active] " + name);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("[" + kind + "-error] " + ex.Message);
                        }

                        if (old != null && !ReferenceEquals(old, firstSystemCapture))
                        {
                            old.Dispose();
                        }
                    }
                }

                Console.WriteLine("Replio DesktopCapture prototype started.");
                Console.WriteLine("Capturing SYSTEM audio using WASAPI loopback + default microphone.");
                if (options.SoakMinutes > 0)
                {
                    Console.WriteLine("Soak test mode enabled: " + options.SoakMinutes + " minute(s).");
                    Console.WriteLine("Press Enter to stop early (will mark soak as incomplete).");
                }
                else
                {
                    Console.WriteLine("Press Enter to stop.");
                }
                Console.WriteLine("Chunk seconds: " + options.ChunkSeconds + "-" + options.MaxChunkSeconds + " (cut at pauses)");
                if (options.UseApiStt)
                {
                    Console.WriteLine("STT via API: " + options.SttApiUrl + " model=" + options.SttApiModel +
                        (options.WhisperEnabled ? " (local whisper fallback enabled)" : string.Empty));
                }
                else if (options.WhisperEnabled)
                {
                    Console.WriteLine("Whisper.cpp enabled.");
                    Console.WriteLine("Whisper bin: " + options.WhisperBinPath);
                    Console.WriteLine("Whisper model: " + options.WhisperModelPath);
                    Console.WriteLine(WhisperServerUrl != null
                        ? "Whisper server: " + WhisperServerUrl
                        : "Whisper server: not running, whisper-cli is started per chunk");
                }
                else
                {
                    Console.WriteLine("Whisper.cpp disabled. Use --whisper-bin + --whisper-model to enable.");
                }

                Console.WriteLine("Silence threshold: " + options.SilenceThreshold.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) +
                    ", max STT lag: " + options.MaxSttLagSeconds + "s, keep chunks: " + options.KeepChunks);

                if (!string.IsNullOrWhiteSpace(options.OutputPath))
                {
                    Console.WriteLine("Recording SYSTEM to: " + options.OutputPath);
                    if (micCapture != null)
                    {
                        Console.WriteLine("Recording MIC to: " + BuildMicPath(options.OutputPath));
                    }
                }

                if (micCapture == null)
                {
                    Console.WriteLine("Mic stream is disabled (default capture endpoint not found).");
                }

                // A device that fails to start leaves its stream silent; the recording itself goes on.
                try
                {
                    systemCapture.StartRecording();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[system-error] " + ex.Message);
                }

                if (micCapture != null)
                {
                    try
                    {
                        micCapture.StartRecording();
                    }
                    catch (Exception ex)
                    {
                        // Not started: the device follower retries it (a microphone that never started is not «working»).
                        micFailed = true;
                        Console.WriteLine("[mic-error] " + MicAccess.Describe(ex));
                        MicAccess.ReportIfDenied(MicAccess.IsAccessDenied(ex));
                        Console.WriteLine("Microphone capture is unavailable: " + ex.Message);
                    }
                }

                // Live level for the Replio icon of the floating bar: «[level] system=… mic=…» about 8 times a second
                // (parsed by the app, not logged). The loudest sample since the last line, 0–1.
                var levelThread = new Thread(() =>
                {
                    while (run)
                    {
                        Thread.Sleep(120);
                        float s = Interlocked.Exchange(ref LiveSystemPeak, 0f);
                        float m = Interlocked.Exchange(ref LiveMicPeak, 0f);
                        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "[level] system={0:0.000} mic={1:0.000}", s, m));
                    }
                }) { IsBackground = true, Name = "live-level" };
                levelThread.Start();

                var statsThread = new Thread(() =>
                {
                    while (run)
                    {
                        Thread.Sleep(1000);

                        long systemBytes;
                        float systemPeak;
                        long micBytes;
                        float micPeak;
                        float[] systemChunk = null;
                        float[] micChunk = null;
                        double systemChunkStart = -1;
                        double micChunkStart = -1;
                        bool reportMicZero = false;

                        lock (sync)
                        {
                            systemBytes = systemStats.TotalBytes;
                            systemPeak = systemStats.Peak;
                            systemStats.Peak = 0f;

                            micBytes = micStats.TotalBytes;
                            micPeak = micStats.Peak;
                            micStats.Peak = 0f;

                            systemChunk = TakeChunkAtPause(systemChunkState, options);
                            systemChunkStart = systemChunkState.LastCutStart;
                            if (micChunkState != null)
                            {
                                micChunk = TakeChunkAtPause(micChunkState, options);
                                micChunkStart = micChunkState.LastCutStart;
                                if (!micZeroReported && !micHeard && micSamplesSeen > micChunkState.SampleRate * 30L)
                                {
                                    micZeroReported = true;
                                    reportMicZero = true;
                                }
                            }
                        }

                        if (reportMicZero)
                        {
                            Console.WriteLine("[mic-zero] " + AudioSources.CurrentMicName);
                            MicAccess.ReportIfDenied(false);
                        }

                        double seconds = (DateTime.UtcNow - startedAt).TotalSeconds;
                        double systemKbPerSec = seconds > 0 ? (systemBytes / 1024.0) / seconds : 0;
                        double micKbPerSec = seconds > 0 ? (micBytes / 1024.0) / seconds : 0;

                        Console.WriteLine(
                            string.Format(
                                System.Globalization.CultureInfo.InvariantCulture,
                                "[stats] elapsed={0:0.0}s system.avg={1:0.0}KB/s system.peak={2:0.000} mic.avg={3:0.0}KB/s mic.peak={4:0.000} stt.queue={5} stt.lag={6:0.0}s stt.skipped={7} stt.dropped={8} stt.cost={9:0.###}",
                                seconds,
                                systemKbPerSec,
                                systemPeak,
                                micKbPerSec,
                                micPeak,
                                systemSttJobs.Count + (ReferenceEquals(micSttJobs, systemSttJobs) ? 0 : micSttJobs.Count),
                                Metrics.CurrentLagSeconds(systemSttJobs, micSttJobs),
                                Metrics.SilentChunks,
                                Metrics.DroppedChunks,
                                Metrics.CostRub));

                        if (systemChunk != null)
                        {
                            EnqueueChunk(systemSttJobs, options, sttChunksDirectory, "system", Interlocked.Increment(ref systemChunkIndex), systemChunk, systemChunkState.SampleRate, systemChunkStart);
                        }

                        if (micChunk != null)
                        {
                            EnqueueChunk(micSttJobs, options, sttChunksDirectory, "mic", Interlocked.Increment(ref micChunkIndex), micChunk, micChunkState.SampleRate, micChunkStart);
                        }
                    }
                });
                statsThread.IsBackground = true;
                statsThread.Start();

                if (options.SoakMinutes > 0)
                {
                    int soakMs = options.SoakMinutes * 60 * 1000;
                    var soakThread = new Thread(() =>
                    {
                        Thread.Sleep(soakMs);
                        if (!stopRequested)
                        {
                            stopRequested = true;
                            soakAutoStopTriggered = true;
                            stopSignal.Set();
                            Console.WriteLine("[soak] target duration reached, stopping capture.");
                        }
                    });
                    soakThread.IsBackground = true;
                    soakThread.Start();
                }

                // «prompter start|stop|cancel|ignore»: stop recognises the rest of the phrase in Russian and prints
                // «[prompter] text», «[prompter-empty]» or «[prompter-error] …»; while the key is held, finished pieces print
                // «[prompter-partial] text so far». Ignore (a short press, Ctrl+C…) gives the sound back to the ordinary
                // transcript; cancel (Esc) drops it.
                RuntimeOptions prompterOptions = options.ForPrompter();
                void HandlePrompterCommand(string verb)
                {
                    PrompterPhrase finished;
                    lock (sync)
                    {
                        switch (verb)
                        {
                            case "start":
                                if (micCapture == null || micChunkState == null)
                                {
                                    Console.WriteLine("[prompter-error] no microphone");
                                    return;
                                }

                                phrase = new PrompterPhrase(Interlocked.Increment(ref prompterIndex), micChunkState.SampleRate);
                                return;
                            case "stop":
                                finished = phrase;
                                phrase = null;
                                if (finished == null)
                                {
                                    return;
                                }

                                break;
                            case "ignore":
                                if (phrase != null && micChunkState != null)
                                {
                                    micChunkState.Add(phrase.Samples.ToArray(), ClockNow());
                                }

                                phrase?.Drop();
                                phrase = null;
                                followSignal.Set();
                                return;
                            default:
                                phrase?.Drop();
                                phrase = null;
                                followSignal.Set();
                                return;
                        }
                    }

                    followSignal.Set();
                    new Thread(() => FinishPrompterPhrase(finished, prompterOptions, sttChunksDirectory))
                    {
                        IsBackground = true,
                        Name = "prompter-stt"
                    }.Start();
                }

                // While the key is held: every 150 ms, a piece that ends in a pause goes to recognition at once.
                new Thread(() =>
                {
                    while (run)
                    {
                        Thread.Sleep(150);
                        PrompterPhrase current;
                        float[] piece;
                        lock (sync)
                        {
                            current = phrase;
                            piece = current?.TakePiece(options.SilenceThreshold);
                        }

                        if (piece != null)
                        {
                            current.Recognize(piece, prompterOptions, sttChunksDirectory);
                        }
                    }
                }) { IsBackground = true, Name = "prompter-pieces" }.Start();

#if WINDOWS
                // «Как в системе» (or a chosen device that went away): the recording moves to the microphone and the output
                // device Windows uses now — a headset put on during the call, back to the camera when it is taken off — in
                // the same session. The same order as «Микрофон Replio» (AudioSources.MicCandidates), so both hear the same
                // microphone. A prompter phrase in progress finishes on its microphone; the switch comes after the release.
                var followEnumerator = new MMDeviceEnumerator();
                var followWatcher = new AudioDeviceWatcher(() => followSignal.Set());
                try
                {
                    followEnumerator.RegisterEndpointNotificationCallback(followWatcher);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[device-warn] device notifications are off: " + ex.Message);
                }

                var followBad = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                void Follow(string kind)
                {
                    bool mic = kind == "mic";
                    DateTime now = DateTime.UtcNow;
                    foreach (string expired in followBad.Where(p => p.Value < now).Select(p => p.Key).ToList())
                    {
                        followBad.Remove(expired);
                    }

                    List<string> ids;
                    try
                    {
                        ids = (mic ? AudioSources.MicCandidates(followEnumerator, AudioSources.PreferredMicId)
                                   : AudioSources.OutputCandidates(followEnumerator, AudioSources.PreferredOutputId))
                            .Select(d => d.ID).ToList();
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    bool busy;
                    lock (sync)
                    {
                        busy = mic && phrase != null;
                    }

                    bool works = mic ? micCapture != null && !micFailed : !systemFailed;
                    string current = mic ? AudioSources.CurrentMicId : AudioSources.CurrentOutputId;
                    string target = DeviceFollow.Choose(ids, current, works, followBad.Keys, busy);
                    if (target == null)
                    {
                        return;
                    }

                    // A microphone Windows refused (privacy switch, the consent prompt, an antivirus) is tried again every few
                    // seconds without an error line each time: once the user allows it, the recording picks it up by itself.
                    bool retryRefused = mic && !works && AudioSources.LastMicRefused;
                    SwitchDevice(kind, null, follow: true, quiet: retryRefused);
                    string now2 = mic ? AudioSources.CurrentMicId : AudioSources.CurrentOutputId;
                    bool worksNow = mic ? micCapture != null && !micFailed : !systemFailed;
                    if (mic && !works && worksNow)
                    {
                        Console.WriteLine("[mic-restored] " + AudioSources.CurrentMicName);
                    }

                    if (!string.Equals(now2, target, StringComparison.OrdinalIgnoreCase))
                    {
                        // It would not open (a Bluetooth microphone busy elsewhere): not again for half a minute; a refused
                        // one again in a few seconds.
                        followBad[target] = now.AddSeconds(mic && !worksNow && AudioSources.LastMicRefused ? 3 : 30);
                    }
                }

                new Thread(() =>
                {
                    while (run)
                    {
                        bool signalled = followSignal.WaitOne(3000);
                        if (!run)
                        {
                            break;
                        }

                        if (signalled)
                        {
                            // A headset brings its endpoints up one by one: let Windows settle first.
                            Thread.Sleep(700);
                        }

                        Follow("mic");
                        Follow("system");
                    }
                }) { IsBackground = true, Name = "device-follow" }.Start();
#endif

                if (micCapture != null && AudioSources.CurrentMicName.Length > 0)
                {
                    Console.WriteLine("[mic-active] " + AudioSources.CurrentMicName);
                }

                if (AudioSources.CurrentOutputName.Length > 0)
                {
                    Console.WriteLine("[system-active] " + AudioSources.CurrentOutputName);
                }

                var inputThread = new Thread(() =>
                {
                    // An empty line (or a closed stdin) stops; «mic <id>» and «system <id>» switch a device.
                    while (true)
                    {
                        // A writer that puts a UTF-8 BOM before its first line must not turn «prompter start» into a stop.
                        string command = Console.ReadLine()?.TrimStart('﻿');
                        if (command != null && (command.StartsWith("mic ", StringComparison.Ordinal) || command.StartsWith("system ", StringComparison.Ordinal)))
                        {
                            int space = command.IndexOf(' ');
                            SwitchDevice(command.Substring(0, space), command.Substring(space + 1).Trim());
                            continue;
                        }

                        if (command != null && command.StartsWith("prompter ", StringComparison.Ordinal))
                        {
                            HandlePrompterCommand(command.Substring("prompter ".Length).Trim());
                            continue;
                        }

                        break;
                    }

                    if (!stopRequested)
                    {
                        stopRequested = true;
                        stopSignal.Set();
                    }
                });
                inputThread.IsBackground = true;
                inputThread.Start();

                stopSignal.WaitOne();
                run = false;

                lock (switchGate)
                {
                    systemCapture.StopRecording();
                    if (micCapture != null)
                    {
                        micCapture.StopRecording();
                    }

                    if (!ReferenceEquals(systemCapture, firstSystemCapture))
                    {
                        systemCapture.Dispose();
                    }
                }

                Thread.Sleep(250);
                if (systemTrack != null || micTrack != null)
                {
                    // Both files end together, at the moment the recording stopped.
                    double end;
                    lock (sync)
                    {
                        end = ClockNow();
                        systemTrack?.PadTo(end);
                        micTrack?.PadTo(end);
                    }

                    systemTrack?.Finish();
                    micTrack?.Finish();
                    Console.WriteLine("[audio] seconds=" + end.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
                }

                systemSttJobs.CompleteAdding();
                if (!ReferenceEquals(micSttJobs, systemSttJobs))
                {
                    micSttJobs.CompleteAdding();
                }

                bool sttWorkerFinished = sttWorkers.All(worker => worker.Join(3000));
                if (!options.KeepChunks)
                {
                    DeleteLeftoverChunks(sttChunksDirectory);
                }

                Console.WriteLine("Capture finished.");
                if (!string.IsNullOrWhiteSpace(options.OutputPath))
                {
                    Console.WriteLine("Saved system file: " + options.OutputPath);
                    if (micCapture != null)
                    {
                        Console.WriteLine("Saved mic file: " + BuildMicPath(options.OutputPath));
                    }
                }

                if (micCapture != null)
                {
                    micCapture.Dispose();
                }

                try
                {
                    renderAfter = renderEndpoint.Read();
                    Console.WriteLine(
                        "[device-check][after]  id={0} name=\"{1}\" vol={2:0.0}% muted={3} mix={4}Hz/{5}ch/{6}bit",
                        renderAfter.DeviceId,
                        renderAfter.DeviceName,
                        renderAfter.MasterVolumePercent,
                        renderAfter.IsMuted,
                        renderAfter.SampleRate,
                        renderAfter.Channels,
                        renderAfter.BitsPerSample);

                    deviceCheckPass = true;
                    deviceCheckEvaluated = true;
                    if (renderBefore != null)
                    {
                        bool sameId = string.Equals(renderBefore.DeviceId, renderAfter.DeviceId, StringComparison.OrdinalIgnoreCase);
                        bool sameMute = renderBefore.IsMuted == renderAfter.IsMuted;
                        bool sameVolume = Math.Abs(renderBefore.MasterVolumePercent - renderAfter.MasterVolumePercent) < 0.01f;
                        bool sameFormat =
                            renderBefore.SampleRate == renderAfter.SampleRate &&
                            renderBefore.Channels == renderAfter.Channels &&
                            renderBefore.BitsPerSample == renderAfter.BitsPerSample;

                        if (sameId && sameMute && sameVolume && sameFormat)
                        {
                            Console.WriteLine("[device-check] PASS: capture did not change default output endpoint state.");
                        }
                        else
                        {
                            deviceCheckPass = false;
                            Console.WriteLine(
                                "[device-check] WARN: endpoint state changed. idChanged={0} volumeChanged={1} muteChanged={2} formatChanged={3}",
                                !sameId,
                                !sameVolume,
                                !sameMute,
                                !sameFormat);
                        }

                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[device-check] failed to read render endpoint after capture: " + ex.Message);
                }

                double elapsedMinutesFinal = (DateTime.UtcNow - startedAt).TotalMinutes;
                bool soakDurationReachedFinal = options.SoakMinutes > 0 && elapsedMinutesFinal >= (options.SoakMinutes - 0.05);
                bool soakPassFinal =
                    (options.SoakMinutes > 0) &&
                    soakDurationReachedFinal &&
                    deviceCheckPass &&
                    !hadSystemCaptureError &&
                    !hadMicCaptureError &&
                    !hadSttError;

                if (options.SoakMinutes > 0)
                {
                    Console.WriteLine(
                        "[soak] result={0} duration={1:0.00}m target={2}m systemErrors={3} micErrors={4} sttErrors={5} deviceCheck={6}",
                        soakPassFinal ? "PASS" : "FAIL",
                        elapsedMinutesFinal,
                        options.SoakMinutes,
                        hadSystemCaptureError,
                        hadMicCaptureError,
                        hadSttError,
                        deviceCheckPass);
                }

                if (!string.IsNullOrWhiteSpace(options.SoakReportPath))
                {
                    WriteSoakReport(
                        options,
                        startedAt,
                        DateTime.UtcNow,
                        soakAutoStopTriggered,
                        stopRequested && !soakAutoStopTriggered,
                        hadSystemCaptureError,
                        hadMicCaptureError,
                        hadSttError,
                        sttWorkerFinished,
                        deviceCheckEvaluated,
                        deviceCheckPass,
                        renderBefore,
                        renderAfter,
                        systemChunkIndex,
                        micChunkIndex,
                        soakDurationReachedFinal,
                        soakPassFinal);
                }
            }
        }

        private static void EnqueueChunk(
            BlockingCollection<SttJob> sttJobs,
            RuntimeOptions options,
            string chunksDirectory,
            string source,
            int chunkIndex,
            float[] sourceSamples,
            int sourceSampleRate,
            double startSeconds = -1)
        {
            float[] resampled = ResampleTo16000(sourceSamples, sourceSampleRate);
            if (resampled.Length == 0)
            {
                return;
            }

            bool sttEnabled = options.WhisperEnabled || options.UseApiStt;

            // Silent chunks are not sent to STT: whisper hallucinates on silence ("Редактор субтитров ...")
            // and they cost CPU time or API money for nothing.
            if (sttEnabled && SpeechLevel(resampled) < options.SilenceThreshold)
            {
                Interlocked.Increment(ref Metrics.SilentChunks);
                return;
            }

            string baseName = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + source + "-" + chunkIndex.ToString("D4");
            string wavPath = Path.Combine(chunksDirectory, baseName + ".wav");
            WriteMono16kWav(wavPath, resampled);

            if (sttEnabled)
            {
                if (!sttJobs.TryAdd(new SttJob
                {
                    Source = source,
                    WavPath = wavPath,
                    CreatedAtUtc = DateTime.UtcNow,
                    StartSeconds = startSeconds,
                    LengthSeconds = resampled.Length / 16000.0
                }))
                {
                    Interlocked.Increment(ref Metrics.DroppedChunks);
                    Console.WriteLine("[stt-drop] queue full, dropping chunk from " + source);
                    DeleteChunkFiles(wavPath, options);
                }
            }
            else
            {
                Console.WriteLine("[chunk] source=" + source + " file=" + wavPath);
            }
        }

        /// <summary>A prompter phrase longer than this is cut: nobody holds the key for a minute on purpose.</summary>
        private const int MaxPrompterSeconds = 60;

        /// <summary>
        /// After the release: the tail (from the last pause) is recognised, the pieces sent while the key was held are
        /// waited for, and the whole phrase is printed once. A piece that failed means one more try with the whole phrase.
        /// </summary>
        private static void FinishPrompterPhrase(PrompterPhrase phrase, RuntimeOptions options, string chunksDirectory)
        {
            var clock = Stopwatch.StartNew();
            float[] tail = phrase.TakeTail();
            int rate = phrase.Rate;
            Task<string> tailTask = Task.Run(() => RecognizePrompterPiece(tail, rate, phrase.Id, 0, options, chunksDirectory));
            Task<string>[] all = phrase.Pieces().Concat(new[] { tailTask }).ToArray();
            Task<string> pieces = Task.WhenAll(all).ContinueWith(
                t => string.Join(" ", t.Result.Select(s => (s ?? string.Empty).Trim()).Where(s => s.Length > 0)),
                TaskContinuationOptions.OnlyOnRanToCompletion);

            // The same request to the gateway takes 1.3–5 s, now and then 20–30 s. So at the release the whole phrase goes
            // once more as one request, next to the tail, and whichever answer comes first is used (measured 2026-11-27:
            // one request alone 2.3–5.0 s after the release, the race 1.3–2.3 s in most runs). The second request costs
            // next to nothing with the prompter's model (replio-speech, 0.05 ₽ a minute).
            Task<string> whole = Task.Run(() => RecognizePrompterPiece(phrase.AllSamples(), rate, phrase.Id, 99, options, chunksDirectory));
            Task<string> winner = FirstSuccessful(pieces, whole, TimeSpan.FromSeconds(30));
            string how = winner == null ? "none" : ReferenceEquals(winner, whole) ? "whole phrase" : "pieces";

            phrase.Finished = true;
            if (winner == null || !WaitQuietly(winner, TimeSpan.Zero) || winner.Status != TaskStatus.RanToCompletion)
            {
                Exception error = winner?.Exception?.GetBaseException() ?? all.Select(t => t.Exception?.GetBaseException()).FirstOrDefault(e => e != null);
                Console.WriteLine("[prompter-error] " + Truncate(error?.Message ?? "recognition did not answer in 30 s", 300));
                return;
            }

            string text = winner.Result ?? string.Empty;
            Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "[prompter-timing] pieces={0} tail={1:0.0}s whole={2:0.0}s after-release={3}ms by={4}",
                all.Length - 1, tail.Length / (double)Math.Max(1, rate), phrase.Seconds, clock.ElapsedMilliseconds, how));
            Console.WriteLine(text.Length > 0 ? "[prompter] " + text.Replace('\r', ' ').Replace('\n', ' ') : "[prompter-empty]");
        }

        /// <summary>True when the task finished (well or not) within the time.</summary>
        private static bool WaitQuietly(Task task, TimeSpan timeout)
        {
            try
            {
                return task.Wait(timeout);
            }
            catch (AggregateException)
            {
                return true;
            }
        }

        /// <summary>The first of two recognitions that succeeds within the time; null when neither does.</summary>
        private static Task<string> FirstSuccessful(Task<string> first, Task<string> second, TimeSpan timeout)
        {
            var clock = Stopwatch.StartNew();
            var left = new List<Task<string>> { first, second };
            while (left.Count > 0 && clock.Elapsed < timeout)
            {
                int index = Task.WaitAny(left.Cast<Task>().ToArray(), timeout - clock.Elapsed);
                if (index < 0)
                {
                    break;
                }

                Task<string> done = left[index];
                if (done.Status == TaskStatus.RanToCompletion)
                {
                    return done;
                }

                left.RemoveAt(index);
            }

            return null;
        }

        /// <summary>
        /// One piece of a prompter phrase, in Russian (the user holds the key and speaks Russian), the same way as the live
        /// microphone (the Replio gateway, an own service or local whisper) with the prompter's model. Silence is not sent.
        /// Returns the text, empty for silence; throws when recognition fails.
        /// </summary>
        private static string RecognizePrompterPiece(float[] samples, int sampleRate, int id, int part, RuntimeOptions options, string chunksDirectory)
        {
            float[] resampled = ResampleTo16000(samples, sampleRate);
            if (resampled.Length < WhisperTargetSampleRate / 4 || SpeechLevel(resampled) < options.SilenceThreshold)
            {
                return string.Empty;
            }

            if (!options.WhisperEnabled && !options.UseApiStt)
            {
                throw new InvalidOperationException("speech recognition is not available");
            }

            string wavPath = Path.Combine(chunksDirectory,
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-mic-prompter-" + id.ToString("D4") + "-" + part.ToString("D2") + ".wav");
            try
            {
                WriteMono16kWav(wavPath, resampled);
                var job = new SttJob { Source = "prompter", WavPath = wavPath, CreatedAtUtc = DateTime.UtcNow };
                string text = TranscribeWithEngine(job, options, null);
                if (string.IsNullOrWhiteSpace(text) || !text.Any(char.IsLetterOrDigit) || IsPromptEcho(text, options))
                {
                    return string.Empty;
                }

                return text.Trim();
            }
            finally
            {
                DeleteChunkFiles(wavPath, options);
            }
        }

        /// <summary>
        /// One prompter phrase: the microphone between the press and the release of the prompter key. Pieces that end in a
        /// pause of 300 ms or more are cut off and recognised while the user is still speaking (each request to the gateway
        /// costs about two seconds whatever its length), so after the release only the tail is left to recognise.
        /// Samples and the cut point change under the capture lock; the pieces have their own lock.
        /// </summary>
        private sealed class PrompterPhrase
        {
            private readonly object _gate = new object();
            private readonly List<Task<string>> _pieces = new List<Task<string>>();
            private int _cutAt;
            private int _printed;
            private volatile bool _dropped;

            public PrompterPhrase(int id, int rate)
            {
                Id = id;
                Rate = rate;
                Samples = new List<float>(rate * 8);
            }

            public int Id { get; }

            public int Rate { get; private set; }

            public List<float> Samples { get; }

            public volatile bool Finished;

            public double Seconds => Samples.Count / (double)Math.Max(1, Rate);

            public void Add(float[] samples)
            {
                if (Samples.Count < Rate * MaxPrompterSeconds)
                {
                    Samples.AddRange(samples);
                }
            }

            /// <summary>Another microphone with another rate in the middle of the phrase: it starts again.</summary>
            public void Restart(int rate)
            {
                Rate = rate;
                Samples.Clear();
                _cutAt = 0;
                lock (_gate)
                {
                    _pieces.Clear();
                    _printed = 0;
                }
            }

            /// <summary>Esc or a key combination: late pieces print nothing.</summary>
            public void Drop() => _dropped = true;

            /// <summary>Under the capture lock: a piece of at least 1.2 s that ends in the middle of a pause, or null.</summary>
            public float[] TakePiece(double silenceThreshold)
            {
                int rate = Rate;
                int available = Samples.Count - _cutAt;
                if (available < rate * 3 / 2)
                {
                    return null;
                }

                int frame = Math.Max(1, rate / 50);
                int frames = available / frame;
                var levels = new double[frames];
                for (int f = 0; f < frames; f++)
                {
                    double sum = 0;
                    int offset = _cutAt + f * frame;
                    for (int i = 0; i < frame; i++)
                    {
                        float sample = Samples[offset + i];
                        sum += sample * sample;
                    }

                    levels[f] = Math.Sqrt(sum / frame);
                }

                var sorted = (double[])levels.Clone();
                Array.Sort(sorted);
                double pauseLevel = Math.Max(silenceThreshold, sorted[(int)(sorted.Length * 0.9)] * 0.15);
                const int PauseFrames = 15; // 300 ms
                int minFrame = rate * 6 / 5 / frame;
                int quiet = 0;
                for (int f = 0; f < frames; f++)
                {
                    quiet = levels[f] < pauseLevel ? quiet + 1 : 0;
                    if (quiet >= PauseFrames && f >= minFrame)
                    {
                        int cut = _cutAt + (f - PauseFrames / 2) * frame;
                        float[] piece = Samples.GetRange(_cutAt, cut - _cutAt).ToArray();
                        _cutAt = cut;
                        return piece;
                    }
                }

                return null;
            }

            /// <summary>After the release (no more samples come): what was not sent as a piece.</summary>
            public float[] TakeTail() => Samples.GetRange(_cutAt, Samples.Count - _cutAt).ToArray();

            public float[] AllSamples() => Samples.ToArray();

            public Task<string>[] Pieces()
            {
                lock (_gate)
                {
                    return _pieces.ToArray();
                }
            }

            /// <summary>Sends a piece to recognition; when it is back, the text so far goes to the app as «[prompter-partial]».</summary>
            public void Recognize(float[] piece, RuntimeOptions options, string chunksDirectory)
            {
                Task<string> task;
                lock (_gate)
                {
                    int part = _pieces.Count + 1;
                    int rate = Rate;
                    task = Task.Run(() => RecognizePrompterPiece(piece, rate, Id, part, options, chunksDirectory));
                    _pieces.Add(task);
                }

                task.ContinueWith(_ => PrintPartial(), TaskScheduler.Default);
            }

            private void PrintPartial()
            {
                string text;
                lock (_gate)
                {
                    var done = new List<string>();
                    int ready = 0;
                    foreach (Task<string> piece in _pieces)
                    {
                        if (!piece.IsCompleted)
                        {
                            break;
                        }

                        ready++;
                        if (piece.Status == TaskStatus.RanToCompletion && !string.IsNullOrWhiteSpace(piece.Result))
                        {
                            done.Add(piece.Result.Trim());
                        }
                    }

                    if (ready <= _printed)
                    {
                        return;
                    }

                    _printed = ready;
                    text = string.Join(" ", done);
                }

                if (text.Length > 0 && !_dropped && !Finished)
                {
                    Console.WriteLine("[prompter-partial] " + text.Replace('\r', ' ').Replace('\n', ' '));
                }
            }
        }

        /// <summary>
        /// Cuts the buffered audio at a pause between ChunkSeconds and MaxChunkSeconds, so words and
        /// phrases are not split at a fixed 5 s border (the model then guesses the cut word, often wrong).
        /// Without a pause the chunk is cut at the quietest moment once MaxChunkSeconds is reached.
        /// </summary>
        private static float[] TakeChunkAtPause(ChunkState state, RuntimeOptions options)
        {
            int rate = state.SampleRate;
            int minSamples = rate * options.ChunkSeconds;
            int maxSamples = rate * Math.Max(options.ChunkSeconds, options.MaxChunkSeconds);
            if (state.Samples.Count < minSamples)
            {
                return null;
            }

            int frameSamples = Math.Max(1, rate / 50); // 20 ms
            int available = Math.Min(state.Samples.Count, maxSamples);
            int frames = available / frameSamples;
            var levels = new double[frames];
            for (int frame = 0; frame < frames; frame++)
            {
                double sum = 0;
                int offset = frame * frameSamples;
                for (int i = 0; i < frameSamples; i++)
                {
                    float sample = state.Samples[offset + i];
                    sum += sample * sample;
                }

                levels[frame] = Math.Sqrt(sum / frameSamples);
            }

            // A pause is relative to the speech level: mic noise floors differ a lot between headsets.
            var sorted = (double[])levels.Clone();
            Array.Sort(sorted);
            double speechLevel = sorted.Length > 0 ? sorted[(int)(sorted.Length * 0.9)] : 0;
            double pauseLevel = Math.Max(options.SilenceThreshold, speechLevel * 0.15);

            const int PauseFrames = 15; // 300 ms
            int minFrame = minSamples / frameSamples;
            int quiet = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                quiet = levels[frame] < pauseLevel ? quiet + 1 : 0;
                if (quiet >= PauseFrames && frame >= minFrame)
                {
                    return CutChunk(state, (frame - PauseFrames / 2) * frameSamples);
                }
            }

            if (state.Samples.Count < maxSamples)
            {
                return null;
            }

            int bestFrame = frames;
            double bestSum = double.MaxValue;
            for (int frame = Math.Max(minFrame, PauseFrames); frame <= frames; frame++)
            {
                double sum = 0;
                for (int i = frame - PauseFrames; i < frame; i++)
                {
                    sum += levels[i];
                }

                if (sum < bestSum)
                {
                    bestSum = sum;
                    bestFrame = frame - PauseFrames / 2;
                }
            }

            return CutChunk(state, bestFrame * frameSamples);
        }

        private static float[] CutChunk(ChunkState state, int length)
        {
            length = Math.Max(1, Math.Min(length, state.Samples.Count));
            float[] chunk = state.Samples.GetRange(0, length).ToArray();
            state.LastCutStart = state.StartSeconds;
            state.Samples.RemoveRange(0, length);
            state.Clock.Removed(length, state.SampleRate);
            return chunk;
        }

        private static double SpeechLevel(float[] samples)
        {
            int frames = samples.Length / VadFrameSamples;
            if (frames == 0)
            {
                return 0;
            }

            var levels = new double[frames];
            for (int frame = 0; frame < frames; frame++)
            {
                double sum = 0;
                int offset = frame * VadFrameSamples;
                for (int i = 0; i < VadFrameSamples; i++)
                {
                    float sample = samples[offset + i];
                    sum += sample * sample;
                }

                levels[frame] = Math.Sqrt(sum / VadFrameSamples);
            }

            Array.Sort(levels);
            return levels[(int)(frames * 0.95)];
        }

        private static void SttWorkerLoop(BlockingCollection<SttJob> jobs, RuntimeOptions options)
        {
            var lastTextBySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var job in jobs.GetConsumingEnumerable())
            {
                try
                {
                    double lagSeconds = (DateTime.UtcNow - job.CreatedAtUtc).TotalSeconds;
                    Metrics.LastLagSeconds = lagSeconds;

                    // Real-time hints are useless minutes late: skip stale chunks so the pipeline catches up.
                    if (options.MaxSttLagSeconds > 0 && lagSeconds > options.MaxSttLagSeconds)
                    {
                        Interlocked.Increment(ref Metrics.DroppedChunks);
                        Console.WriteLine("[stt-drop] source=" + job.Source + " stale chunk skipped, lag=" + lagSeconds.ToString("0") + "s");
                        continue;
                    }

                    lastTextBySource.TryGetValue(job.Source, out string previousText);
                    string transcript = Transcribe(job, options, previousText);
                    // On silence or music the model sometimes returns only symbols ("❤", "..."): no letters, no speech.
                    if (string.IsNullOrWhiteSpace(transcript) || !transcript.Any(char.IsLetterOrDigit) || IsPromptEcho(transcript, options))
                    {
                        continue;
                    }

                    lastTextBySource[job.Source] = transcript;
                    // «[t=12.3+6.4]»: where the chunk starts in the kept sound of the meeting and how long it is (MeetingAudio.cs);
                    // «Кто говорит» finds the voice of a line by them.
                    string at = job.StartSeconds >= 0
                        ? "[t=" + job.StartSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) +
                          "+" + job.LengthSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "] "
                        : string.Empty;
                    Console.WriteLine("[stt][" + job.Source + "] " + at + transcript.Replace('\r', ' ').Replace('\n', ' '));
                }
                catch (Exception ex)
                {
                    if (options.SttErrorCounter != null)
                    {
                        options.SttErrorCounter();
                    }
                    Console.WriteLine("[stt-error][" + job.Source + "] " + ex.Message);
                }
                finally
                {
                    DeleteChunkFiles(job.WavPath, options);
                }
            }
        }

        /// <summary>
        /// With --lang auto every source (system sound, microphone, a file) starts with automatic language detection
        /// and locks onto the language once it is clear (see AutoLanguage.cs): per-chunk detection on short chunks
        /// flips between close languages such as Russian and Ukrainian, a locked language does not.
        /// </summary>
        private static string Transcribe(SttJob job, RuntimeOptions options, string previousText)
        {
            if (!AutoLanguage.IsAuto(options.Language))
            {
                return TranscribeWithEngine(job, options, previousText);
            }

            string locked = AutoLanguage.LockedFor(job.Source);
            RuntimeOptions effective = options.WithLanguage(locked ?? AutoLanguage.Auto);
            AutoLanguage.LastDetected = null;
            string text = TranscribeWithEngine(job, effective, previousText);
            if (locked == null)
            {
                string language = AutoLanguage.Vote(job.Source, AutoLanguage.LastDetected ?? AutoLanguage.FromText(text));
                if (language != null)
                {
                    Console.WriteLine("[stt-lang][" + job.Source + "] " + language);
                }
            }

            return text;
        }

        private static string TranscribeWithEngine(SttJob job, RuntimeOptions options, string previousText)
        {
            if (!options.UseApiStt)
            {
                return TranscribeLocally(job, options, previousText);
            }

            try
            {
                return TranscribeViaApi(job.WavPath, options, previousText);
            }
            catch (Exception ex) when (options.WhisperEnabled)
            {
                Console.WriteLine("[stt-fallback][" + job.Source + "] API failed, using local whisper: " + ex.Message);
                return TranscribeLocally(job, options, previousText);
            }
        }

        private static string TranscribeLocally(SttJob job, RuntimeOptions options, string previousText)
        {
            string serverUrl = WhisperServerUrl;
            if (serverUrl != null)
            {
                try
                {
                    return TranscribeViaWhisperServer(serverUrl, job.WavPath, options, previousText);
                }
                catch (Exception ex)
                {
                    if (WhisperServerProcess == null || WhisperServerProcess.HasExited)
                    {
                        WhisperServerUrl = null;
                    }

                    Console.WriteLine("[stt-fallback][" + job.Source + "] whisper-server failed, using whisper-cli: " + ex.Message);
                }
            }

            return RunWhisperCpp(job.WavPath, options);
        }

        /// <summary>
        /// whisper-server keeps the model in memory (whisper-cli reloads it for every chunk) and takes the
        /// prompt as UTF-8 over HTTP, so the Russian priming phrase and the glossary reach the model intact.
        /// </summary>
        private static void StartWhisperServer(RuntimeOptions options)
        {
            string serverPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.WhisperBinPath)), OperatingSystem.IsWindows() ? "whisper-server.exe" : "whisper-server");
            if (!File.Exists(serverPath))
            {
                return;
            }

            int port;
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            int threads = Math.Max(4, Math.Min(8, Environment.ProcessorCount / 2));
            var process = new Process();
            process.StartInfo.FileName = serverPath;
            process.StartInfo.Arguments = string.Format(
                "-m \"{0}\" -l {1} -t {2} -nt -sns --host 127.0.0.1 --port {3}",
                options.WhisperModelPath,
                options.Language,
                threads,
                port);
            process.StartInfo.WorkingDirectory = Path.GetDirectoryName(serverPath);
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.CreateNoWindow = true;
            process.OutputDataReceived += (_, __) => { };
            process.ErrorDataReceived += (_, __) => { };

            try
            {
                process.Start();
                TieToThisProcess(process);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                AppDomain.CurrentDomain.ProcessExit += (_, __) => StopWhisperServer();

                // The server opens the port only after the model is loaded.
                string url = "http://127.0.0.1:" + port;
                DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                while (DateTime.UtcNow < deadline && !process.HasExited)
                {
                    try
                    {
                        using (var probe = new System.Net.Sockets.TcpClient())
                        {
                            probe.Connect(IPAddress.Loopback, port);
                        }

                        WhisperServerProcess = process;
                        WhisperServerUrl = url;
                        return;
                    }
                    catch (System.Net.Sockets.SocketException)
                    {
                        Thread.Sleep(250);
                    }
                }

                Console.WriteLine("[stt-error] whisper-server did not start, falling back to whisper-cli.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[stt-error] whisper-server failed to start: " + ex.Message);
            }

            WhisperServerProcess = process;
            StopWhisperServer();
        }

        private static void StopWhisperServer()
        {
            Process process = WhisperServerProcess;
            WhisperServerUrl = null;
            WhisperServerProcess = null;
            try
            {
                if (process != null && !process.HasExited)
                {
                    process.Kill();
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// ProcessExit never runs when DesktopCapture is killed (installer, Task Manager, a crash), and an orphaned
        /// whisper-server keeps the model in memory and ggml-*.dll locked. A job that kills its processes when its
        /// last handle closes ends whisper-server together with DesktopCapture, however DesktopCapture ends.
        /// </summary>
        private static void TieToThisProcess(Process child)
        {
            // Job objects are Windows-only; on macOS the replio-audio helpers and whisper-server are stopped by ProcessExit.
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            try
            {
                if (ChildProcessJob == IntPtr.Zero)
                {
                    IntPtr job = CreateJobObject(IntPtr.Zero, null);
                    if (job == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("CreateJobObject failed: " + Marshal.GetLastWin32Error());
                    }

                    var info = new JobObjectExtendedLimitInformation();
                    info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                    int length = Marshal.SizeOf(typeof(JobObjectExtendedLimitInformation));
                    IntPtr buffer = Marshal.AllocHGlobal(length);
                    try
                    {
                        Marshal.StructureToPtr(info, buffer, false);
                        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, buffer, (uint)length))
                        {
                            int error = Marshal.GetLastWin32Error();
                            CloseHandle(job);
                            throw new InvalidOperationException("SetInformationJobObject failed: " + error);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }

                    ChildProcessJob = job;
                }

                if (!AssignProcessToJobObject(ChildProcessJob, child.Handle))
                {
                    throw new InvalidOperationException("AssignProcessToJobObject failed: " + Marshal.GetLastWin32Error());
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[stt-warn] whisper-server is not tied to DesktopCapture and may outlive a kill: " + ex.Message);
            }
        }

        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;

        // Never closed: the handle goes away with DesktopCapture, and that is what ends the job's processes.
        private static IntPtr ChildProcessJob = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private static string TranscribeViaWhisperServer(string serverUrl, string wavPath, RuntimeOptions options, string previousText)
        {
            using (var content = new MultipartFormDataContent())
            {
                var file = new ByteArrayContent(File.ReadAllBytes(wavPath));
                file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                content.Add(file, "file", Path.GetFileName(wavPath));
                content.Add(new StringContent("0.0"), "temperature");
                // verbose_json also names the detected language, which auto mode needs to lock onto it.
                content.Add(new StringContent(AutoLanguage.IsAuto(options.Language) ? "verbose_json" : "json"), "response_format");
                content.Add(new StringContent(options.Language), "language");
                string prompt = BuildContinuityPrompt("whisper.cpp", options, previousText);
                if (prompt.Length > 0)
                {
                    content.Add(new StringContent(prompt, Encoding.UTF8), "prompt");
                }

                using (HttpResponseMessage response = LocalWhisperHttpClient.PostAsync(serverUrl + "/inference", content).GetAwaiter().GetResult())
                {
                    string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException("whisper-server " + (int)response.StatusCode + ": " + Truncate(body, 300));
                    }

                    return ParseTranscriptionResponse(body);
                }
            }
        }

        /// <summary>
        /// REPLIO_STT_HEADERS = «Name=Value;Name=Value»: the Replio gateway wants the device, the app version and the
        /// recording session with each request. Passed through the environment like the key.
        /// </summary>
        private static readonly KeyValuePair<string, string>[] ExtraSttHeaders =
            (Environment.GetEnvironmentVariable("REPLIO_STT_HEADERS") ?? string.Empty)
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split(new[] { '=' }, 2))
                .Where(parts => parts.Length == 2 && parts[0].Trim().Length > 0)
                .Select(parts => new KeyValuePair<string, string>(parts[0].Trim(), parts[1].Trim()))
                .ToArray();

        private static string TranscribeViaApi(string wavPath, RuntimeOptions options, string previousText)
        {
            string url = options.SttApiUrl.TrimEnd('/') + "/audio/transcriptions";
            byte[] audio = File.ReadAllBytes(wavPath);
            string prompt = BuildContinuityPrompt(options.SttApiModel, options, previousText);

            for (int attempt = 1; ; attempt++)
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.SttApiKey);
                    foreach (var header in ExtraSttHeaders)
                    {
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }

                    if (options.IsPrompterRequest && options.PrompterPurpose)
                    {
                        // The add-on «Суфлёр» (or its trial) pays for the phrase; the live recognition goes without it.
                        request.Headers.TryAddWithoutValidation("X-Replio-Purpose", "prompter");
                    }

                    request.Content = SttApiUsesJsonBody
                        ? BuildJsonTranscriptionBody(audio, options, prompt)
                        : BuildMultipartTranscriptionBody(audio, Path.GetFileName(wavPath), options, prompt);

                    using (HttpResponseMessage response = SttHttpClient.Send(request))
                    using (var reader = new StreamReader(response.Content.ReadAsStream(), Encoding.UTF8))
                    {
                        string body = reader.ReadToEnd();
                        int status = (int)response.StatusCode;
                        if (response.IsSuccessStatusCode)
                        {
                            return ParseTranscriptionResponse(body);
                        }

                        // Some gateways accept only one body format: switch once and retry.
                        if (attempt == 1 && (status == 400 || status == 415 || status == 422))
                        {
                            SttApiUsesJsonBody = !SttApiUsesJsonBody;
                            continue;
                        }

                        if (attempt <= 2 && (status == 408 || status == 429 || status >= 500))
                        {
                            Thread.Sleep(800 * attempt);
                            continue;
                        }

                        throw new InvalidOperationException("STT API " + status + ": " + Truncate(body, 300));
                    }
                }
            }
        }

        private static HttpContent BuildMultipartTranscriptionBody(byte[] audio, string fileName, RuntimeOptions options, string prompt)
        {
            var content = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(audio);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            content.Add(fileContent, "file", fileName);
            content.Add(new StringContent(options.SttApiModel), "model");
            content.Add(new StringContent("json"), "response_format");
            if (!string.IsNullOrWhiteSpace(options.Language) && !string.Equals(options.Language, "auto", StringComparison.OrdinalIgnoreCase))
            {
                content.Add(new StringContent(options.Language), "language");
            }

            if (!string.IsNullOrWhiteSpace(prompt))
            {
                content.Add(new StringContent(prompt), "prompt");
            }

            return content;
        }

        private static HttpContent BuildJsonTranscriptionBody(byte[] audio, RuntimeOptions options, string prompt)
        {
            var payload = new Dictionary<string, object>
            {
                ["model"] = options.SttApiModel,
                ["file"] = "data:audio/wav;base64," + Convert.ToBase64String(audio),
                ["response_format"] = "json"
            };
            if (!string.IsNullOrWhiteSpace(options.Language) && !string.Equals(options.Language, "auto", StringComparison.OrdinalIgnoreCase))
            {
                payload["language"] = options.Language;
            }

            if (!string.IsNullOrWhiteSpace(prompt))
            {
                payload["prompt"] = prompt;
            }

            return new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        }

        private static string ParseTranscriptionResponse(string body)
        {
            string trimmed = (body ?? string.Empty).Trim();
            if (!trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                return trimmed;
            }

            using (JsonDocument document = JsonDocument.Parse(trimmed))
            {
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("status", out JsonElement status) &&
                    status.ValueKind == JsonValueKind.String &&
                    string.Equals(status.GetString(), "processing", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("asynchronous STT models are not supported for live transcription");
                }

                if (root.TryGetProperty("usage", out JsonElement usage) &&
                    usage.ValueKind == JsonValueKind.Object &&
                    usage.TryGetProperty("cost_rub", out JsonElement cost) &&
                    cost.ValueKind == JsonValueKind.Number)
                {
                    Metrics.AddCost(cost.GetDouble());
                }

                if (root.TryGetProperty("language", out JsonElement detected) && detected.ValueKind == JsonValueKind.String)
                {
                    AutoLanguage.LastDetected = AutoLanguage.Normalize(detected.GetString());
                }

                return root.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String
                    ? (text.GetString() ?? string.Empty).Trim()
                    : string.Empty;
            }
        }

        /// <summary>Tail of the previous chunk helps the model keep words that were cut at the chunk border.</summary>
        /// <remarks>
        /// For Russian the prompt also starts with a Russian priming phrase: on short chunks the model
        /// drifts into Ukrainian spelling even with an explicit language. A previous chunk that already
        /// slipped into Ukrainian is not reused, so one bad chunk does not drag the next ones along.
        /// The glossary (names, terms) goes first so the model spells them as the user does.
        /// whisper-cli gets no prompt: its Windows build reads argv in the ANSI code page and would
        /// garble Cyrillic, so prompts reach local whisper only through whisper-server.
        /// </remarks>
        private static string BuildContinuityPrompt(string model, RuntimeOptions options, string previousText)
        {
            if (model.IndexOf("diarize", StringComparison.OrdinalIgnoreCase) >= 0 ||
                model.StartsWith("aiesa/", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            bool russian = string.Equals(options.Language, "ru", StringComparison.OrdinalIgnoreCase);
            string text = (previousText ?? string.Empty).Trim();
            if (russian && text.IndexOfAny(UkrainianOnlyLetters) >= 0)
            {
                text = string.Empty;
            }

            if (text.Length > 200)
            {
                text = text.Substring(text.Length - 200);
            }

            var parts = new List<string>();
            if (russian)
            {
                parts.Add(RussianPrimingPrompt);
            }

            if (!string.IsNullOrWhiteSpace(options.SttGlossary))
            {
                parts.Add((russian ? "Термины: " : "Terms: ") + options.SttGlossary.Trim() + ".");
            }

            parts.Add(text);
            return string.Join(" ", parts).Trim();
        }

        private const string RussianPrimingPrompt = "Разговор на русском языке.";

        /// <summary>
        /// On music or noise without speech whisper often returns its own prompt («Разговор на русском языке.»,
        /// the glossary): a reply of three or more words that all come from the priming phrase and the glossary is no speech.
        /// </summary>
        private static bool IsPromptEcho(string text, RuntimeOptions options)
        {
            string[] words = PromptWords(text);
            if (words.Length < 3)
            {
                return false;
            }

            var promptWords = new HashSet<string>(PromptWords(RussianPrimingPrompt + " Термины Terms " + options.SttGlossary), StringComparer.Ordinal);
            return words.All(promptWords.Contains);
        }

        private static string[] PromptWords(string text) =>
            new string((text ?? string.Empty).ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        private static readonly char[] UkrainianOnlyLetters = { 'і', 'ї', 'є', 'ґ', 'І', 'Ї', 'Є', 'Ґ' };

        private static string RunWhisperCpp(string wavPath, RuntimeOptions options)
        {
            string outPrefix = Path.Combine(
                Path.GetDirectoryName(wavPath),
                Path.GetFileNameWithoutExtension(wavPath) + "-whisper");

            // -nt: no timestamps, -sns: suppress non-speech tokens ([музыка], (аплодисменты) ...).
            string arguments = string.Format(
                "-m \"{0}\" -f \"{1}\" -l {2} -np -nt -sns -otxt -of \"{3}\"",
                options.WhisperModelPath,
                wavPath,
                options.Language,
                outPrefix);

            using (var process = new Process())
            {
                process.StartInfo.FileName = options.WhisperBinPath;
                process.StartInfo.Arguments = arguments;
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                process.StartInfo.StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                process.StartInfo.CreateNoWindow = true;

                process.Start();
                var stderrTask = process.StandardError.ReadToEndAsync();
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = stderrTask.Result;
                process.WaitForExit();

                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        "whisper.cpp exit code " + process.ExitCode + ". stderr: " + Truncate(stderr, 300));
                }

                // «auto-detected language: ru (p = 0.97)»
                AutoLanguage.LastDetected = AutoLanguage.FromWhisperLog(stderr) ?? AutoLanguage.LastDetected;

                string txtPath = outPrefix + ".txt";
                if (File.Exists(txtPath))
                {
                    return File.ReadAllText(txtPath, Encoding.UTF8).Trim();
                }

                return (stdout ?? string.Empty).Trim();
            }
        }

        private static void DeleteChunkFiles(string wavPath, RuntimeOptions options)
        {
            if (options.KeepChunks || string.IsNullOrWhiteSpace(wavPath))
            {
                return;
            }

            TryDelete(wavPath);
            TryDelete(Path.Combine(
                Path.GetDirectoryName(wavPath),
                Path.GetFileNameWithoutExtension(wavPath) + "-whisper.txt"));
        }

        private static void DeleteLeftoverChunks(string chunksDirectory)
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles(chunksDirectory, "*-system-*.*")
                    .Concat(Directory.EnumerateFiles(chunksDirectory, "*-mic-*.*")))
                {
                    if (File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddHours(-12))
                    {
                        TryDelete(path);
                    }
                }
            }
            catch (Exception)
            {
                // Cleanup is best effort.
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // A locked file is removed on the next run.
            }
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            {
                return value ?? string.Empty;
            }

            return value.Substring(0, maxLength) + "...";
        }

        private static RuntimeOptions ParseOptions(string[] args)
        {
            var options = new RuntimeOptions
            {
                ChunkSeconds = 5,
                MaxChunkSeconds = 10,
                Language = "ru",
                SttChunksDirectory = Path.Combine(".", "stt-chunks"),
                SoakMinutes = 0,
                SilenceThreshold = 0.004,
                MaxSttLagSeconds = 60
            };

            int i = 0;
            while (i < args.Length)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--whisper-bin":
                        i++;
                        options.WhisperBinPath = i < args.Length ? args[i] : null;
                        break;
                    case "--whisper-model":
                        i++;
                        options.WhisperModelPath = i < args.Length ? args[i] : null;
                        break;
                    case "--chunk-seconds":
                        i++;
                        if (i < args.Length && int.TryParse(args[i], out int seconds) && seconds > 0)
                        {
                            options.ChunkSeconds = seconds;
                        }
                        break;
                    case "--max-chunk-seconds":
                        i++;
                        if (i < args.Length && int.TryParse(args[i], out int maxSeconds) && maxSeconds > 0)
                        {
                            options.MaxChunkSeconds = maxSeconds;
                        }
                        break;
                    case "--stt-glossary":
                        i++;
                        string glossary = i < args.Length ? args[i].Trim() : string.Empty;
                        options.SttGlossary = glossary.Length <= 300 ? glossary : glossary.Substring(0, 300);
                        break;
                    case "--lang":
                        i++;
                        // «auto» detects the language per source and then locks onto it (AutoLanguage.cs).
                        options.Language = i < args.Length && !string.IsNullOrWhiteSpace(args[i])
                            ? args[i].Trim().ToLowerInvariant()
                            : "ru";
                        break;
                    case "--stt-dir":
                        i++;
                        options.SttChunksDirectory = i < args.Length ? args[i] : Path.Combine(".", "stt-chunks");
                        break;
                    case "--soak-minutes":
                        i++;
                        if (i < args.Length && int.TryParse(args[i], out int soakMinutes) && soakMinutes > 0)
                        {
                            options.SoakMinutes = soakMinutes;
                        }
                        break;
                    case "--soak-report":
                        i++;
                        options.SoakReportPath = i < args.Length ? args[i] : null;
                        break;
                    case "--silence-threshold":
                        i++;
                        if (i < args.Length && double.TryParse(args[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double threshold) && threshold >= 0)
                        {
                            options.SilenceThreshold = threshold;
                        }
                        break;
                    case "--max-stt-lag":
                        i++;
                        if (i < args.Length && int.TryParse(args[i], out int maxLag) && maxLag >= 0)
                        {
                            options.MaxSttLagSeconds = maxLag;
                        }
                        break;
                    case "--keep-chunks":
                        options.KeepChunks = true;
                        break;
                    case "--audio-out":
                        // «<base>.mic.ogg» and «<base>.system.ogg»: the meeting's sound for the player (MeetingAudio.cs).
                        i++;
                        options.AudioOutBase = i < args.Length ? args[i] : null;
                        break;
                    case "--stt-provider":
                        i++;
                        options.UseApiStt = i < args.Length && string.Equals(args[i], "api", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "--stt-api-url":
                        i++;
                        options.SttApiUrl = i < args.Length ? args[i] : null;
                        break;
                    case "--stt-api-model":
                        i++;
                        options.SttApiModel = i < args.Length ? args[i] : null;
                        break;
                    case "--transcribe-file":
                        i++;
                        options.TranscribeFilePath = i < args.Length ? args[i] : null;
                        break;
                    case "--separate-voices":
                        i++;
                        options.SeparateVoicesPath = i < args.Length ? args[i] : null;
                        break;
                    case "--voice-models":
                        i++;
                        options.VoiceModelsDirectory = i < args.Length ? args[i] : null;
                        break;
                    case "--voices":
                        i++;
                        if (i < args.Length && int.TryParse(args[i], out int voices))
                        {
                            options.VoiceCount = Math.Max(0, Math.Min(12, voices));
                        }
                        break;
                    case "--mic-device":
                        i++;
                        options.MicDevice = i < args.Length ? args[i] : null;
                        break;
                    case "--system-device":
                        i++;
                        options.SystemDevice = i < args.Length ? args[i] : null;
                        break;
                    case "--list-devices":
                        options.ListDevices = true;
                        break;
                    case "--play":
                        i++;
                        options.PlayFile = i < args.Length ? args[i] : null;
                        break;
                    case "--meter":
                        i++;
                        if (i < args.Length && int.TryParse(args[i], out int meterSeconds) && meterSeconds > 0)
                        {
                            options.MeterSeconds = meterSeconds;
                        }

                        break;
                    case "--mic-bridge":
                        options.MicBridge = true;
                        break;
                    case "--bridge-gate":
                        i++;
                        options.BridgeGateClosed = i < args.Length && string.Equals(args[i], "closed", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "--prompter-stt-model":
                        i++;
                        options.PrompterSttModel = i < args.Length ? args[i] : null;
                        break;
                    case "--prompter-purpose":
                        options.PrompterPurpose = true;
                        break;
                    case "--meter-cable":
                        options.MeterCable = true;
                        break;
                    case "--bridge-output":
                        i++;
                        options.BridgeOutput = i < args.Length ? args[i] : null;
                        break;
                    case "--bridge-stats":
                        options.BridgeStats = true;
                        break;
                    default:
                        if (!arg.StartsWith("--") && string.IsNullOrWhiteSpace(options.OutputPath))
                        {
                            options.OutputPath = arg;
                        }
                        break;
                }

                i++;
            }

            if (!string.IsNullOrWhiteSpace(options.WhisperBinPath) || !string.IsNullOrWhiteSpace(options.WhisperModelPath))
            {
                if (string.IsNullOrWhiteSpace(options.WhisperBinPath) || string.IsNullOrWhiteSpace(options.WhisperModelPath))
                {
                    throw new ArgumentException("Both --whisper-bin and --whisper-model are required together.");
                }
            }

            return options;
        }

        private static float[] DecodeToMonoFloat(byte[] buffer, int bytesRecorded, WaveFormat format)
        {
            int channels = Math.Max(1, format.Channels);
            int bitsPerSample = format.BitsPerSample;
            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0)
            {
                return Array.Empty<float>();
            }

            int frameSize = bytesPerSample * channels;
            if (frameSize <= 0)
            {
                return Array.Empty<float>();
            }

            int frames = bytesRecorded / frameSize;
            var result = new float[frames];

            for (int frame = 0; frame < frames; frame++)
            {
                float sum = 0f;
                int frameOffset = frame * frameSize;
                for (int channel = 0; channel < channels; channel++)
                {
                    int sampleOffset = frameOffset + (channel * bytesPerSample);
                    sum += ReadSampleAsFloat(buffer, sampleOffset, bitsPerSample, format.Encoding);
                }

                result[frame] = sum / channels;
            }

            return result;
        }

        private static float ReadSampleAsFloat(byte[] buffer, int offset, int bitsPerSample, WaveFormatEncoding encoding)
        {
            if (encoding == WaveFormatEncoding.IeeeFloat && bitsPerSample == 32)
            {
                return BitConverter.ToSingle(buffer, offset);
            }

            if (bitsPerSample == 16)
            {
                return BitConverter.ToInt16(buffer, offset) / 32768f;
            }

            if (bitsPerSample == 24)
            {
                int value = (buffer[offset + 2] << 16) | (buffer[offset + 1] << 8) | buffer[offset];
                if ((value & 0x800000) != 0)
                {
                    value |= unchecked((int)0xFF000000);
                }

                return value / 8388608f;
            }

            if (bitsPerSample == 32)
            {
                return BitConverter.ToInt32(buffer, offset) / 2147483648f;
            }

            return 0f;
        }

        private static float FindPeak(float[] samples)
        {
            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float abs = Math.Abs(samples[i]);
                if (abs > peak)
                {
                    peak = abs;
                }
            }

            return peak;
        }

        private static float[] ResampleTo16000(float[] source, int sourceRate)
        {
            if (source == null || source.Length == 0 || sourceRate <= 0)
            {
                return Array.Empty<float>();
            }

            if (sourceRate == WhisperTargetSampleRate)
            {
                return source;
            }

            double ratio = (double)WhisperTargetSampleRate / sourceRate;
            int targetLength = (int)Math.Max(1, Math.Round(source.Length * ratio));
            var target = new float[targetLength];

            for (int i = 0; i < targetLength; i++)
            {
                double sourcePos = i / ratio;
                int left = (int)Math.Floor(sourcePos);
                int right = Math.Min(left + 1, source.Length - 1);
                double frac = sourcePos - left;
                double interpolated = (source[left] * (1.0 - frac)) + (source[right] * frac);
                target[i] = ClampSample((float)interpolated);
            }

            return target;
        }

        private static void WriteMono16kWav(string path, float[] samples)
        {
            var format = new WaveFormat(WhisperTargetSampleRate, 16, 1);
            using (var writer = new WaveFileWriter(path, format))
            {
                var buffer = new byte[samples.Length * 2];
                int offset = 0;
                for (int i = 0; i < samples.Length; i++)
                {
                    short sample = (short)Math.Round(ClampSample(samples[i]) * short.MaxValue);
                    var bytes = BitConverter.GetBytes(sample);
                    buffer[offset++] = bytes[0];
                    buffer[offset++] = bytes[1];
                }

                writer.Write(buffer, 0, buffer.Length);
            }
        }

        private static float ClampSample(float value)
        {
            if (value > 1f)
            {
                return 1f;
            }

            if (value < -1f)
            {
                return -1f;
            }

            return value;
        }

        private static string BuildMicPath(string systemPath)
        {
            string directory = Path.GetDirectoryName(systemPath);
            string name = Path.GetFileNameWithoutExtension(systemPath);
            string ext = Path.GetExtension(systemPath);
            if (string.IsNullOrWhiteSpace(ext))
            {
                ext = ".wav";
            }

            return Path.Combine(directory, name + "-mic" + ext);
        }

        private static void WriteSoakReport(
            RuntimeOptions options,
            DateTime startedAtUtc,
            DateTime endedAtUtc,
            bool autoStop,
            bool manualStop,
            bool hadSystemCaptureError,
            bool hadMicCaptureError,
            bool hadSttError,
            bool sttWorkerFinished,
            bool deviceCheckEvaluated,
            bool deviceCheckPass,
            AudioEndpointSnapshot before,
            AudioEndpointSnapshot after,
            int systemChunks,
            int micChunks,
            bool soakDurationReached,
            bool soakPass)
        {
            var builder = new StringBuilder();
            builder.AppendLine("{");
            builder.AppendLine("  \"version\": 1,");
            builder.AppendLine("  \"mode\": \"desktop-capture-soak\",");
            builder.AppendLine("  \"startedAtUtc\": \"" + startedAtUtc.ToString("o") + "\",");
            builder.AppendLine("  \"endedAtUtc\": \"" + endedAtUtc.ToString("o") + "\",");
            builder.AppendLine("  \"durationSeconds\": " + ((endedAtUtc - startedAtUtc).TotalSeconds).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + ",");
            builder.AppendLine("  \"soak\": {");
            builder.AppendLine("    \"enabled\": " + (options.SoakMinutes > 0 ? "true" : "false") + ",");
            builder.AppendLine("    \"targetMinutes\": " + options.SoakMinutes + ",");
            builder.AppendLine("    \"durationReached\": " + (soakDurationReached ? "true" : "false") + ",");
            builder.AppendLine("    \"autoStop\": " + (autoStop ? "true" : "false") + ",");
            builder.AppendLine("    \"manualStop\": " + (manualStop ? "true" : "false") + ",");
            builder.AppendLine("    \"result\": \"" + (soakPass ? "PASS" : "FAIL") + "\"");
            builder.AppendLine("  },");
            builder.AppendLine("  \"capture\": {");
            builder.AppendLine("    \"chunkSeconds\": " + options.ChunkSeconds + ",");
            builder.AppendLine("    \"systemChunks\": " + systemChunks + ",");
            builder.AppendLine("    \"micChunks\": " + micChunks + ",");
            builder.AppendLine("    \"hadSystemCaptureError\": " + (hadSystemCaptureError ? "true" : "false") + ",");
            builder.AppendLine("    \"hadMicCaptureError\": " + (hadMicCaptureError ? "true" : "false"));
            builder.AppendLine("  },");
            builder.AppendLine("  \"stt\": {");
            builder.AppendLine("    \"enabled\": " + (options.WhisperEnabled ? "true" : "false") + ",");
            builder.AppendLine("    \"hadSttError\": " + (hadSttError ? "true" : "false") + ",");
            builder.AppendLine("    \"workerFinished\": " + (sttWorkerFinished ? "true" : "false") + ",");
            builder.AppendLine("    \"language\": \"" + EscapeJson(options.Language) + "\"");
            builder.AppendLine("  },");
            builder.AppendLine("  \"deviceCheck\": {");
            builder.AppendLine("    \"evaluated\": " + (deviceCheckEvaluated ? "true" : "false") + ",");
            builder.AppendLine("    \"pass\": " + (deviceCheckPass ? "true" : "false") + ",");
            builder.AppendLine("    \"before\": " + SnapshotToJson(before) + ",");
            builder.AppendLine("    \"after\": " + SnapshotToJson(after));
            builder.AppendLine("  }");
            builder.AppendLine("}");

            File.WriteAllText(options.SoakReportPath, builder.ToString(), Encoding.UTF8);
            Console.WriteLine("[soak] report saved: " + options.SoakReportPath);
        }

        private static string SnapshotToJson(AudioEndpointSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return "null";
            }

            var builder = new StringBuilder();
            builder.Append("{");
            builder.Append("\"deviceId\":\"").Append(EscapeJson(snapshot.DeviceId)).Append("\",");
            builder.Append("\"deviceName\":\"").Append(EscapeJson(snapshot.DeviceName)).Append("\",");
            builder.Append("\"volumePercent\":").Append(snapshot.MasterVolumePercent.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)).Append(",");
            builder.Append("\"muted\":").Append(snapshot.IsMuted ? "true" : "false").Append(",");
            builder.Append("\"sampleRate\":").Append(snapshot.SampleRate).Append(",");
            builder.Append("\"channels\":").Append(snapshot.Channels).Append(",");
            builder.Append("\"bitsPerSample\":").Append(snapshot.BitsPerSample);
            builder.Append("}");
            return builder.ToString();
        }

        private static string EscapeJson(string value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n")
                .Replace("\t", "\\t");
        }

        private class StreamStats
        {
            public long TotalBytes;
            public float Peak;
        }

        private class ChunkState
        {
            public ChunkState(WaveFormat format)
            {
                SampleRate = format.SampleRate;
                Samples = new List<float>(format.SampleRate * 10);
            }

            public int SampleRate;
            public List<float> Samples;

            /// <summary>Times of the waiting samples on the recording's clock (unused for files, whose time is their position).</summary>
            public readonly ChunkClock Clock = new ChunkClock();

            /// <summary>Where the last chunk cut by <see cref="CutChunk"/> starts on that clock; -1 when unknown.</summary>
            public double LastCutStart = -1;

            /// <summary>Where the waiting samples start; -1 when unknown.</summary>
            public double StartSeconds => Clock.TimeAt(0, SampleRate);

            public void Add(float[] samples, double arrivalSeconds)
            {
                Clock.Added(Samples.Count, samples.Length, SampleRate, arrivalSeconds);
                Samples.AddRange(samples);
            }
        }

        private class SttJob
        {
            public string Source;
            public string WavPath;
            public DateTime CreatedAtUtc;

            /// <summary>Start of the chunk in the meeting's kept sound, seconds; -1 when unknown.</summary>
            public double StartSeconds = -1;

            /// <summary>Length of the chunk, seconds.</summary>
            public double LengthSeconds;
        }

        private class SttMetrics
        {
            public int SilentChunks;
            public int DroppedChunks;
            public volatile int LastLagMilliseconds;
            private long _costMicroRub;

            public double LastLagSeconds
            {
                set { LastLagMilliseconds = (int)Math.Min(int.MaxValue, value * 1000); }
            }

            public double CostRub
            {
                get { return Interlocked.Read(ref _costMicroRub) / 1_000_000d; }
            }

            public void AddCost(double rub)
            {
                Interlocked.Add(ref _costMicroRub, (long)(rub * 1_000_000));
            }

            /// <summary>Age of the oldest queued chunk, or the lag of the last processed one when the queue is empty.</summary>
            public double CurrentLagSeconds(BlockingCollection<SttJob> first, BlockingCollection<SttJob> second)
            {
                DateTime oldest = DateTime.MaxValue;
                foreach (SttJob job in first.ToArray().Concat(ReferenceEquals(first, second) ? Array.Empty<SttJob>() : second.ToArray()))
                {
                    if (job.CreatedAtUtc < oldest)
                    {
                        oldest = job.CreatedAtUtc;
                    }
                }

                return oldest == DateTime.MaxValue
                    ? LastLagMilliseconds / 1000d
                    : (DateTime.UtcNow - oldest).TotalSeconds;
            }
        }

        private class RuntimeOptions
        {
            public string OutputPath;
            public string WhisperBinPath;
            public string WhisperModelPath;
            public int ChunkSeconds;
            public int MaxChunkSeconds;
            public string Language;
            public string SttChunksDirectory;
            public int SoakMinutes;
            public string SoakReportPath;
            public Action SttErrorCounter;
            public double SilenceThreshold;
            public int MaxSttLagSeconds;
            public bool KeepChunks;
            public string AudioOutBase;
            public bool UseApiStt;
            public string SttApiUrl;
            public string SttApiModel;
            public string SttApiKey;
            public string SttGlossary;

            /// <summary>Audio or video file to transcribe instead of recording (see FileTranscription.cs).</summary>
            public string TranscribeFilePath;
            public string SeparateVoicesPath;
            public string VoiceModelsDirectory;
            public int VoiceCount;

            /// <summary>Sound check: print the levels for this many seconds and exit (see Meter.cs).</summary>
            public int MeterSeconds;

            /// <summary>«--meter-cable»: the meter listens to «CABLE Output» instead of the computer's sound.</summary>
            public bool MeterCable;

            /// <summary>Sound check: a WAV to play on the chosen output device while the levels are shown (Windows).</summary>
            public string PlayFile;

            /// <summary>Devices chosen in Settings (empty: the system defaults); see AudioSources.</summary>
            public string MicDevice;
            public string SystemDevice;

            /// <summary>Print the microphones and output devices and exit.</summary>
            public bool ListDevices;

            /// <summary>Run the «Микрофон Replio» bridge into VB-CABLE instead of recording (MicBridge.cs).</summary>
            public bool MicBridge;

            /// <summary>The bridge starts with the room tone instead of the voice (tests).</summary>
            public bool BridgeGateClosed;

            /// <summary>The bridge plays into this output device instead of VB-CABLE (tests); empty = «CABLE Input».</summary>
            public string BridgeOutput;

            /// <summary>The bridge prints «[bridge-stats]» every 2 seconds.</summary>
            public bool BridgeStats;

            /// <summary>Speech model for the prompter phrase (a faster one); empty = the same as the live recognition.</summary>
            public string PrompterSttModel;

            /// <summary>«--prompter-purpose»: prompter requests to the Replio gateway carry «X-Replio-Purpose: prompter».</summary>
            public bool PrompterPurpose;

            /// <summary>These options recognise a prompter phrase (set by ForPrompter).</summary>
            public bool IsPrompterRequest;

            /// <summary>The prompter phrase: Russian, with the prompter's model when one was given.</summary>
            public RuntimeOptions ForPrompter()
            {
                RuntimeOptions copy = WithLanguage("ru");
                copy.IsPrompterRequest = true;
                if (!string.IsNullOrWhiteSpace(PrompterSttModel))
                {
                    copy.SttApiModel = PrompterSttModel;
                }

                return copy;
            }

            /// <summary>The same options with another recognition language (auto mode locks per source).</summary>
            public RuntimeOptions WithLanguage(string language)
            {
                var copy = (RuntimeOptions)MemberwiseClone();
                copy.Language = language;
                return copy;
            }

            public bool WhisperEnabled
            {
                get
                {
                    return !string.IsNullOrWhiteSpace(WhisperBinPath)
                        && !string.IsNullOrWhiteSpace(WhisperModelPath);
                }
            }
        }

        // Filled by From() on Windows only, so the macOS build would warn that the fields are never assigned.
#pragma warning disable CS0649
        internal class AudioEndpointSnapshot
        {
            public string DeviceId;
            public string DeviceName;
            public float MasterVolumePercent;
            public bool IsMuted;
            public int SampleRate;
            public int Channels;
            public int BitsPerSample;
#pragma warning restore CS0649

#if WINDOWS
            public static AudioEndpointSnapshot From(MMDevice device)
            {
                var mix = device.AudioClient.MixFormat;
                return new AudioEndpointSnapshot
                {
                    DeviceId = device.ID,
                    DeviceName = device.FriendlyName,
                    MasterVolumePercent = device.AudioEndpointVolume.MasterVolumeLevelScalar * 100f,
                    IsMuted = device.AudioEndpointVolume.Mute,
                    SampleRate = mix.SampleRate,
                    Channels = mix.Channels,
                    BitsPerSample = mix.BitsPerSample
                };
            }
#endif
        }
    }
}
