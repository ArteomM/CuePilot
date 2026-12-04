using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
#if WINDOWS
using NAudio.CoreAudioApi;
#endif
using NAudio.Wave;

namespace DesktopCapture
{
    /// <summary>
    /// The two audio streams DesktopCapture records. Windows: WASAPI loopback of an output device and a microphone.
    /// macOS: the replio-audio helper (ScreenCaptureKit for system audio, AVAudioEngine for the microphone),
    /// which sits next to DesktopCapture and streams raw 32-bit float mono PCM to stdout.
    /// The devices chosen in Settings come first («--mic-device», «--system-device»). A device that does not open
    /// never stops the recording: the next one is used, and with none at all that stream stays silent
    /// («[mic-error]», «[system-error]», «[mic-fallback]», «[system-fallback]» tell the app).
    /// </summary>
    internal static class AudioSources
    {
        /// <summary>Settings: the microphone (Windows endpoint id, macOS device UID); empty = the system default.</summary>
        public static string PreferredMicId { get; set; } = string.Empty;

        /// <summary>Settings: the output device whose sound is recorded (Windows only); empty = the system default.</summary>
        public static string PreferredOutputId { get; set; } = string.Empty;

        /// <summary>The microphone and the output device being recorded now (Windows endpoint ids and names).</summary>
        public static string CurrentMicId { get; private set; } = string.Empty;
        public static string CurrentMicName { get; private set; } = string.Empty;
        public static string CurrentOutputId { get; private set; } = string.Empty;
        public static string CurrentOutputName { get; private set; } = string.Empty;

        /// <summary>
        /// The last try to open a microphone failed because Windows refused it (privacy settings, the consent prompt for
        /// desktop apps, an antivirus guarding the microphone): the recording keeps retrying it often (Program.cs).
        /// </summary>
        public static bool LastMicRefused { get; private set; }

        public static IWaveIn CreateSystemCapture()
        {
#if WINDOWS
            using (var enumerator = new MMDeviceEnumerator())
            {
                List<MMDevice> candidates = OutputCandidates(enumerator, PreferredOutputId);
                foreach (MMDevice device in candidates)
                {
                    try
                    {
                        // WASAPI opens the device only on start: try it before handing it out.
                        using (var probe = new WasapiLoopbackCapture(device))
                        {
                            probe.StartRecording();
                            probe.StopRecording();
                        }

                        if (!ReferenceEquals(device, candidates[0]))
                        {
                            Console.WriteLine("[system-fallback] " + candidates[0].FriendlyName + " → " + device.FriendlyName);
                        }

                        CurrentOutputId = device.ID;
                        CurrentOutputName = device.FriendlyName;
                        return new WasapiLoopbackCapture(device);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[system-error] " + device.FriendlyName + ": " + MicAccess.Describe(ex));
                    }
                }

                Console.WriteLine("[system-error] no output device could be recorded; the computer sound stays silent.");
                return new SilentCapture();
            }
#else
            return new HelperProcessCapture("system");
#endif
        }

