using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;

namespace DesktopCapture
{
    /// <summary>
    /// The sound of a meeting kept for the player (Replio «Звук встречи», plan v2 stage 2): one Ogg Opus file per source,
    /// mono 16 kHz at about 12 kbit/s (≈ 5 MB an hour each). Both files share the recording's clock: a gap in the sound
    /// (system audio is silent while nothing plays, a device switch) is filled with silence, so a second of the file is a
    /// second of the meeting and «[stt][mic][t=…]» points into it. Encoding runs on a thread of its own, never in the
    /// capture callback.
    /// </summary>
    internal sealed class MeetingAudioTrack : IDisposable
    {
        public const int Rate = 16000;

        /// <summary>A delivery later than this behind the clock is a gap: silence fills it.</summary>
        private const double GapSeconds = 0.25;

        /// <summary>A device whose clock runs ahead of the recording's by more than this loses the surplus.</summary>
        private const double AheadSeconds = 0.5;

        private readonly BlockingCollection<short[]> _queue = new BlockingCollection<short[]>(boundedCapacity: 60000);
        private readonly Thread _writer;
        private readonly string _path;
        private readonly Resampler _resampler = new Resampler();
        private long _written;
        private bool _failed;

        public MeetingAudioTrack(string path)
        {
            _path = path;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            _writer = new Thread(WriteLoop) { IsBackground = true, Name = "meeting-audio " + Path.GetFileName(path) };
            _writer.Start();
        }

        /// <summary>Seconds written so far (the length of the file once it is finished).</summary>
        public double Seconds => Interlocked.Read(ref _written) / (double)Rate;

        /// <summary>
        /// Samples of one delivery (mono, the device's rate) that reached the recording at <paramref name="arrivalSeconds"/>
        /// on its clock. Called from the capture callbacks under the capture's lock: only resampling happens here.
        /// </summary>
        public void Append(float[] samples, int sampleRate, double arrivalSeconds)
        {
            if (_failed || samples == null || samples.Length == 0 || sampleRate <= 0)
            {
                return;
            }

            double start = arrivalSeconds - samples.Length / (double)sampleRate;
            double written = _written / (double)Rate;
            int skip = 0;
            if (start - written > GapSeconds)
            {
                PadTo(start);
            }
            else if (written - start > AheadSeconds)
            {
                // The device's clock runs ahead (or a burst came late): drop what overlaps, keep a little.
                skip = (int)Math.Min(samples.Length, (written - start - 0.1) * sampleRate);
                _resampler.Reset();
            }

            if (skip >= samples.Length)
            {
                return;
            }

            short[] converted = _resampler.Process(samples, skip, sampleRate);
            Enqueue(converted);
        }

        /// <summary>Silence up to <paramref name="seconds"/> of the recording's clock (gaps, the end of the meeting).</summary>
        public void PadTo(double seconds)
        {
            long target = (long)(seconds * Rate);
            long missing = target - _written;
            _resampler.Reset();
            while (missing > 0 && !_failed)
            {
                int part = (int)Math.Min(missing, Rate);
                Enqueue(new short[part]);
                missing -= part;
            }
        }

        private void Enqueue(short[] samples)
        {
            if (samples.Length == 0)
            {
                return;
            }

            Interlocked.Add(ref _written, samples.Length);
            if (!_queue.TryAdd(samples))
            {
                // The encoder fell far behind (a frozen disk): the rest of this file is given up, the meeting goes on.
                _failed = true;
                Console.WriteLine("[audio-error] " + Path.GetFileName(_path) + ": the writer fell behind");
            }
        }

