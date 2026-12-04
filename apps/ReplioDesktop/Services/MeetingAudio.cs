using System.Collections.Concurrent;
using System.IO;
using Concentus;
using Concentus.Oggfile;

namespace ReplioDesktop.Services;

/// <summary>
/// The kept sound of meetings (plan v2 stage 2, «Звук встречи»): «audio/&lt;session id&gt;.&lt;track&gt;.ogg» in the data
/// folder, Ogg Opus mono 16 kHz. A live recording has «mic» (the user) and «system» (the others), a meeting made from a
/// file has «file»; all tracks of a meeting share its clock, so second 12 of any of them is second 12 of the meeting.
/// Written by DesktopCapture (MeetingAudio.cs there) or, on the phone, by its capture service.
/// </summary>
public static class MeetingAudioFiles
{
    public const string FolderName = "audio";

    public static readonly string[] TrackNames = ["mic", "system", "file"];

    /// <summary>«30 дней» (the default), «Всегда», «Не хранить» (AppSettings.MeetingAudioKeep).</summary>
    public const string Keep30Days = "30d";
    public const string KeepAlways = "always";
    public const string KeepNever = "never";

    public static readonly TimeSpan DefaultKeep = TimeSpan.FromDays(30);

    public static string Folder => Path.Combine(DataLocation.Root, FolderName);

    /// <summary>The path without «.mic.ogg»: what DesktopCapture gets as «--audio-out».</summary>
    public static string Base(string sessionId) => Path.Combine(Folder, sessionId);

    public static string TrackPath(string sessionId, string track) => Base(sessionId) + "." + track + ".ogg";

    /// <summary>The meeting's tracks that exist and are not empty.</summary>
    public static IReadOnlyList<string> Tracks(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        var found = new List<string>();
        foreach (string track in TrackNames)
        {
            string path = TrackPath(sessionId, track);
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 200)
                {
                    found.Add(path);
                }
            }
            catch (Exception)
            {
                // A file being moved or synced: not playable now.
            }
        }

        return found;
    }

    public static bool Has(string sessionId) => Tracks(sessionId).Count > 0;

    public static bool ShouldKeep(string? policy) => !string.Equals(policy, KeepNever, StringComparison.Ordinal);

    public static void Delete(string sessionId)
    {
        foreach (string track in TrackNames)
        {
            try
            {
                File.Delete(TrackPath(sessionId, track));
            }
            catch (Exception)
            {
                // Best effort: an old file is removed by the next cleanup.
            }
        }
    }

    /// <summary>
    /// Removes sound older than the policy allows («Всегда» keeps everything; «30 дней» and «Не хранить» remove what is
    /// older than 30 days, so turning the sound off never deletes a meeting heard yesterday). Returns the files removed.
    /// </summary>
    public static int Cleanup(string? policy, DateTime now)
    {
        if (string.Equals(policy, KeepAlways, StringComparison.Ordinal) || !Directory.Exists(Folder))
        {
            return 0;
        }

        int removed = 0;
        DateTime limit = now.ToUniversalTime() - DefaultKeep;
        foreach (string path in Directory.EnumerateFiles(Folder, "*.ogg"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(path) < limit)
                {
                    File.Delete(path);
                    removed++;
                }
            }
            catch (Exception)
            {
                // In use or synced right now: the next start tries again.
            }
        }

        return removed;
    }

    /// <summary>Length of the longest track, seconds; 0 when it cannot be read.</summary>
    public static double Duration(IReadOnlyList<string> tracks)
    {
        double longest = 0;
        foreach (string path in tracks)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var reader = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(MeetingAudioPlayer.Rate, 1), file);
                longest = Math.Max(longest, reader.TotalTime.TotalSeconds);
            }
            catch (Exception)
            {
                // A broken file does not stop the others.
            }
        }

        return longest;
    }
}

/// <summary>
/// The phone's writer of a meeting's sound (the computer's is in DesktopCapture): 16 kHz mono samples as they come from
/// the microphone, encoded to Ogg Opus on a thread of its own so the microphone is never kept waiting.
/// </summary>
public sealed class MeetingAudioWriter : IDisposable
{
    private readonly BlockingCollection<short[]> _queue = new(boundedCapacity: 20000);
    private readonly Thread _thread;
    private readonly string _path;
    private long _written;
    private volatile bool _failed;

    public MeetingAudioWriter(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _thread = new Thread(Loop) { IsBackground = true, Name = "meeting-audio" };
        _thread.Start();
    }

    /// <summary>Seconds received so far: the position of the next sample in the file.</summary>
    public double Seconds => Interlocked.Read(ref _written) / (double)MeetingAudioPlayer.Rate;

