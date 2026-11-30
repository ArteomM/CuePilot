using System.Collections.Concurrent;
using System.Globalization;
using System.IO;

namespace ReplioDesktop.Services;

/// <summary>
/// Phone version of the shared capture service (same class and events, so MainViewModel works unchanged).
/// The desktop one runs DesktopCapture; here the phone microphone is read in-process (16 kHz mono), cut into
/// 5–10 s chunks at pauses like DesktopCapture does, and each chunk goes to the speech API (OpenAI-compatible
/// /audio/transcriptions). Recognized lines come out as <see cref="TranscriptReceived"/> from the microphone.
/// </summary>
public class CaptureOrchestratorService
{
    private const int SampleRate = SpeechApiClient.SampleRate;
    private const int FrameSamples = SampleRate / 10;

    /// <summary>Below this level (about -58 dBFS) a frame is silence whatever the background noise.</summary>
    internal const double MinSpeechRms = 0.00125;

    /// <summary>
    /// The phone's live pieces (2026-11-30, «5–6 секунд до распознавания»): a piece is cut at the first pause once it
    /// holds 2 s from the start of the speech, and at 6 s at most, so words show up 2–4 s after they are said instead of
    /// after 5–10 s. Silence before the speech is not sent (only 0.3 s of it, so the first word is whole).
    /// </summary>
    private const int PhonePieceSeconds = 2;
    private const int PhoneMaxPieceSeconds = 6;
    private const int LeadInFrames = 3;

    private readonly object _gate = new();
    private CaptureRun? _run;
    private bool _heldStop;

    /// <summary>Opens the microphone. Set by the Android activity; tests pass their own source.</summary>
    public static Func<IPcmSource>? PcmSourceFactory { get; set; }

    /// <summary>Called with true when a recording starts and false when it has fully stopped (the foreground service).</summary>
    public static Action<bool>? RecordingStateHook { get; set; }

    public event EventHandler<string>? LogLine;
    public event EventHandler<CaptureStats>? StatsUpdated;
    public event EventHandler<TranscriptLine>? TranscriptReceived;
    public event EventHandler<bool>? RunningStateChanged;

    /// <summary>The meeting's sound file is complete (its length in seconds), as on the computer.</summary>
    public event Action<double>? AudioSaved;

    /// <summary>Live level (system sound, microphone) for the computer's recording bar; the phone shows its own level.</summary>
#pragma warning disable CS0067 // Raised only by the computer's capture.
    public event Action<double, double>? LevelUpdated;
#pragma warning restore CS0067

    /// <summary>The computer switches microphones and outputs during a recording; a phone has one microphone.</summary>
    public void SwitchDevice(string kind, string id)
    {
    }

    /// <summary>
    /// The computer's «Суфлёр» talks to DesktopCapture through its stdin and gets its phrases back here; the phone has
    /// no prompter yet, so a command is never taken and no line comes.
    /// </summary>
#pragma warning disable CS0067 // Raised only by the computer's capture.
    public event Action<string>? PrompterLine;
#pragma warning restore CS0067

    public bool SendCommand(string command) => false;

    /// <summary>Phone only: every piece sent to recognition, with its time and result (the recording status on screen).</summary>
    public event EventHandler<SpeechPieceResult>? PieceRecognized;