        private void WriteLoop()
        {
            try
            {
                using (var file = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    IOpusEncoder encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
                    encoder.Bitrate = 12000;
                    encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
                    encoder.Complexity = 5;
                    var tags = new OpusTags();
                    tags.Comment = "Replio";
                    var ogg = new OpusOggWriteStream(encoder, file, tags, Rate, 5, leaveOpen: true);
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
            }
            catch (Exception ex)
            {
                _failed = true;
                Console.WriteLine("[audio-error] " + Path.GetFileName(_path) + ": " + ex.Message);
                // Drain, so a capture callback never waits on a full queue.
                foreach (short[] _ in _queue.GetConsumingEnumerable())
                {
                }
            }
        }

        /// <summary>Ends the file: the writer encodes what is queued and closes it.</summary>
        public void Finish()
        {
            _queue.CompleteAdding();
            _writer.Join(TimeSpan.FromSeconds(20));
        }

        public void Dispose() => Finish();

        /// <summary>
        /// Any rate down (or up) to 16 kHz, continuous across deliveries: each output sample is the average of the input
        /// samples it covers (a box filter, enough against aliasing for speech), or a linear interpolation going up.
        /// </summary>
        private sealed class Resampler
        {
            private readonly List<float> _pending = new List<float>();
            private double _position;
            private int _rate;

            public void Reset()
            {
                _pending.Clear();
                _position = 0;
            }

            public short[] Process(float[] samples, int offset, int sampleRate)
            {
                if (sampleRate != _rate)
                {
                    Reset();
                    _rate = sampleRate;
                }

                for (int i = offset; i < samples.Length; i++)
                {
                    _pending.Add(samples[i]);
                }

                double step = sampleRate / (double)Rate;
                int window = Math.Max(1, (int)Math.Round(step));
                var output = new List<short>((int)((_pending.Count - _position) / step) + 1);
                while (_position + Math.Max(window, 2) <= _pending.Count)
                {
                    int first = (int)_position;
                    double value;
                    if (step >= 1.5)
                    {
                        double sum = 0;
                        for (int k = 0; k < window; k++)
                        {
                            sum += _pending[first + k];
                        }

                        value = sum / window;
                    }
                    else
                    {
                        double frac = _position - first;
                        value = _pending[first] * (1 - frac) + _pending[first + 1] * frac;
                    }

                    value = Math.Max(-1.0, Math.Min(1.0, value));
                    output.Add((short)Math.Round(value * short.MaxValue));
                    _position += step;
                }

                int consumed = (int)_position;
                if (consumed > 0)
                {
                    _pending.RemoveRange(0, Math.Min(consumed, _pending.Count));
                    _position -= consumed;
                }

                return output.ToArray();
            }
        }
    }

    /// <summary>Times of the samples waiting in a chunk buffer, so a recognised chunk knows where it starts in the meeting.</summary>
    internal sealed class ChunkClock
    {
        private readonly List<KeyValuePair<int, double>> _anchors = new List<KeyValuePair<int, double>>();

        /// <summary>A delivery of <paramref name="count"/> samples was appended at index <paramref name="index"/>.</summary>
        public void Added(int index, int count, int sampleRate, double arrivalSeconds)
        {
            if (count <= 0 || sampleRate <= 0)
            {
                return;
            }

            _anchors.Add(new KeyValuePair<int, double>(index, Math.Max(0, arrivalSeconds - count / (double)sampleRate)));
            if (_anchors.Count > 4096)
            {
                _anchors.RemoveRange(0, 2048);
            }
        }

        /// <summary>Seconds of the recording's clock at sample <paramref name="index"/> of the buffer; -1 when unknown.</summary>
        public double TimeAt(int index, int sampleRate)
        {
            for (int i = _anchors.Count - 1; i >= 0; i--)
            {
                if (_anchors[i].Key <= index)
                {
                    return _anchors[i].Value + (index - _anchors[i].Key) / (double)sampleRate;
                }
            }

            return _anchors.Count > 0 ? Math.Max(0, _anchors[0].Value - (_anchors[0].Key - index) / (double)sampleRate) : -1;
        }

        /// <summary>The first <paramref name="count"/> samples left the buffer (a chunk was cut).</summary>
        public void Removed(int count, int sampleRate)
        {
            if (count <= 0)
            {
                return;
            }

            double next = TimeAt(count, sampleRate);
            _anchors.RemoveAll(a => a.Key <= count);
            for (int i = 0; i < _anchors.Count; i++)
            {
                _anchors[i] = new KeyValuePair<int, double>(_anchors[i].Key - count, _anchors[i].Value);
            }

            if (next >= 0)
            {
                _anchors.Insert(0, new KeyValuePair<int, double>(0, next));
            }
        }

        public void Clear() => _anchors.Clear();
    }
}
