#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Concentus;
using Concentus.Oggfile;
using SherpaOnnx;

namespace ReplioVoices
{
    /// <summary>A stretch of the meeting said by one voice: seconds of the kept sound, voices numbered from 1.</summary>
    public sealed class VoiceSegment
    {
        public VoiceSegment(double start, double end, int voice)
        {
            Start = start;
            End = end;
            Voice = voice;
        }

        public double Start { get; }
        public double End { get; set; }
        public int Voice { get; set; }
    }

    /// <summary>
    /// «Кто говорит» (Replio plan v2 stage 2, Arteom 2026-11-28): finds the voices in a meeting's kept sound on the
    /// device itself, nothing is sent anywhere. sherpa-onnx (pyannote segmentation 3.0 + the 3D-Speaker CAM++ voice
    /// model) separates the voices of each 10-minute piece; the voices of the pieces are then matched by their voice
    /// prints, so a long meeting needs little memory (a phone too) and keeps one number per person throughout.
    /// Used by DesktopCapture (--separate-voices, a process of its own) and by the phone app in its background.
    /// </summary>
    public static class VoiceSeparation
    {
        public const int Rate = 16000;
        public const string SegmentationFile = "voice-segmentation.onnx";
        public const string VoiceModelFile = "voice-prints.onnx";

        private const int WindowSeconds = 600;
        /// <summary>Voice prints at least this alike are one person in different pieces of the meeting.</summary>
        private const float SameVoice = 0.5f;
        /// <summary>sherpa's clustering threshold inside a piece (its default; smaller gives more voices).</summary>
        private const float ClusterThreshold = 0.5f;

        /// <summary>
        /// Separates the voices of <paramref name="oggPath"/> (mono 16 kHz Ogg Opus, as Replio keeps a meeting's sound).
        /// <paramref name="speakers"/> &gt; 0 when the user said how many people spoke. <paramref name="progress"/> gets
        /// seconds done and the total; <paramref name="cancelled"/> stops between pieces.
        /// </summary>
        public static List<VoiceSegment> Run(
            string oggPath,
            string segmentation,
            string prints,
            int speakers,
            int threads,
            Action<double, double>? progress,
            Func<bool>? cancelled)
        {
            if (!File.Exists(segmentation) || !File.Exists(prints))
            {
                throw new FileNotFoundException("The voice models are missing.", File.Exists(segmentation) ? prints : segmentation);
            }

            threads = Math.Max(1, threads);
            var config = new OfflineSpeakerDiarizationConfig();
            config.Segmentation.Pyannote.Model = segmentation;
            config.Segmentation.NumThreads = threads;
            config.Embedding.Model = prints;
            config.Embedding.NumThreads = threads;
            config.Clustering.NumClusters = -1;
            config.Clustering.Threshold = ClusterThreshold;
            config.MinDurationOn = 0.3f;
            config.MinDurationOff = 0.5f;

            var extractorConfig = new SpeakerEmbeddingExtractorConfig { Model = prints, NumThreads = threads };

            using var diarization = new OfflineSpeakerDiarization(config);
            using var extractor = new SpeakerEmbeddingExtractor(extractorConfig);
            var voices = new List<VoicePrint>();
            var result = new List<VoiceSegment>();
            double total = Duration(oggPath);
            double offset = 0;
            bool forcedClusters = false;

            foreach (float[] window in ReadWindows(oggPath, WindowSeconds))
            {
                if (cancelled?.Invoke() == true)
                {
                    throw new OperationCanceledException();
                }

                double windowSeconds = window.Length / (double)Rate;
                // Told how many people spoke: a long piece is split into that many voices, the matching below joins what repeats.
                bool force = speakers > 1 && windowSeconds >= 60;
                if (force != forcedClusters)
                {
                    config.Clustering.NumClusters = force ? speakers : -1;
                    diarization.SetConfig(config);
                    forcedClusters = force;
                }

                OfflineSpeakerDiarizationSegment[] segments = diarization.Process(window);
                Dictionary<int, int> map = MatchVoices(window, segments, extractor, voices);
                foreach (OfflineSpeakerDiarizationSegment segment in segments)
                {
                    if (map.TryGetValue(segment.Speaker, out int voice))
                    {
                        result.Add(new VoiceSegment(offset + segment.Start, offset + segment.End, voice));
                    }
                }

                offset += windowSeconds;
                progress?.Invoke(offset, Math.Max(total, offset));
            }

            return Finish(result, voices, speakers);
        }

