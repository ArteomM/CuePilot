using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
#if WINDOWS
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
#endif
using NAudio.Wave;

namespace DesktopCapture
{
    /// <summary>
    /// «--mic-bridge»: the «Микрофон Replio» for calls. The call app always uses «CABLE Output» (VB-Audio Virtual Cable),
    /// so its microphone icon never changes; this process feeds «CABLE Input» with the real microphone and, while the
    /// prompter key is held («close» on stdin), with a quiet room tone instead of the voice. «open» brings the voice back.
    /// Never digital silence: the call app must not decide that the microphone is gone.
    /// Stdin: «close», «open», «mic &lt;id&gt;» (another microphone; empty = as in the system), an empty line or EOF quits.
    /// Stdout: «[bridge-ready] mic → cable», «[bridge-missing]», «[bridge-nomic]», «[bridge-error] …».
    /// Devices that come and go, sleep and a lost stream are handled by reopening; nothing here ever stops the bridge.
    /// </summary>
    partial class Program
    {
        /// <summary>The free VB-CABLE: «CABLE Input (VB-Audio Virtual Cable)» / «CABLE Output (VB-Audio Virtual Cable)».</summary>
        internal const string ReplioCableName = "VB-Audio Virtual Cable";

        internal static bool IsReplioCable(string friendlyName) =>
            !string.IsNullOrEmpty(friendlyName) && friendlyName.IndexOf(ReplioCableName, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <param name="outputId">Another output device instead of VB-CABLE (checks without the cable); empty = «CABLE Input».</param>
        /// <param name="stats">Print «[bridge-stats]» every 2 seconds: buffer, room level, gaps.</param>
        private static int RunMicBridge(string preferredMicId, bool startClosed, string outputId, bool stats)
        {
#if WINDOWS
            return new MicBridgeRunner(preferredMicId, startClosed, outputId, stats).Run();
#else
            Console.WriteLine("[bridge-error] not supported on this system");
            return 2;
#endif
        }

        private static float DecibelsToLevel(double db) => (float)Math.Pow(10, db / 20);

#if WINDOWS
        private sealed class MicBridgeRunner
        {
            private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(3);
            private static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(5);

            private readonly AutoResetEvent _wake = new AutoResetEvent(false);
            private readonly HashSet<string> _badMics = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly object _micLock = new object();
            private string _preferredMicId;
            private volatile bool _closed;
            private volatile bool _quit;
            private volatile bool _devicesChanged = true;

            private volatile BridgeMixer _mixer;
            private WasapiOut _render;
            private string _renderId;
            private volatile bool _renderFailed;

            private WasapiCapture _capture;
            private string _captureId;
            private volatile bool _captureFailed;
            private long _lastCaptureTicks;
            private long _captureOpenedTicks;
            private volatile bool _forceReopen;

            private DateTime _lastFullCheck = DateTime.MinValue;
            private DateTime _badMicsSince = DateTime.UtcNow;
            private DateTime _nextAttempt = DateTime.MinValue;
            private string _lastReport = string.Empty;

            private readonly string _outputId;
            private readonly bool _stats;
            private DateTime _lastStats = DateTime.UtcNow;

            public MicBridgeRunner(string preferredMicId, bool startClosed, string outputId, bool stats)
            {
                _preferredMicId = preferredMicId ?? string.Empty;
                _closed = startClosed;
                _outputId = outputId ?? string.Empty;
                _stats = stats;
            }

            public int Run()
            {
                try
                {
                    // Audio must not stutter when the computer is busy (a call, a build, recognition).
                    Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal;
                }
                catch (Exception)
                {
                }

                new Thread(ReadCommands) { IsBackground = true, Name = "bridge-stdin" }.Start();
                using (var enumerator = new MMDeviceEnumerator())
                {
                    var watcher = new AudioDeviceWatcher(() =>
                    {
                        _devicesChanged = true;
                        _wake.Set();
                    });
                    bool watching = false;
                    try
                    {
                        enumerator.RegisterEndpointNotificationCallback(watcher);
                        watching = true;
                    }
                    catch (Exception ex)
                    {
                        // Without notifications the periodic check still finds new and lost devices.
                        Console.WriteLine("[bridge-warn] device notifications are off: " + ex.Message);
                    }

                    while (!_quit)
                    {
                        try
                        {
                            Tick(enumerator);
                        }
                        catch (Exception ex)
                        {
                            Report("[bridge-error] " + ex.Message);
                            TearDownCapture();
                            TearDownRender();
                            _nextAttempt = DateTime.UtcNow.AddSeconds(2);
                        }

                        // While a new microphone is coming up, look again soon to bring the voice back.
                        _wake.WaitOne(_mixer?.Switching == true ? 50 : 500);
                    }

                    TearDownCapture();
                    TearDownRender();
                    if (watching)
                    {
                        try
                        {
                            enumerator.UnregisterEndpointNotificationCallback(watcher);
                        }
                        catch (Exception)
                        {
                        }
                    }

                    GC.KeepAlive(watcher);
                }

                return 0;
            }

            private void ReadCommands()
            {
                while (true)
                {
                    string line;
                    try
                    {
                        line = Console.ReadLine()?.TrimStart('﻿');
                    }
                    catch (Exception)
                    {
                        line = null;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        // Replio closed its end (or quit): the bridge goes too.
                        _quit = true;
                        _wake.Set();
                        return;
                    }

                    line = line.Trim();
                    if (line == "close" || line == "open")
                    {
                        _closed = line == "close";
                        _mixer?.SetClosed(_closed);
                    }
                    else if (line == "reopen")
                    {
                        // Diagnostics: reopen the microphone as after a device change (checks the smooth switch).
                        _forceReopen = true;
                        _devicesChanged = true;
                        _wake.Set();
                    }
                    else if (line.StartsWith("mic", StringComparison.Ordinal))
                    {
                        lock (_micLock)
                        {
                            _preferredMicId = line.Length > 3 ? line.Substring(3).Trim() : string.Empty;
                        }

                        _devicesChanged = true;
                        _nextAttempt = DateTime.MinValue;
                        _wake.Set();
                    }
                }
            }

            private void Tick(MMDeviceEnumerator enumerator)
            {
                DateTime now = DateTime.UtcNow;
                BridgeMixer mixer = _mixer;
                if (mixer != null && mixer.Switching && _capture != null && !_captureFailed &&
                    Interlocked.Read(ref _lastCaptureTicks) > _captureOpenedTicks &&
                    Stopwatch.GetElapsedTime(_captureOpenedTicks) > TimeSpan.FromMilliseconds(120))
                {
                    // The new microphone delivers sound: the voice fades back in (unless the prompter key is held).
                    mixer.SetSwitching(false);
                }

                if (_stats && now - _lastStats >= TimeSpan.FromSeconds(2))
                {
                    _lastStats = now;
                    Console.WriteLine("[bridge-stats] " + (_mixer?.Describe() ?? "no output") + " capture=" + (_capture != null ? "on" : "off") + " gate=" + (_closed ? "closed" : "open"));
                }

                bool changed = _devicesChanged;
                bool renderStalled = _render != null && _mixer != null && _mixer.SinceLastRead() > StallLimit;
                bool captureStalled = _capture != null && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastCaptureTicks)) > StallLimit;
                bool problem = _render == null || _capture == null || _renderFailed || _captureFailed || renderStalled || captureStalled;
                if (!changed && !problem && now - _lastFullCheck < RecheckEvery)
                {
                    return;
                }

                if (problem && !changed && now < _nextAttempt)
                {
                    return;
                }

                _devicesChanged = false;
                _lastFullCheck = now;
                if (changed || now - _badMicsSince > TimeSpan.FromSeconds(30))
                {
                    // A microphone that would not open (a busy Bluetooth headset) gets another chance.
                    _badMics.Clear();
                    _badMicsSince = now;
                }

                MMDevice cable = FindCable(enumerator);
                if (cable == null)
                {
                    TearDownCapture();
                    TearDownRender();
                    Report("[bridge-missing] CABLE Input (" + ReplioCableName + ") is not installed or is turned off");
                    _nextAttempt = now.AddSeconds(3);
                    return;
                }

                if (_render == null || _renderFailed || renderStalled || !string.Equals(_renderId, cable.ID, StringComparison.OrdinalIgnoreCase))
                {
                    // The mixer belongs to the output format: the microphone is reopened together with it.
                    TearDownCapture();
                    TearDownRender();
                    if (!OpenRender(cable))
                    {
                        _nextAttempt = now.AddSeconds(2);
                        return;
                    }
                }

                MMDevice mic = FindMic(enumerator);
                if (mic == null)
                {
                    TearDownCapture();
                    Report("[bridge-nomic] no microphone could be opened; the call hears the room tone");
                    _nextAttempt = now.AddSeconds(2);
                    return;
                }

                if (_capture == null || _captureFailed || captureStalled || _forceReopen || !string.Equals(_captureId, mic.ID, StringComparison.OrdinalIgnoreCase))
                {
                    _forceReopen = false;
                    // Another microphone (a headset was put on or taken off): the voice fades into the room tone first,
                    // so the switch has no click and no gap of silence; it comes back once the new one delivers sound.
                    // A closed gate (the prompter key) stays closed throughout.
                    if (_mixer != null)
                    {
                        bool wasSpeaking = _capture != null && !_captureFailed && !_mixer.Switching;
                        _mixer.SetSwitching(true);
                        if (wasSpeaking)
                        {
                            Thread.Sleep(40);
                        }
                    }

                    TearDownCapture();
                    if (!OpenCapture(mic))
                    {
                        // The next tick tries the next microphone.
                        _badMics.Add(mic.ID);
                        _nextAttempt = now;
                        return;
                    }
                }

                Report("[bridge-ready] " + SafeName(mic) + " → " + SafeName(cable));
            }

