using Android.Media;
using ReplioDesktop.Services;

namespace Replio.Android.Platform;

/// <summary>
/// The meeting player's output on the phone: an AudioTrack in streaming mode (speech, media volume), fed by a thread
/// of its own from the player.
/// </summary>
internal sealed class AndroidPcmOutput : IPcmOutput
{
    private const int ChunkSamples = MeetingAudioPlayer.Rate / 10;

    private AudioTrack? _track;
    private Thread? _thread;
    private volatile bool _running;
    private Func<short[], int, int, int>? _read;

    public double LatencySeconds => 0.3;

    public event Action? Finished;

    public bool Start(Func<short[], int, int, int> read)
    {
        try
        {
            int minimum = AudioTrack.GetMinBufferSize(MeetingAudioPlayer.Rate, ChannelOut.Mono, Encoding.Pcm16bit);
            _track = new AudioTrack.Builder()
                .SetAudioAttributes(new AudioAttributes.Builder()
                    .SetUsage(AudioUsageKind.Media)!
                    .SetContentType(AudioContentType.Speech)!
                    .Build()!)
                .SetAudioFormat(new AudioFormat.Builder()
                    .SetEncoding(Encoding.Pcm16bit)!
                    .SetSampleRate(MeetingAudioPlayer.Rate)!
                    .SetChannelMask(ChannelOut.Mono)!
                    .Build()!)
                .SetBufferSizeInBytes(Math.Max(minimum, MeetingAudioPlayer.Rate / 2))
                .SetTransferMode(AudioTrackMode.Stream)
                .Build();
            _read = read;
            _running = true;
            _track.Play();
            _thread = new Thread(Loop) { IsBackground = true, Name = "meeting-player" };
            _thread.Start();
            return true;
        }
        catch (Exception)
        {
            _track?.Release();
            _track = null;
            return false;
        }
    }

    private void Loop()
    {
        var samples = new short[ChunkSamples];
        try
        {
            while (_running)
            {
                int got = _read?.Invoke(samples, 0, ChunkSamples) ?? 0;
                if (got == 0)
                {
                    // Let the last samples play out before saying it is over.
                    Thread.Sleep((int)(LatencySeconds * 1000));
                    if (_running)
                    {
                        _running = false;
                        Finished?.Invoke();
                    }

                    return;
                }

                _track?.Write(samples, 0, got, WriteMode.Blocking);
            }
        }
        catch (Exception)
        {
            if (_running)
            {
                _running = false;
                Finished?.Invoke();
            }
        }
    }

    public void Stop()
    {
        _running = false;
        try
        {
            // A blocking write returns once the track is paused and emptied.
            _track?.Pause();
            _track?.Flush();
        }
        catch (Exception)
        {
        }

        if (_thread != null && _thread != Thread.CurrentThread)
        {
            _thread.Join(500);
        }

        try
        {
            _track?.Stop();
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        Stop();
        _track?.Release();
        _track = null;
    }
}