        /// <summary>A person found so far: the average of their voice prints, weighted by seconds heard.</summary>
        private sealed class VoicePrint
        {
            public VoicePrint(int id, float[] print, double seconds)
            {
                Id = id;
                Print = print;
                Seconds = seconds;
            }

            public int Id { get; }
            public float[] Print { get; private set; }
            public double Seconds { get; private set; }

            public void Add(float[] print, double seconds)
            {
                double total = Seconds + seconds;
                var sum = new float[Print.Length];
                for (int i = 0; i < sum.Length; i++)
                {
                    sum[i] = (float)((Print[i] * Seconds + print[i] * seconds) / total);
                }

                Print = Normalize(sum);
                Seconds = total;
            }
        }

        /// <summary>The voices of one piece → the meeting's people: the most alike pairs first, a new person when none is alike.</summary>
        private static Dictionary<int, int> MatchVoices(
            float[] window,
            OfflineSpeakerDiarizationSegment[] segments,
            SpeakerEmbeddingExtractor extractor,
            List<VoicePrint> voices)
        {
            var local = new List<(int Speaker, float[] Print, double Seconds)>();
            foreach (IGrouping<int, OfflineSpeakerDiarizationSegment> speaker in segments.GroupBy(s => s.Speaker))
            {
                float[]? print = PrintOf(window, speaker, extractor, out double heard);
                if (print != null)
                {
                    local.Add((speaker.Key, print, speaker.Sum(s => (double)(s.End - s.Start))));
                }
            }

            var pairs = new List<(int Local, int Global, float Score)>();
            for (int i = 0; i < local.Count; i++)
            {
                for (int g = 0; g < voices.Count; g++)
                {
                    pairs.Add((i, g, Cosine(local[i].Print, voices[g].Print)));
                }
            }

            var map = new Dictionary<int, int>();
            var usedLocal = new HashSet<int>();
            var usedGlobal = new HashSet<int>();
            foreach ((int i, int g, float score) in pairs.OrderByDescending(p => p.Score))
            {
                if (score < SameVoice || usedLocal.Contains(i) || usedGlobal.Contains(g))
                {
                    continue;
                }

                usedLocal.Add(i);
                usedGlobal.Add(g);
                voices[g].Add(local[i].Print, local[i].Seconds);
                map[local[i].Speaker] = voices[g].Id;
            }

            for (int i = 0; i < local.Count; i++)
            {
                if (!usedLocal.Contains(i))
                {
                    var voice = new VoicePrint(voices.Count == 0 ? 1 : voices.Max(v => v.Id) + 1, local[i].Print, local[i].Seconds);
                    voices.Add(voice);
                    map[local[i].Speaker] = voice.Id;
                }
            }

            return map;
        }

        /// <summary>The voice print of one voice of a piece: from its longest stretches, up to 30 seconds of them.</summary>
        private static float[]? PrintOf(
            float[] window,
            IEnumerable<OfflineSpeakerDiarizationSegment> segments,
            SpeakerEmbeddingExtractor extractor,
            out double heard)
        {
            var samples = new List<float>();
            foreach (OfflineSpeakerDiarizationSegment segment in segments.OrderByDescending(s => s.End - s.Start))
            {
                // The edges of a stretch often hold the other voice: a little is cut off where there is enough.
                double trim = segment.End - segment.Start > 2 ? 0.2 : 0;
                int from = Math.Max(0, (int)((segment.Start + trim) * Rate));
                int to = Math.Min(window.Length, (int)((segment.End - trim) * Rate));
                for (int i = from; i < to; i++)
                {
                    samples.Add(window[i]);
                }

                if (samples.Count >= 30 * Rate)
                {
                    break;
                }
            }

            heard = samples.Count / (double)Rate;
            if (samples.Count < Rate / 2)
            {
                return null;
            }

            using OnlineStream stream = extractor.CreateStream();
            stream.AcceptWaveform(Rate, samples.ToArray());
            stream.InputFinished();
            return extractor.IsReady(stream) ? Normalize(extractor.Compute(stream)) : null;
        }