            private MMDevice FindCable(MMDeviceEnumerator enumerator)
            {
                if (_outputId.Length > 0)
                {
                    try
                    {
                        MMDevice chosen = enumerator.GetDevice(_outputId);
                        return chosen.State == DeviceState.Active ? chosen : null;
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                }

                // Newer VB-CABLE also adds «CABLE In 16ch»: the plain stereo «CABLE Input» is the one, the other only if it is alone.
                MMDevice any = null;
                foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    string name = SafeName(device);
                    if (!IsReplioCable(name))
                    {
                        continue;
                    }

                    if (name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase))
                    {
                        return device;
                    }

                    any = any ?? device;
                }

                return any;
            }

            /// <summary>
            /// The same order as the recording (AudioSources.MicCandidates): the chosen microphone, the default Windows set
            /// last (a headset just put on), the one for calls, the default one, any other; never the cable itself, and not
            /// one that would not open a moment ago.
            /// </summary>
            private MMDevice FindMic(MMDeviceEnumerator enumerator)
            {
                string preferred;
                lock (_micLock)
                {
                    preferred = _preferredMicId;
                }

                foreach (MMDevice device in AudioSources.MicCandidates(enumerator, preferred))
                {
                    if (!_badMics.Contains(device.ID))
                    {
                        return device;
                    }
                }

                return null;
            }