        /// <summary>
        /// The chosen microphone, then the one for calls, the default one and any other active one. A Bluetooth
        /// headset whose microphone cannot connect (0x800704D6, busy with a phone or another app) used to crash
        /// the whole recording on start. With no microphone at all the caller records the computer's sound only.
        /// </summary>
        /// <param name="quiet">The device follower retrying a refused microphone: no «[mic-error]» line for each try.</param>
        public static IWaveIn CreateMicCapture(bool quiet = false)
        {
#if WINDOWS
            using (var enumerator = new MMDeviceEnumerator())
            {
                List<MMDevice> candidates = MicCandidates(enumerator, PreferredMicId);
                Exception last = null;
                bool refused = false;
                foreach (MMDevice device in candidates)
                {
                    try
                    {
                        using (var probe = new WasapiCapture(device))
                        {
                            probe.StartRecording();
                            probe.StopRecording();
                        }

                        if (!ReferenceEquals(device, candidates[0]))
                        {
                            Console.WriteLine("[mic-fallback] " + candidates[0].FriendlyName + " → " + device.FriendlyName);
                        }

                        CurrentMicId = device.ID;
                        CurrentMicName = device.FriendlyName;
                        LastMicRefused = false;
                        return new WasapiCapture(device);
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        refused |= MicAccess.IsAccessDenied(ex);
                        if (!quiet)
                        {
                            Console.WriteLine("[mic-error] " + device.FriendlyName + ": " + MicAccess.Describe(ex));
                        }
                    }
                }

                LastMicRefused = refused;
                throw new InvalidOperationException(candidates.Count == 0 ? "no microphone is connected" : "no microphone could be opened", last);
            }
#else
            return new HelperProcessCapture("mic", PreferredMicId);
#endif
        }

#if WINDOWS
        /// <summary>The chosen device (if it is active), then the defaults of the given roles, then every other active one.</summary>
        private static List<MMDevice> Candidates(MMDeviceEnumerator enumerator, DataFlow flow, string preferredId, params Role[] roles)
        {
            var list = new List<MMDevice>();
            void Add(Func<MMDevice> get)
            {
                try
                {
                    MMDevice device = get();
                    // VB-CABLE carries Replio's own «Микрофон Replio» (MicBridge.cs): recording it would record the bridge
                    // (the room tone instead of the prompter phrase). After installing VB-CABLE Windows often makes it the
                    // default microphone and speakers, so it is skipped even then.
                    if (device != null && device.State == DeviceState.Active && !list.Exists(d => d.ID == device.ID) &&
                        !Program.IsReplioCable(device.FriendlyName))
                    {
                        list.Add(device);
                    }
                }
                catch (Exception)
                {
                    // No such device or no default of this role.
                }
            }

            if (!string.IsNullOrWhiteSpace(preferredId))
            {
                Add(() => enumerator.GetDevice(preferredId));
            }

            // The default Windows set last (a headset that was just put on) before the older defaults of the other roles.
            string lastDefault = flow == DataFlow.Capture ? AudioDeviceWatcher.LastCaptureDefault : AudioDeviceWatcher.LastRenderDefault;
            if (!string.IsNullOrWhiteSpace(lastDefault))
            {
                Add(() => enumerator.GetDevice(lastDefault));
            }

            foreach (Role role in roles)
            {
                Add(() => enumerator.GetDefaultAudioEndpoint(flow, role));
            }

            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                MMDevice each = device;
                Add(() => each);
            }

            return list;
        }

        /// <summary>
        /// Microphones in order of choice, the same for the recording and for «Микрофон Replio» (MicBridge.cs): the one
        /// chosen in Settings, the default Windows set last, the one for calls, the default one, any other; never VB-CABLE.
        /// </summary>
        public static List<MMDevice> MicCandidates(MMDeviceEnumerator enumerator, string preferredId) =>
            Candidates(enumerator, DataFlow.Capture, preferredId, Role.Communications, Role.Multimedia, Role.Console);

        /// <summary>Output devices to record the other side from: chosen, last default, default, any other; never VB-CABLE.</summary>
        public static List<MMDevice> OutputCandidates(MMDeviceEnumerator enumerator, string preferredId) =>
            Candidates(enumerator, DataFlow.Render, preferredId, Role.Multimedia, Role.Console);

        /// <summary>The output device for the sound check melody: the chosen one, else the default.</summary>
        public static MMDevice OutputDevice(MMDeviceEnumerator enumerator) =>
            Candidates(enumerator, DataFlow.Render, PreferredOutputId, Role.Multimedia).Find(_ => true);
#endif