        /// <summary>
        /// Told how many people spoke: the most alike voices are joined until that many are left. Then voices are
        /// numbered in the order they first speak, and stretches of one voice with a short pause are joined.
        /// </summary>
        private static List<VoiceSegment> Finish(List<VoiceSegment> segments, List<VoicePrint> voices, int speakers)
        {
            var alias = voices.ToDictionary(v => v.Id, v => v.Id);
            var alive = voices.ToList();
            // A «voice» heard for a second or two is a cough, a laugh or an echo: it joins the most alike voice.
            double speech = alive.Sum(v => v.Seconds);
            double tiny = Math.Max(3.0, speech * 0.01);
            while (alive.Count > 1 && alive.FirstOrDefault(v => v.Seconds < tiny) is { } small)
            {
                VoicePrint into = alive.Where(v => !ReferenceEquals(v, small)).OrderByDescending(v => Cosine(v.Print, small.Print)).First();
                Join(into, small, alive, alias);
            }

            while (speakers > 0 && alive.Count > speakers)
            {
                (VoicePrint a, VoicePrint b, float score) best = (alive[0], alive[1], float.MinValue);
                for (int i = 0; i < alive.Count; i++)
                {
                    for (int j = i + 1; j < alive.Count; j++)
                    {
                        float score = Cosine(alive[i].Print, alive[j].Print);
                        if (score > best.score)
                        {
                            best = (alive[i], alive[j], score);
                        }
                    }
                }

                VoicePrint keep = best.a.Seconds >= best.b.Seconds ? best.a : best.b;
                Join(keep, ReferenceEquals(keep, best.a) ? best.b : best.a, alive, alias);
            }

            var number = new Dictionary<int, int>();
            var joined = new List<VoiceSegment>();
            foreach (VoiceSegment segment in segments.OrderBy(s => s.Start))
            {
                int id = alias[segment.Voice];
                if (!number.TryGetValue(id, out int n))
                {
                    n = number.Count + 1;
                    number[id] = n;
                }

                VoiceSegment? last = joined.Count > 0 ? joined[joined.Count - 1] : null;
                if (last != null && last.Voice == n && segment.Start - last.End < 0.6)
                {
                    last.End = Math.Max(last.End, segment.End);
                    continue;
                }

                joined.Add(new VoiceSegment(segment.Start, segment.End, n));
            }

            return joined;
        }

        private static void Join(VoicePrint keep, VoicePrint gone, List<VoicePrint> alive, Dictionary<int, int> alias)
        {
            keep.Add(gone.Print, gone.Seconds);
            alive.Remove(gone);
            foreach (int id in alias.Keys.ToList())
            {
                if (alias[id] == gone.Id)
                {
                    alias[id] = keep.Id;
                }
            }
        }

        /// <summary>The sound in pieces of <paramref name="seconds"/>, as floats at 16 kHz.</summary>
        public static IEnumerable<float[]> ReadWindows(string oggPath, int seconds)
        {
            using var file = new FileStream(oggPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            IOpusDecoder decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
            var ogg = new OpusOggReadStream(decoder, file);
            int size = seconds * Rate;
            var buffer = new float[size];
            int filled = 0;
            while (ogg.HasNextPacket)
            {
                short[]? packet = ogg.DecodeNextPacket();
                if (packet == null)
                {
                    continue;
                }

                int position = 0;
                while (position < packet.Length)
                {
                    int take = Math.Min(packet.Length - position, size - filled);
                    for (int i = 0; i < take; i++)
                    {
                        buffer[filled + i] = packet[position + i] / 32768f;
                    }

                    filled += take;
                    position += take;
                    if (filled == size)
                    {
                        yield return buffer;
                        buffer = new float[size];
                        filled = 0;
                    }
                }
            }

            // A short tail is still a piece of its own: a piece of a few seconds simply finds no voices.
            if (filled > 0)
            {
                var tail = new float[filled];
                Array.Copy(buffer, tail, filled);
                yield return tail;
            }
        }

        /// <summary>Length of the sound, seconds (0 when it cannot be read).</summary>
        public static double Duration(string oggPath)
        {
            try
            {
                using var file = new FileStream(oggPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var ogg = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(Rate, 1), file);
                return ogg.TotalTime.TotalSeconds;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static float[] Normalize(float[] vector)
        {
            double norm = 0;
            foreach (float value in vector)
            {
                norm += value * value;
            }

            norm = Math.Sqrt(norm);
            if (norm <= 0)
            {
                return vector;
            }

            var result = new float[vector.Length];
            for (int i = 0; i < vector.Length; i++)
            {
                result[i] = (float)(vector[i] / norm);
            }

            return result;
        }

        private static float Cosine(float[] a, float[] b)
        {
            double sum = 0;
            int length = Math.Min(a.Length, b.Length);
            for (int i = 0; i < length; i++)
            {
                sum += a[i] * b[i];
            }

            return (float)sum;
        }
    }
}