    /// <summary>The recognizer of the current recording («whisper.cpp Small», «API whisper-1»), empty without one.</summary>
    public string ActiveSpeechName
    {
        get
        {
            lock (_gate)
            {
                return _run?.SpeechName ?? string.Empty;
            }
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _run != null;
            }
        }
    }

    public void Start(CaptureStartOptions options)
    {
        CaptureRun run;
        lock (_gate)
        {
            if (_run != null)
            {
                return;
            }

            _heldStop = false;
            IPcmSource source = PcmSourceFactory?.Invoke() ?? throw new InvalidOperationException("Microphone is not available.");
            run = _run = new CaptureRun(this, options, source);
        }

        RecordingStateHook?.Invoke(true);
        try
        {
            run.Start();
        }
        catch
        {
            Finish(run);
            throw;
        }

        RunningStateChanged?.Invoke(this, true);
        Log(run.SpeechName.Length > 0
            ? "[service] Phone microphone capture started, speech recognition: " + run.SpeechName + "."
            : "[service] Phone microphone capture started without speech recognition (no API key and no downloaded model).");
    }

    /// <summary>No DesktopCapture on the phone: media files in the knowledge base cannot be transcribed by it.</summary>
    public static string? FindCaptureExecutable(string workingDirectory) => null;

    /// <summary>Stops the microphone; the last chunk and the ones still queued are recognized in the background.</summary>
    public void Stop()
    {
        bool held;
        lock (_gate)
        {
            held = _heldStop && _run == null;
            _heldStop = false;
        }

        if (held)
        {
            // Drained by StopAndDrainAsync: the view model learns now that the recording is over.
            RunningStateChanged?.Invoke(this, false);
            Log("[service] Capture stopped.");
            return;
        }

        _ = StopAndDrainAsync(TimeSpan.FromSeconds(20), holdRunningState: false);
    }

    /// <summary>
    /// Stops the microphone and waits until the last chunks are recognized (at most <paramref name="timeout"/>),
    /// so the end of the conversation reaches the session before it is closed. The view model still sees the
    /// recording running until <see cref="Stop"/> (its StopCapture) is called, so the session is closed after the lines.
    /// </summary>
    public Task StopAndDrainAsync(TimeSpan timeout, bool holdRunningState = true)
    {
        CaptureRun? run;
        lock (_gate)
        {
            run = _run;
            if (run != null)
            {
                run.HoldRunningState = holdRunningState;
            }
        }

        return run == null ? Task.CompletedTask : run.StopAsync(timeout);
    }

    public void Kill()
    {
        CaptureRun? run;
        lock (_gate)
        {
            run = _run;
        }

        run?.Abort();
    }

    private void Finish(CaptureRun run)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_run, run))
            {
                return;
            }

            _run = null;
            _heldStop = run.HoldRunningState;
        }

        RecordingStateHook?.Invoke(false);
        if (run.HoldRunningState)
        {
            Log("[service] Microphone stopped, the last chunks are recognized.");
            return;
        }

        RunningStateChanged?.Invoke(this, false);
        Log("[service] Capture stopped.");
    }

    private void Log(string line) => LogLine?.Invoke(this, line);

    /// <summary>Quiet speech (the phone across the table) raised to a normal level for recognition, at most 16 times.</summary>
    internal static short[] Normalize(short[] samples)
    {
        int peak = 1;
        foreach (short sample in samples)
        {
            peak = Math.Max(peak, Math.Abs((int)sample));
        }

        double gain = Math.Min(16, 0.7 * 32767 / peak);
        if (gain <= 1.2)
        {
            return samples;
        }

        var louder = new short[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            louder[i] = (short)Math.Clamp(samples[i] * gain, short.MinValue, short.MaxValue);
        }

        return louder;
    }

    /// <summary>The API when it is on and has a key, otherwise whisper.cpp with the downloaded model, otherwise none.</summary>
    public static ISpeechRecognizer? CreateRecognizer(CaptureStartOptions options)
    {
        if (options.UseApiStt)
        {
            return new SpeechApiClient(options.SttApiUrl, options.SttApiKey, options.SttApiModel, options.Language, options.SttGlossary, options.SttExtraHeaders);
        }

        return !string.IsNullOrWhiteSpace(options.WhisperModel) && File.Exists(options.WhisperModel) && LocalWhisper.IsAvailable
            ? new LocalWhisperRecognizer(options.WhisperModel, options.Language, options.SttGlossary, liveRecording: true)
            : null;
    }

    private void EmitTranscript(string text, DateTime timestamp, double? audioAt = null, double? audioLength = null)
    {
        string cleanedText = TranscriptTextPipeline.CleanRecognizedText(text);
        if (string.IsNullOrWhiteSpace(cleanedText))
        {
            return;
        }

        TranscriptReceived?.Invoke(this, new TranscriptLine
        {
            Source = TranscriptSource.Mic,
            RawText = text,
            SpeakerName = "MIC",
            Text = cleanedText,
            FormattedText = TranscriptTextPipeline.BuildFormattedLine(TranscriptSource.Mic, cleanedText),
            SummaryReadyText = TranscriptTextPipeline.BuildSummaryReadyText("MIC", cleanedText),
            Timestamp = timestamp,
            AudioAt = audioAt,
            AudioLength = audioAt == null ? null : audioLength
        });
    }

    /// <summary>One recording: the microphone thread cuts chunks, the recognizer task sends them in order.</summary>
    private sealed class CaptureRun
    {
        private readonly CaptureOrchestratorService _owner;
        private readonly CaptureStartOptions _options;
        private readonly IPcmSource _source;
        private readonly BlockingCollection<Chunk> _queue = new();
        private readonly CancellationTokenSource _abort = new();
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ISpeechRecognizer? _speech;
        private Thread? _readerThread;
        private Task? _recognizer;
        private volatile bool _stopRequested;
        private int _dropped;
        private string _previousText = string.Empty;
        private DateTime _oldestPendingAt = DateTime.MinValue;

        // The meeting's sound for the player (MeetingAudioFiles), written as the microphone is read.
        private MeetingAudioWriter? _audio;
        private long _samplesRead;

        public bool HoldRunningState { get; set; }

        public CaptureRun(CaptureOrchestratorService owner, CaptureStartOptions options, IPcmSource source)
        {
            _owner = owner;
            _options = options;
            _source = source;
            _speech = CaptureOrchestratorService.CreateRecognizer(options);
        }

        public string SpeechName => _speech?.Name ?? string.Empty;

        public void Start()
        {
            if (!string.IsNullOrWhiteSpace(_options.AudioOutBase))
            {
                try
                {
                    _audio = new MeetingAudioWriter(_options.AudioOutBase + ".mic.ogg");
                }
                catch (Exception ex)
                {
                    _owner.Log("[audio-error] " + ex.Message);
                }
            }

            _source.Start();
            _recognizer = Task.Run(RecognizeLoop);
            _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "Replio microphone" };
            _readerThread.Start();
        }

        public async Task StopAsync(TimeSpan timeout)
        {
            _stopRequested = true;
            Task finished = _finished.Task;
            if (await Task.WhenAny(finished, Task.Delay(timeout)) != finished)
            {
                _owner.Log("[stt] Recognition of the last chunks took too long: they are skipped.");
                Abort();
            }
        }

        public void Abort()
        {
            _stopRequested = true;
            _abort.Cancel();
            _queue.CompleteAdding();
        }

        private void ReadLoop()
        {
            var frame = new short[FrameSamples];
            int minSeconds = Math.Clamp(Math.Min(_options.ChunkSeconds, PhonePieceSeconds), 1, PhonePieceSeconds);
            int maxSeconds = Math.Max(minSeconds + 1, Math.Min(_options.MaxChunkSeconds, PhoneMaxPieceSeconds));
            var chunk = new List<short>(SampleRate * maxSeconds);
            int minSamples = SampleRate * minSeconds;
            int maxSamples = SampleRate * maxSeconds;
            // A phone lying on the table hears a room quieter than a computer microphone: speech is a frame clearly
            // above the background noise (tracked as a slowly rising minimum), or above the threshold of Settings.
            double threshold = _options.SilenceThreshold > 0 ? _options.SilenceThreshold : 0.004;
            double noiseFloor = -1;
            int quietFrames = 0;
            int voicedFrames = 0;
            DateTime chunkStartedAt = DateTime.Now;
            long chunkStartSample = 0;
            DateTime statsAt = DateTime.UtcNow;
            double statsSum = 0;
            int statsFrames = 0;
            double statsPeak = 0;

            try
            {
                while (!_stopRequested && !_abort.IsCancellationRequested)
                {
                    int read = _source.Read(frame);
                    if (read <= 0)
                    {
                        if (read < 0)
                        {
                            _owner.Log("[service] Microphone read failed: " + read);
                            Thread.Sleep(50);
                        }

                        continue;
                    }

                    (double rms, double peak) = Measure(frame, read);
                    if (chunk.Count == 0)
                    {
                        chunkStartedAt = DateTime.Now;
                        chunkStartSample = _samplesRead;
                    }

                    _audio?.Write(frame, read);
                    _samplesRead += read;

                    for (int i = 0; i < read; i++)
                    {
                        chunk.Add(frame[i]);
                    }

                    noiseFloor = noiseFloor < 0 || rms < noiseFloor ? rms : noiseFloor + ((rms - noiseFloor) * 0.002);
                    bool quiet = rms < Math.Min(threshold, Math.Max(MinSpeechRms, noiseFloor * 3));
                    quietFrames = quiet ? quietFrames + 1 : 0;
                    if (!quiet)
                    {
                        voicedFrames++;
                    }
                    else if (voicedFrames == 0 && chunk.Count > FrameSamples * LeadInFrames)
                    {
                        // No speech yet: keep only the last 0.3 s, so the piece starts with the speech and its length
                        // (and the wait for the text) counts from the first word.
                        int drop = chunk.Count - (FrameSamples * LeadInFrames);
                        chunk.RemoveRange(0, drop);
                        chunkStartSample += drop;
                        chunkStartedAt = chunkStartedAt.AddSeconds(drop / (double)SampleRate);
                    }

                    // Cut at a pause (0.3 s of quiet) once the piece is long enough, or at the maximum length.
                    if ((chunk.Count >= minSamples && quietFrames >= 3) || chunk.Count >= maxSamples)
                    {
                        Enqueue(chunk, voicedFrames, chunkStartedAt, chunkStartSample);
                        chunk.Clear();
                        voicedFrames = 0;
                    }

                    statsSum += rms;
                    statsFrames++;
                    statsPeak = Math.Max(statsPeak, peak);
                    if (DateTime.UtcNow - statsAt >= TimeSpan.FromSeconds(1))
                    {
                        PublishStats(statsFrames == 0 ? 0 : statsSum / statsFrames, statsPeak);
                        statsAt = DateTime.UtcNow;
                        statsSum = 0;
                        statsFrames = 0;
                        statsPeak = 0;
                    }
                }

                if (!_abort.IsCancellationRequested)
                {
                    Enqueue(chunk, voicedFrames, chunkStartedAt, chunkStartSample);
                }
            }
            catch (Exception ex)
            {
                _owner.Log("[service] Microphone stopped with an error: " + ex.Message);
            }
            finally
            {
                try
                {
                    _source.Stop();
                    _source.Dispose();
                }
                catch (Exception ex)
                {
                    _owner.Log("[service] Microphone release failed: " + ex.Message);
                }

                if (_audio != null)
                {
                    MeetingAudioWriter audio = _audio;
                    _audio = null;
                    audio.Dispose();
                    _owner.AudioSaved?.Invoke(audio.Seconds);
                }

                if (!_queue.IsAddingCompleted)
                {
                    _queue.CompleteAdding();
                }
            }
        }

        private void Enqueue(List<short> samples, int voicedFrames, DateTime startedAt, long startSample)
        {
            // Under 0.3 s of sound in the whole chunk: silence, not worth an API call.
            if (samples.Count < SampleRate / 2 || voicedFrames < 3 || _queue.IsAddingCompleted)
            {
                return;
            }

            lock (_queue)
            {
                if (_queue.Count == 0)
                {
                    _oldestPendingAt = DateTime.Now;
                }
            }

            try
            {
                _queue.Add(new Chunk(samples.ToArray(), startedAt, DateTime.Now, startSample / (double)SampleRate));
            }
            catch (InvalidOperationException)
            {
                // Aborted meanwhile: the chunk is not needed.
            }
        }

        private void RecognizeLoop()
        {
            try
            {
                foreach (Chunk chunk in _queue.GetConsumingEnumerable())
                {
                    if (_abort.IsCancellationRequested)
                    {
                        break;
                    }

                    // Far behind the conversation: older chunks are dropped so hints stay about the present.
                    if (_options.MaxSttLagSeconds > 0 && (DateTime.Now - chunk.EndedAt).TotalSeconds > _options.MaxSttLagSeconds && _queue.Count > 0)
                    {
                        _dropped++;
                        _owner.Log("[stt] Chunk dropped: recognition lags behind the conversation.");
                        continue;
                    }

                    if (_options.KeepChunks && !string.IsNullOrWhiteSpace(_options.SttDir))
                    {
                        TrySaveChunk(SpeechApiClient.BuildWav(chunk.Samples), chunk.StartedAt);
                    }

                    if (_speech == null)
                    {
                        continue;
                    }

                    double audioSeconds = chunk.Samples.Length / (double)SampleRate;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        string text = _speech.Transcribe(Normalize(chunk.Samples), _previousText, _abort.Token);
                        bool speech = !string.IsNullOrWhiteSpace(text) && text.Any(char.IsLetterOrDigit) && !_speech.IsPromptEcho(text);
                        _owner.Log(string.Format(CultureInfo.InvariantCulture, "[stt] {0:0.0} s of audio recognized in {1:0.0} s{2}.",
                            audioSeconds, clock.Elapsed.TotalSeconds, speech ? string.Empty : ", no speech"));
                        _owner.PieceRecognized?.Invoke(_owner, new SpeechPieceResult(audioSeconds, clock.Elapsed.TotalSeconds, speech ? text : string.Empty, null));
                        if (!speech)
                        {
                            continue;
                        }

                        _previousText = text;
                        _owner.EmitTranscript(text, chunk.StartedAt, string.IsNullOrWhiteSpace(_options.AudioOutBase) ? null : chunk.AudioAt,
                            chunk.Samples.Length / (double)SampleRate);
                    }
                    catch (Exception ex) when (!_abort.IsCancellationRequested)
                    {
                        _owner.Log("[stt] Recognition failed: " + ex.Message);
                        _owner.PieceRecognized?.Invoke(_owner, new SpeechPieceResult(audioSeconds, clock.Elapsed.TotalSeconds, string.Empty, ex.Message));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Killed: whisper.cpp stopped mid-piece.
            }
            finally
            {
                _speech?.Dispose();
                _owner.Finish(this);
                _finished.TrySetResult();
            }
        }

        private void PublishStats(double rms, double peak)
        {
            double lag = 0;
            int queued = _queue.Count;
            if (queued > 0)
            {
                lock (_queue)
                {
                    lag = (DateTime.Now - _oldestPendingAt).TotalSeconds;
                }
            }

            _owner.StatsUpdated?.Invoke(_owner, new CaptureStats
            {
                // The shared screen shows «KB/s» levels; for the phone microphone it is a 0–30 loudness scale.
                MicAverageKb = Math.Min(30, rms * 600),
                MicPeak = peak,
                SttQueueLength = queued,
                SttLagSeconds = lag,
                SttCostRub = _speech?.CostRub ?? 0
            });
        }

        private void TrySaveChunk(byte[] wav, DateTime startedAt)
        {
            try
            {
                Directory.CreateDirectory(_options.SttDir);
                File.WriteAllBytes(Path.Combine(_options.SttDir, "mic-" + startedAt.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".wav"), wav);
            }
            catch (Exception ex)
            {
                _owner.Log("[stt] Chunk was not saved: " + ex.Message);
            }
        }

        private static (double Rms, double Peak) Measure(short[] frame, int count)
        {
            double sum = 0;
            double peak = 0;
            for (int i = 0; i < count; i++)
            {
                double value = frame[i] / 32768d;
                sum += value * value;
                peak = Math.Max(peak, Math.Abs(value));
            }

            return (Math.Sqrt(sum / Math.Max(count, 1)), peak);
        }

        private sealed record Chunk(short[] Samples, DateTime StartedAt, DateTime EndedAt, double AudioAt);
    }
}

