using System.Runtime.InteropServices;
using ReplioDesktop.Services;

namespace Replio.Avalonia.Platform;

/// <summary>
/// The meeting player's output on the Mac: OpenAL, which macOS ships in its frameworks. Four buffers of 0.1 s are kept
/// queued by a thread of its own and refilled from the player as they are played.
/// </summary>
internal sealed class OpenAlPcmOutput : IPcmOutput
{
    private const string Library = "/System/Library/Frameworks/OpenAL.framework/OpenAL";
    private const int FormatMono16 = 0x1101;
    private const int SourceState = 0x1010;
    private const int Playing = 0x1012;
    private const int BuffersQueued = 0x1015;
    private const int BuffersProcessed = 0x1016;
    private const int BufferCount = 4;
    private const int BufferSamples = MeetingAudioPlayer.Rate / 10;

    private IntPtr _device;
    private IntPtr _context;
    private uint _source;
    private readonly uint[] _buffers = new uint[BufferCount];
    private Thread? _thread;
    private volatile bool _running;
    private Func<short[], int, int, int>? _read;

    public double LatencySeconds => 0.25;

    public event Action? Finished;

    public bool Start(Func<short[], int, int, int> read)
    {
        try
        {
            _device = alcOpenDevice(null);
            if (_device == IntPtr.Zero)
            {
                return false;
            }

            _context = alcCreateContext(_device, IntPtr.Zero);
            if (_context == IntPtr.Zero || !alcMakeContextCurrent(_context))
            {
                Release();
                return false;
            }

            alGenSources(1, out _source);
            alGenBuffers(BufferCount, _buffers);
            _read = read;
            var samples = new short[BufferSamples];
            int queued = 0;
            foreach (uint buffer in _buffers)
            {
                int got = read(samples, 0, BufferSamples);
                if (got == 0)
                {
                    break;
                }

                alBufferData(buffer, FormatMono16, samples, got * 2, MeetingAudioPlayer.Rate);
                alSourceQueueBuffers(_source, 1, [buffer]);
                queued++;
            }

            if (queued == 0)
            {
                Release();
                return false;
            }

            alSourcePlay(_source);
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "meeting-player" };
            _thread.Start();
            return true;
        }
        catch (Exception)
        {
            // No OpenAL (not a Mac) or no output device.
            Release();
            return false;
        }
    }

    private void Loop()
    {
        var samples = new short[BufferSamples];
        var one = new uint[1];
        bool ended = false;
        try
        {
            while (_running)
            {
                Thread.Sleep(20);
                alcMakeContextCurrent(_context);
                alGetSourcei(_source, BuffersProcessed, out int processed);
                while (processed-- > 0 && _running)
                {
                    alSourceUnqueueBuffers(_source, 1, one);
                    if (ended)
                    {
                        continue;
                    }

                    int got = _read?.Invoke(samples, 0, BufferSamples) ?? 0;
                    if (got == 0)
                    {
                        ended = true;
                        continue;
                    }

                    alBufferData(one[0], FormatMono16, samples, got * 2, MeetingAudioPlayer.Rate);
                    alSourceQueueBuffers(_source, 1, one);
                }

                alGetSourcei(_source, BuffersQueued, out int queued);
                alGetSourcei(_source, SourceState, out int state);
                if (queued == 0 && ended)
                {
                    _running = false;
                    Finished?.Invoke();
                    return;
                }

                if (state != Playing && queued > 0)
                {
                    // Ran dry for a moment (a slow disk): go on.
                    alSourcePlay(_source);
                }
            }
        }
        catch (Exception)
        {
            _running = false;
            Finished?.Invoke();
        }
    }

    public void Stop()
    {
        _running = false;
        if (_thread != null && _thread != Thread.CurrentThread)
        {
            _thread.Join(500);
        }

        try
        {
            if (_context != IntPtr.Zero)
            {
                alcMakeContextCurrent(_context);
                alSourceStop(_source);
            }
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        Stop();
        Release();
    }

    private void Release()
    {
        try
        {
            if (_context != IntPtr.Zero)
            {
                alcMakeContextCurrent(_context);
                if (_source != 0)
                {
                    alSourceStop(_source);
                    alSourcei(_source, 0x1009 /* AL_BUFFER */, 0);
                    alDeleteSources(1, ref _source);
                    alDeleteBuffers(BufferCount, _buffers);
                }

                alcMakeContextCurrent(IntPtr.Zero);
                alcDestroyContext(_context);
            }

            if (_device != IntPtr.Zero)
            {
                alcCloseDevice(_device);
            }
        }
        catch (Exception)
        {
        }

        _context = IntPtr.Zero;
        _device = IntPtr.Zero;
        _source = 0;
    }

    [DllImport(Library)] private static extern IntPtr alcOpenDevice(string? name);
    [DllImport(Library)] private static extern IntPtr alcCreateContext(IntPtr device, IntPtr attributes);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool alcMakeContextCurrent(IntPtr context);
    [DllImport(Library)] private static extern void alcDestroyContext(IntPtr context);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool alcCloseDevice(IntPtr device);
    [DllImport(Library)] private static extern void alGenSources(int count, out uint source);
    [DllImport(Library)] private static extern void alDeleteSources(int count, ref uint source);
    [DllImport(Library)] private static extern void alGenBuffers(int count, [Out] uint[] buffers);
    [DllImport(Library)] private static extern void alDeleteBuffers(int count, uint[] buffers);
    [DllImport(Library)] private static extern void alBufferData(uint buffer, int format, short[] data, int size, int frequency);
    [DllImport(Library)] private static extern void alSourceQueueBuffers(uint source, int count, uint[] buffers);
    [DllImport(Library)] private static extern void alSourceUnqueueBuffers(uint source, int count, [Out] uint[] buffers);
    [DllImport(Library)] private static extern void alGetSourcei(uint source, int parameter, out int value);
    [DllImport(Library)] private static extern void alSourcei(uint source, int parameter, int value);
    [DllImport(Library)] private static extern void alSourcePlay(uint source);
    [DllImport(Library)] private static extern void alSourceStop(uint source);
}