    public void Write(short[] samples, int count)
    {
        if (_failed || count <= 0)
        {
            return;
        }

        var copy = new short[count];
        Array.Copy(samples, copy, count);
        Interlocked.Add(ref _written, count);
        if (!_queue.TryAdd(copy))
        {
            _failed = true;
        }
    }

    private void Loop()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read);
            IOpusEncoder encoder = OpusCodecFactory.CreateEncoder(MeetingAudioPlayer.Rate, 1, Concentus.Enums.OpusApplication.OPUS_APPLICATION_VOIP);
            encoder.Bitrate = 12000;
            encoder.SignalType = Concentus.Enums.OpusSignal.OPUS_SIGNAL_VOICE;
            encoder.Complexity = 3;
            var ogg = new OpusOggWriteStream(encoder, file, new OpusTags { Comment = "Replio" }, MeetingAudioPlayer.Rate, 5, true);
            foreach (short[] samples in _queue.GetConsumingEnumerable())
            {
                if (!_failed)
                {
                    ogg.WriteSamples(samples, 0, samples.Length);
                }
            }

            ogg.Finish();
            file.Flush(true);
        }
        catch (Exception)
        {
            _failed = true;
            foreach (short[] _ in _queue.GetConsumingEnumerable())
            {
            }

            try
            {
                File.Delete(_path);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Closes the file once everything queued is encoded.</summary>
    public void Dispose()
    {
        if (!_queue.IsAddingCompleted)
        {
            _queue.CompleteAdding();
        }

        _thread.Join(TimeSpan.FromSeconds(20));
    }
}

/// <summary>Where the player's samples go: the platform's sound output, pulling 16 kHz mono 16-bit samples.</summary>
public interface IPcmOutput : IDisposable
{
    /// <summary>
    /// Starts pulling from <paramref name="read"/> (buffer, offset, count → samples written; 0 = the end).
    /// Returns false when there is no sound output.
    /// </summary>
    bool Start(Func<short[], int, int, int> read);

    /// <summary>Stops at once; nothing is pulled after it returns.</summary>
    void Stop();

    /// <summary>How far the output plays behind what it has pulled, seconds.</summary>
    double LatencySeconds { get; }

    /// <summary>Raised on the output's own thread when the source ran out and the last sample was played.</summary>
    event Action? Finished;
}

/// <summary>
/// Plays a meeting's tracks mixed together from any second. Decoding is done on the output's pulling thread, a little
/// at a time; a seek reopens the files and jumps to the Ogg page before the second, then skips to it exactly.
/// </summary>
public sealed class MeetingAudioPlayer : IDisposable
{
    public const int Rate = 16000;

    private readonly object _sync = new();
    private readonly Func<IPcmOutput?> _createOutput;
    private readonly List<Track> _tracks = [];
    private IReadOnlyList<string> _paths = [];
    private IPcmOutput? _output;
    private long _position;
    private short[] _mix = new short[Rate];
    private bool _playing;

    public MeetingAudioPlayer(Func<IPcmOutput?> createOutput)
    {
        _createOutput = createOutput;
    }

    /// <summary>Raised (on a background thread) when the sound reached its end.</summary>
    public event Action? Ended;

    public double Duration { get; private set; }

    public bool IsOpen => _paths.Count > 0;

    public bool IsPlaying => _playing;

    /// <summary>The second being heard now.</summary>
    public double Position
    {
        get
        {
            lock (_sync)
            {
                double pulled = _position / (double)Rate;
                return Math.Clamp(_playing ? pulled - (_output?.LatencySeconds ?? 0) : pulled, 0, Math.Max(0, Duration));
            }
        }
    }

    public void Open(IReadOnlyList<string> paths)
    {
        Close();
        lock (_sync)
        {
            _paths = paths;
            Duration = MeetingAudioFiles.Duration(paths);
            _position = 0;
        }
    }

    /// <summary>Plays from <paramref name="seconds"/>; false when the computer has no sound output.</summary>
    public bool Play(double seconds)
    {
        StopOutput();
        lock (_sync)
        {
            if (_paths.Count == 0)
            {
                return false;
            }

            SeekLocked(seconds);
        }

        IPcmOutput? output = _createOutput();
        if (output == null)
        {
            return false;
        }

        output.Finished += OnFinished;
        _output = output;
        _playing = true;
        if (!output.Start(Read))
        {
            output.Finished -= OnFinished;
            output.Dispose();
            _output = null;
            _playing = false;
            return false;
        }

        return true;
    }

    /// <summary>Stops where it is heard now; <see cref="Play"/> with <see cref="Position"/> goes on from there.</summary>
    public void Pause()
    {
        if (!_playing)
        {
            return;
        }

        double heard = Position;
        StopOutput();
        lock (_sync)
        {
            // What the output had pulled but not played yet is not lost: the position is the second heard.
            SeekLocked(heard);
        }
    }

    public void Seek(double seconds)
    {
        if (_playing)
        {
            Play(seconds);
            return;
        }

        lock (_sync)
        {
            SeekLocked(seconds);
        }
    }

    private void StopOutput()
    {
        IPcmOutput? output = _output;
        _output = null;
        _playing = false;
        if (output != null)
        {
            output.Finished -= OnFinished;
            try
            {
                output.Stop();
            }
            catch (Exception)
            {
            }

            output.Dispose();
        }
    }

    public void Close()
    {
        StopOutput();
        lock (_sync)
        {
            CloseTracksLocked();
            _paths = [];
            Duration = 0;
            _position = 0;
        }
    }

    public void Dispose() => Close();

    private void OnFinished()
    {
        _playing = false;
        IPcmOutput? output = _output;
        _output = null;
        if (output != null)
        {
            output.Finished -= OnFinished;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    output.Stop();
                    output.Dispose();
                }
                catch (Exception)
                {
                }
            });
        }

        lock (_sync)
        {
            SeekLocked(0);
        }

        Ended?.Invoke();
    }

    /// <summary>The output's pull: the tracks decoded and summed.</summary>
    private int Read(short[] buffer, int offset, int count)
    {
        lock (_sync)
        {
            if (_tracks.Count == 0)
            {
                return 0;
            }

            if (_mix.Length < count)
            {
                _mix = new short[count];
            }

            int produced = 0;
            Array.Clear(buffer, offset, count);
            foreach (Track track in _tracks)
            {
                int got = track.Read(_mix, count);
                for (int i = 0; i < got; i++)
                {
                    buffer[offset + i] = (short)Math.Clamp(buffer[offset + i] + _mix[i], short.MinValue, short.MaxValue);
                }

                produced = Math.Max(produced, got);
            }

            _position += produced;
            return produced;
        }
    }

    private void SeekLocked(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, Math.Max(0, Duration - 0.2));
        CloseTracksLocked();
        foreach (string path in _paths)
        {
            try
            {
                _tracks.Add(Track.OpenAt(path, seconds));
            }
            catch (Exception)
            {
                // A broken track is left out; the others still play.
            }
        }

        _position = (long)(seconds * Rate);
    }

    private void CloseTracksLocked()
    {
        foreach (Track track in _tracks)
        {
            track.Dispose();
        }

        _tracks.Clear();
    }

    /// <summary>One file being decoded, with what is left of the last decoded packet.</summary>
    private sealed class Track : IDisposable
    {
        private readonly FileStream _file;
        private readonly OpusOggReadStream _reader;
        private short[]? _packet;
        private int _packetOffset;
        private bool _ended;

        private Track(FileStream file, OpusOggReadStream reader)
        {
            _file = file;
            _reader = reader;
        }

        public static Track OpenAt(string path, double seconds)
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                var reader = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(Rate, 1), file);
                var track = new Track(file, reader);
                double start = 0;
                if (seconds > 0.5 && reader.CanSeek)
                {
                    // Lands on the page before the second (pages are ~5 s): the rest is decoded and skipped.
                    reader.SeekTo(TimeSpan.FromSeconds(seconds));
                    start = Math.Min(reader.CurrentTime.TotalSeconds, seconds);
                }

                track.Skip((long)((seconds - start) * Rate));
                return track;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        private void Skip(long samples)
        {
            short[] scratch = new short[4096];
            while (samples > 0 && !_ended)
            {
                int got = Read(scratch, (int)Math.Min(scratch.Length, samples));
                if (got == 0)
                {
                    break;
                }

                samples -= got;
            }
        }

        public int Read(short[] target, int count)
        {
            int written = 0;
            while (written < count)
            {
                if (_packet == null || _packetOffset >= _packet.Length)
                {
                    if (_ended || !_reader.HasNextPacket)
                    {
                        _ended = true;
                        break;
                    }

                    _packet = _reader.DecodeNextPacket();
                    _packetOffset = 0;
                    if (_packet == null)
                    {
                        continue;
                    }
                }

                int take = Math.Min(count - written, _packet.Length - _packetOffset);
                Array.Copy(_packet, _packetOffset, target, written, take);
                _packetOffset += take;
                written += take;
            }

            return written;
        }

        public void Dispose() => _file.Dispose();
    }
}