/// <summary>One recognized piece: its length, how long recognition took, the text (empty: no speech) or the error.</summary>
public sealed record SpeechPieceResult(double AudioSeconds, double RecognitionSeconds, string Text, string? Error);

/// <summary>16 kHz mono 16-bit microphone samples. <see cref="Read"/> blocks until a frame is ready.</summary>
public interface IPcmSource : IDisposable
{
    void Start();

    /// <summary>Fills the buffer, returns the number of samples read (negative on error).</summary>
    int Read(short[] buffer);

    void Stop();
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

    /// <summary>The meeting's sound for the player: «&lt;base&gt;.mic.ogg»; empty = not kept.</summary>
    public string AudioOutBase { get; set; } = string.Empty;
    public bool UseApiStt { get; set; }
    public string SttApiUrl { get; set; } = string.Empty;
    public string SttApiModel { get; set; } = string.Empty;
    public string SttApiKey { get; set; } = string.Empty;
    public string SttGlossary { get; set; } = string.Empty;

    /// <summary>«Name=Value;Name=Value» headers for the Replio gateway (device, app, session).</summary>
    public string SttExtraHeaders { get; set; } = string.Empty;

    /// <summary>The computer's chosen devices; not used on a phone.</summary>
    public string MicDevice { get; set; } = string.Empty;
    public string SystemDevice { get; set; } = string.Empty;

    /// <summary>The computer's prompter (its own speech model and gateway purpose); not used on the phone.</summary>
    public string PrompterSttModel { get; set; } = string.Empty;
    public bool PrompterPurposeHeader { get; set; }
}

public class CaptureStats
{
    public double SystemAverageKb { get; set; }
    public double SystemPeak { get; set; }
    public double MicAverageKb { get; set; }
    public double MicPeak { get; set; }
    public int SttQueueLength { get; set; }
    public double SttLagSeconds { get; set; }

    /// <summary>Cumulative API transcription cost of the current recording, RUB.</summary>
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

    /// <summary>Length of the line's sound, seconds («Кто говорит» finds its voice by it).</summary>
    public double? AudioLength { get; set; }
}

public enum TranscriptSource
{
    System,
    Mic
}