            private bool OpenRender(MMDevice cable)
            {
                WasapiOut output = null;
                try
                {
                    int rate, channels;
                    using (var client = cable.AudioClient)
                    {
                        WaveFormat mix = client.MixFormat;
                        rate = mix.SampleRate;
                        channels = Math.Max(1, mix.Channels);
                    }

                    var mixer = new BridgeMixer(rate, channels, _closed);
                    output = new WasapiOut(cable, AudioClientShareMode.Shared, true, 30);
                    WasapiOut self = output;
                    output.PlaybackStopped += (_, e) =>
                    {
                        if (ReferenceEquals(_render, self))
                        {
                            _renderFailed = true;
                            _wake.Set();
                        }
                    };
                    output.Init(mixer);
                    _mixer = mixer;
                    _render = output;
                    _renderId = cable.ID;
                    _renderFailed = false;
                    output.Play();
                    return true;
                }
                catch (Exception ex)
                {
                    _render = null;
                    _mixer = null;
                    try
                    {
                        output?.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    Report("[bridge-error] " + SafeName(cable) + ": " + ex.Message);
                    return false;
                }
            }

            private bool OpenCapture(MMDevice mic)
            {
                WasapiCapture capture = null;
                try
                {
                    capture = new WasapiCapture(mic, true, 20);
                    WasapiCapture self = capture;
                    capture.DataAvailable += (_, e) =>
                    {
                        if (!ReferenceEquals(_capture, self))
                        {
                            return;
                        }

                        Interlocked.Exchange(ref _lastCaptureTicks, Stopwatch.GetTimestamp());
                        WaveFormat format = self.WaveFormat;
                        float[] mono = DecodeToMonoFloat(e.Buffer, e.BytesRecorded, format);
                        _mixer?.Push(mono, format.SampleRate);
                    };
                    capture.RecordingStopped += (_, e) =>
                    {
                        if (ReferenceEquals(_capture, self))
                        {
                            _captureFailed = true;
                            _wake.Set();
                        }
                    };
                    _capture = capture;
                    _captureId = mic.ID;
                    _captureFailed = false;
                    _captureOpenedTicks = Stopwatch.GetTimestamp();
                    Interlocked.Exchange(ref _lastCaptureTicks, _captureOpenedTicks);
                    capture.StartRecording();
                    return true;
                }
                catch (Exception ex)
                {
                    _capture = null;
                    try
                    {
                        capture?.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    Report("[bridge-error] " + SafeName(mic) + ": " + ex.Message);
                    return false;
                }
            }

            private void TearDownCapture()
            {
                WasapiCapture capture = _capture;
                _capture = null;
                _captureId = null;
                if (capture == null)
                {
                    return;
                }

                try
                {
                    capture.StopRecording();
                }
                catch (Exception)
                {
                }

                try
                {
                    capture.Dispose();
                }
                catch (Exception)
                {
                }
            }

            private void TearDownRender()
            {
                WasapiOut output = _render;
                _render = null;
                _renderId = null;
                _mixer = null;
                if (output == null)
                {
                    return;
                }

                try
                {
                    output.Stop();
                }
                catch (Exception)
                {
                }

                try
                {
                    output.Dispose();
                }
                catch (Exception)
                {
                }
            }

            /// <summary>Each state is said once, so a device that keeps failing does not flood the app.</summary>
            private void Report(string line)
            {
                if (line == _lastReport)
                {
                    return;
                }

                _lastReport = line;
                Console.WriteLine(line);
            }

            private static string SafeName(MMDevice device)
            {
                try
                {
                    return device?.FriendlyName ?? string.Empty;
                }
                catch (Exception)
                {
                    return string.Empty;
                }
            }
        }

        /// <summary>
        /// What «CABLE Input» plays: the microphone (resampled to the cable's rate, mono to every channel) or, with the gate
        /// closed, pink noise at the level of the room as the microphone hears it. 15 ms crossfades both ways, so there are
        /// no clicks. A small buffer absorbs the jitter between the two devices; their clocks drift apart slowly, which is
        /// corrected only in quiet moments, where dropping or adding a few milliseconds cannot be heard.
        /// </summary>
        private sealed class BridgeMixer : IWaveProvider
        {
            /// <summary>The quietest room tone, and the floor kept under the live voice so the cable never carries digital zero.</summary>
            private static readonly float RoomFloor = DecibelsToLevel(-78);

            private readonly int _rate;
            private readonly int _channels;
            private readonly object _lock = new object();
            private readonly float[] _ring;
            private int _ringStart;
            private int _ringCount;
            private bool _primed;
            private readonly int _prefill;
            private readonly int _target;
            private readonly int _quietMax;
            private readonly int _hardMax;

            // Resampler state (capture thread).
            private int _inRate;
            private double _position;
            private float _previous;
            private bool _hasPrevious;
            private readonly List<float> _resampled = new List<float>(4096);

            // Room level (capture thread measures, render thread follows).
            private readonly float[] _frameLevels = new float[300]; // 6 s of 20 ms frames
            private int _frameLevelCount;
            private int _frameLevelNext;
            private double _frameSum;
            private int _frameFill;
            private int _framesSinceEstimate;
            private readonly int _frameLength;
            private volatile float _noiseTarget = DecibelsToLevel(-70);
            private float _noiseLevel = DecibelsToLevel(-70);

            // Gate (render thread).
            private volatile bool _closed;
            private float _voiceGain;
            private readonly float _gainStep;
            private readonly PinkNoise _noise = new PinkNoise();
            private float[] _micBlock = new float[2048];
            private float[] _outBlock = new float[4096];
            private long _lastReadTicks = Stopwatch.GetTimestamp();

            public BridgeMixer(int rate, int channels, bool closed)
            {
                _rate = rate;
                _channels = channels;
                WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
                _ring = new float[rate]; // 1 s
                // About 30–40 ms in reserve: enough for the capture's 10–20 ms packets to arrive unevenly.
                _prefill = rate * 30 / 1000;
                _target = rate * 40 / 1000;
                _quietMax = rate * 80 / 1000;
                _hardMax = rate * 250 / 1000;
                _frameLength = Math.Max(1, rate / 50);
                _gainStep = 1f / Math.Max(1, rate * 15 / 1000);
                _closed = closed;
                _voiceGain = closed ? 0f : 1f;
            }

            public WaveFormat WaveFormat { get; }

            public void SetClosed(bool closed) => _closed = closed;

            private volatile bool _switching;

            /// <summary>Another microphone is coming up: the voice is faded out like with the gate closed, then back in.</summary>
            public bool Switching => _switching;

            public void SetSwitching(bool switching) => _switching = switching;

            public TimeSpan SinceLastRead() => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastReadTicks));