        /// <summary>
        /// «--list-devices»: one line per device, «[device]&lt;TAB&gt;input|output&lt;TAB&gt;1|0 (default)&lt;TAB&gt;id&lt;TAB&gt;name».
        /// macOS lists the microphones of the helper; the computer's sound there is all apps at once, so no outputs.
        /// </summary>
        public static int ListDevices()
        {
#if WINDOWS
            using (var enumerator = new MMDeviceEnumerator())
            {
                foreach ((DataFlow flow, string kind, Role role) in new[] { (DataFlow.Capture, "input", Role.Communications), (DataFlow.Render, "output", Role.Multimedia) })
                {
                    string defaultId = string.Empty;
                    try
                    {
                        defaultId = enumerator.GetDefaultAudioEndpoint(flow, role).ID;
                    }
                    catch (Exception)
                    {
                    }

                    foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
                    {
                        Console.WriteLine("[device]\t" + kind + "\t" + (device.ID == defaultId ? "1" : "0") + "\t" + device.ID + "\t" + device.FriendlyName);
                    }
                }
            }

            return 0;
#else
            using (var helper = Process.Start(new ProcessStartInfo(HelperProcessCapture.HelperPath, "list-devices")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            }))
            {
                string output = helper.StandardOutput.ReadToEnd();
                helper.WaitForExit(5000);
                Console.Write(output);
                return helper.ExitCode;
            }
#endif
        }
    }

#if WINDOWS
    /// <summary>
    /// Windows device notifications for the recording and for «Микрофон Replio». It remembers the default device Windows
    /// set last (a Bluetooth or USB headset that was just put on usually becomes the default for calls or for everything)
    /// and raises <see cref="Changed"/>; the callbacks come on a system thread, so nothing here touches a device.
    /// </summary>
    public sealed class AudioDeviceWatcher : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
    {
        private static volatile string _lastCaptureDefault;
        private static volatile string _lastRenderDefault;
        private readonly Action _changed;

        internal AudioDeviceWatcher(Action changed) => _changed = changed;

        /// <summary>The microphone Windows made a default last (any role); null until it changes.</summary>
        public static string LastCaptureDefault => _lastCaptureDefault;

        /// <summary>The output device Windows made the default last (the default, not the one for calls).</summary>
        public static string LastRenderDefault => _lastRenderDefault;

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => _changed();

        public void OnDeviceAdded(string pwstrDeviceId) => _changed();

        public void OnDeviceRemoved(string deviceId) => _changed();

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (!string.IsNullOrEmpty(defaultDeviceId))
            {
                if (flow == DataFlow.Capture)
                {
                    _lastCaptureDefault = defaultDeviceId;
                }
                else if (flow == DataFlow.Render && role != Role.Communications)
                {
                    _lastRenderDefault = defaultDeviceId;
                }
            }

            _changed();
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
        }
    }
#endif

    /// <summary>A stream that never delivers sound: stands in for a device that could not be opened.</summary>
    internal sealed class SilentCapture : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);

#pragma warning disable CS0067 // Never raised: there is no sound.
        public event EventHandler<WaveInEventArgs> DataAvailable;
#pragma warning restore CS0067

        public event EventHandler<StoppedEventArgs> RecordingStopped;

        public void StartRecording()
        {
        }

        public void StopRecording() => RecordingStopped?.Invoke(this, new StoppedEventArgs(null));

        public void Dispose()
        {
        }
    }

    /// <summary>Reads the default output device state before and after capture (Windows only; elsewhere Read throws).</summary>
    internal sealed class RenderEndpointProbe : IDisposable
    {
#if WINDOWS
        private readonly MMDeviceEnumerator _enumerator = new MMDeviceEnumerator();

        public Program.AudioEndpointSnapshot Read() =>
            Program.AudioEndpointSnapshot.From(_enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia));

        public void Dispose() => _enumerator.Dispose();
#else
        public Program.AudioEndpointSnapshot Read() =>
            throw new PlatformNotSupportedException("output device state is not read on this platform");

        public void Dispose()
        {
        }
#endif
    }

    /// <summary>
    /// One stream of the macOS helper: «replio-audio system» or «replio-audio mic».
    /// The helper writes 48 kHz mono float32 to stdout and stops when its stdin closes.
    /// </summary>
    internal sealed class HelperProcessCapture : IWaveIn
    {
        public const string HelperName = "replio-audio";
        private const int SampleRate = 48000;

        private readonly string _source;
        private Process _process;
        private Thread _reader;
        private volatile bool _stopping;

        private readonly string _device;

        public HelperProcessCapture(string source, string device = "")
        {
            _source = source;
            _device = device ?? string.Empty;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; set; }

        public event EventHandler<WaveInEventArgs> DataAvailable;

        public event EventHandler<StoppedEventArgs> RecordingStopped;

        public static string HelperPath => Path.Combine(AppContext.BaseDirectory, HelperName);

        public void StartRecording()
        {
            if (!File.Exists(HelperPath))
            {
                throw new FileNotFoundException("The audio helper was not found next to DesktopCapture.", HelperPath);
            }

            _process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = HelperPath,
                    // «mic <UID>»: the microphone chosen in Settings (the helper falls back to the default one).
                    Arguments = _device.Length > 0 ? _source + " \"" + _device.Replace("\"", string.Empty) + "\"" : _source,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            _process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    Console.WriteLine("[audio-" + _source + "] " + e.Data);
                }
            };
            _process.Start();
            _process.BeginErrorReadLine();
            AppDomain.CurrentDomain.ProcessExit += (_, __) => KillHelper();

            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "audio-" + _source };
            _reader.Start();
        }

        public void StopRecording()
        {
            _stopping = true;
            try
            {
                // Closing stdin asks the helper to stop; it flushes and exits, which ends ReadLoop.
                _process?.StandardInput.Close();
            }
            catch
            {
            }

            if (_reader != null && !_reader.Join(2000))
            {
                KillHelper();
                _reader.Join(1000);
            }
        }

        public void Dispose()
        {
            if (!_stopping)
            {
                StopRecording();
            }

            KillHelper();
            _process?.Dispose();
        }

        private void ReadLoop()
        {
            Exception error = null;
            try
            {
                Stream stdout = _process.StandardOutput.BaseStream;
                var buffer = new byte[SampleRate / 10 * 4]; // ~100 ms
                int pending = 0;
                while (true)
                {
                    int read = stdout.Read(buffer, pending, buffer.Length - pending);
                    if (read <= 0)
                    {
                        break;
                    }

                    // Only whole float samples go out; a split sample waits for the next read.
                    int total = pending + read;
                    int whole = total - total % 4;
                    if (whole > 0)
                    {
                        var chunk = new byte[whole];
                        Buffer.BlockCopy(buffer, 0, chunk, 0, whole);
                        DataAvailable?.Invoke(this, new WaveInEventArgs(chunk, whole));
                    }

                    pending = total - whole;
                    if (pending > 0)
                    {
                        Buffer.BlockCopy(buffer, whole, buffer, 0, pending);
                    }
                }

                _process.WaitForExit(2000);
                if (!_stopping && _process.HasExited && _process.ExitCode != 0)
                {
                    error = new InvalidOperationException(DescribeExit(_process.ExitCode));
                }
            }
            catch (Exception ex)
            {
                if (!_stopping)
                {
                    error = ex;
                }
            }

            RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
        }

        private string DescribeExit(int code) => code switch
        {
            2 => _source == "mic"
                ? "microphone access is not allowed (System Settings → Privacy & Security → Microphone)"
                : "screen and system audio recording is not allowed (System Settings → Privacy & Security → Screen & System Audio Recording)",
            3 => "this macOS version cannot capture system audio (macOS 13 or newer is needed)",
            _ => HelperName + " " + _source + " exited with code " + code
        };

        private void KillHelper()
        {
            try
            {
                if (_process != null && !_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch
            {
            }
        }
    }
}