            private int _underruns;
            private int _skips;
            private int _fills;

            /// <summary>For «--bridge-stats»: buffered milliseconds, room tone level, gaps and catch-ups so far.</summary>
            public string Describe()
            {
                int buffered;
                lock (_lock)
                {
                    buffered = _ringCount;
                }

                double db = 20 * Math.Log10(Math.Max(1e-9, _noiseTarget));
                return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "out={0}Hz/{1}ch buffer={2:0}ms room={3:0.0}dBFS underruns={4} catchups={5} pauses={6}",
                    _rate, _channels, buffered * 1000.0 / _rate, db, _underruns, _skips, _fills);
            }

            /// <summary>Capture thread: a block of mono microphone samples at the microphone's rate.</summary>
            public void Push(float[] mono, int inRate)
            {
                if (mono == null || mono.Length == 0 || inRate <= 0)
                {
                    return;
                }

                _resampled.Clear();
                if (inRate == _rate)
                {
                    _resampled.AddRange(mono);
                }
                else
                {
                    Resample(mono, inRate);
                }

                MeasureRoom(_resampled);
                lock (_lock)
                {
                    foreach (float sample in _resampled)
                    {
                        if (_ringCount == _ring.Length)
                        {
                            // A full second behind (the output stopped pulling): keep the newest sound.
                            _ringStart = (_ringStart + 1) % _ring.Length;
                            _ringCount--;
                        }

                        _ring[(_ringStart + _ringCount) % _ring.Length] = sample;
                        _ringCount++;
                    }
                }
            }

            /// <summary>Linear interpolation that carries its position from block to block.</summary>
            private void Resample(float[] mono, int inRate)
            {
                if (inRate != _inRate)
                {
                    _inRate = inRate;
                    _position = 0;
                    _hasPrevious = false;
                }

                double step = (double)inRate / _rate;
                int length = _hasPrevious ? mono.Length + 1 : mono.Length;
                while (true)
                {
                    int index = (int)_position;
                    if (index + 1 >= length)
                    {
                        break;
                    }

                    float a = _hasPrevious ? (index == 0 ? _previous : mono[index - 1]) : mono[index];
                    float b = _hasPrevious ? mono[index] : mono[index + 1];
                    _resampled.Add(a + (b - a) * (float)(_position - index));
                    _position += step;
                }

                _position -= length - 1;
                _previous = mono[mono.Length - 1];
                _hasPrevious = true;
            }

            /// <summary>
            /// The room tone follows the quiet moments of the microphone: the 10th percentile of 20 ms levels over the last
            /// 6 seconds, between −78 and −55 dBFS. While the gate is closed the user is speaking, so the level is kept.
            /// </summary>
            private void MeasureRoom(List<float> samples)
            {
                foreach (float sample in samples)
                {
                    _frameSum += sample * sample;
                    if (++_frameFill < _frameLength)
                    {
                        continue;
                    }

                    float level = (float)Math.Sqrt(_frameSum / _frameFill);
                    _frameSum = 0;
                    _frameFill = 0;
                    if (_closed || _switching)
                    {
                        continue;
                    }

                    _frameLevels[_frameLevelNext] = level;
                    _frameLevelNext = (_frameLevelNext + 1) % _frameLevels.Length;
                    _frameLevelCount = Math.Min(_frameLevelCount + 1, _frameLevels.Length);
                    if (++_framesSinceEstimate >= 25 && _frameLevelCount >= 50)
                    {
                        _framesSinceEstimate = 0;
                        var sorted = new float[_frameLevelCount];
                        Array.Copy(_frameLevels, sorted, _frameLevelCount);
                        Array.Sort(sorted);
                        float floor = sorted[_frameLevelCount / 10];
                        _noiseTarget = Math.Clamp(floor, DecibelsToLevel(-78), DecibelsToLevel(-55));
                    }
                }
            }

            /// <summary>Render thread: fills the cable's buffer, never with digital silence.</summary>
            public int Read(byte[] buffer, int offset, int count)
            {
                Interlocked.Exchange(ref _lastReadTicks, Stopwatch.GetTimestamp());
                int frames = count / (4 * _channels);
                if (frames <= 0)
                {
                    return 0;
                }

                if (_micBlock.Length < frames)
                {
                    _micBlock = new float[frames];
                }

                int fromMic = TakeMic(frames);
                _noiseLevel += (_noiseTarget - _noiseLevel) * 0.05f;
                float target = _closed || _switching ? 0f : 1f;
                int samples = frames * _channels;
                if (_outBlock.Length < samples)
                {
                    _outBlock = new float[samples];
                }

                int o = 0;
                for (int i = 0; i < frames; i++)
                {
                    float voiceTarget = i < fromMic ? target : 0f;
                    if (_voiceGain < voiceTarget)
                    {
                        _voiceGain = Math.Min(voiceTarget, _voiceGain + _gainStep);
                    }
                    else if (_voiceGain > voiceTarget)
                    {
                        _voiceGain = Math.Max(voiceTarget, _voiceGain - _gainStep);
                    }

                    float voice = i < fromMic ? _micBlock[i] : 0f;
                    // Under the voice a constant −78 dBFS of the same noise: a very quiet microphone (a camera mic with
                    // its own noise gate) would otherwise round to digital zero inside VB-CABLE, and a call app may take
                    // that for a dead microphone. 50 dB under speech, it is not heard; with the gate closed the room tone
                    // (never below −78 dBFS) takes its place, so the crossfade stays continuous.
                    float noiseGain = (1f - _voiceGain) * _noiseLevel + _voiceGain * RoomFloor;
                    float value = _voiceGain * voice + _noise.Next() * noiseGain;
                    value = Math.Clamp(value, -1f, 1f);
                    for (int c = 0; c < _channels; c++)
                    {
                        _outBlock[o++] = value;
                    }
                }

                Buffer.BlockCopy(_outBlock, 0, buffer, offset, samples * 4);
                return samples * 4;
            }

            /// <summary>Moves up to <paramref name="frames"/> microphone samples into _micBlock; returns how many.</summary>
            private int TakeMic(int frames)
            {
                lock (_lock)
                {
                    if (!_primed)
                    {
                        if (_ringCount < _prefill)
                        {
                            return 0;
                        }

                        _primed = true;
                    }

                    if (_ringCount > _hardMax)
                    {
                        _skips++;
                        Skip(_ringCount - _target);
                    }

                    int take = Math.Min(frames, _ringCount);
                    for (int i = 0; i < take; i++)
                    {
                        _micBlock[i] = _ring[(_ringStart + i) % _ring.Length];
                    }

                    bool quiet = IsQuiet(take);
                    if (quiet && take == frames && _ringCount - take < _prefill)
                    {
                        // Running dry in a pause: play the room tone this time and let the buffer refill.
                        _fills++;
                        return 0;
                    }

                    _ringStart = (_ringStart + take) % _ring.Length;
                    _ringCount -= take;
                    if (take < frames)
                    {
                        _underruns++;
                        _primed = false;
                    }
                    else if (quiet && _ringCount > _quietMax)
                    {
                        // Too far behind: catch up in a pause, where a few dropped milliseconds are not heard.
                        _skips++;
                        Skip(_ringCount - _target);
                    }

                    return take;
                }
            }

            private bool IsQuiet(int count)
            {
                if (count == 0)
                {
                    return true;
                }

                double sum = 0;
                for (int i = 0; i < count; i++)
                {
                    sum += _micBlock[i] * _micBlock[i];
                }

                double level = Math.Sqrt(sum / count);
                return level < Math.Max(DecibelsToLevel(-48), _noiseTarget * 4);
            }

            private void Skip(int samples)
            {
                samples = Math.Min(samples, _ringCount);
                _ringStart = (_ringStart + samples) % _ring.Length;
                _ringCount -= samples;
            }
        }

        /// <summary>Pink noise of unit RMS (Paul Kellet's economy filter), a soft room tone rather than a hiss.</summary>
        private sealed class PinkNoise
        {
            private readonly Random _random = new Random();
            private readonly double _scale;
            private double _b0;
            private double _b1;
            private double _b2;

            public PinkNoise()
            {
                double sum = 0;
                const int Count = 48000;
                for (int i = 0; i < Count; i++)
                {
                    double value = Raw();
                    sum += value * value;
                }

                _scale = 1.0 / Math.Sqrt(sum / Count);
            }

            public float Next() => (float)(Raw() * _scale);

            private double Raw()
            {
                double white = _random.NextDouble() * 2 - 1;
                _b0 = 0.99765 * _b0 + white * 0.0990460;
                _b1 = 0.96300 * _b1 + white * 0.2965164;
                _b2 = 0.57000 * _b2 + white * 1.0526913;
                return _b0 + _b1 + _b2 + white * 0.1848;
            }
        }
#endif
    }


}
