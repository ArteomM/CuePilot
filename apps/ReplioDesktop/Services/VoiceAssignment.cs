using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

/// <summary>A stretch of a meeting's kept sound said by one voice (seconds; voices numbered from 1).</summary>
public sealed record VoiceStretch(double Start, double End, int Voice);

/// <summary>Finds the voices in a kept sound file: DesktopCapture on a computer, the app itself on the phone.</summary>
public interface IVoiceSeparator
{
    /// <summary><paramref name="speakers"/> &gt; 0 when the user said how many people spoke; progress from 0 to 1.</summary>
    Task<IReadOnlyList<VoiceStretch>> SeparateAsync(
        string soundPath,
        int speakers,
        IProgress<double>? progress,
        Action<string>? log,
        CancellationToken token);
}

/// <summary>
/// «Кто говорит»: gives the transcript's lines the voices found in the sound. A line belongs to the voice heard most
/// while it was said; a line where two people took turns (recognition cuts at pauses, and people answer without one)
/// is split where the voice changes, its words shared in proportion to the time each spoke.
/// </summary>
public static class VoiceAssignment
{
    /// <summary>A turn shorter than this inside a line is a «да», a laugh or an echo: it does not split the line.</summary>
    private const double MinTurnSeconds = 1.2;

    public sealed record Result(List<SessionTranscriptItem> Lines, List<SessionVoice> Voices);

    /// <param name="transcript">All lines of the meeting, in order.</param>
    /// <param name="onTrack">The lines whose sound is in the separated file (the other side of a call, the microphone, the file).</param>
    /// <param name="stretches">The voices found.</param>
    /// <param name="nameOf">The name of voice n until the user gives one («Собеседник 2»).</param>
    public static Result Apply(
        IReadOnlyList<SessionTranscriptItem> transcript,
        Func<SessionTranscriptItem, bool> onTrack,
        IReadOnlyList<VoiceStretch> stretches,
        Func<int, string> nameOf)
    {
        List<VoiceStretch> sorted = stretches.Where(s => s.End > s.Start).OrderBy(s => s.Start).ToList();
        var lines = new List<SessionTranscriptItem>(transcript.Count + 16);
        var order = new Dictionary<int, int>();
        var assigned = new List<(SessionTranscriptItem Line, int RawVoice)>();

        for (int index = 0; index < transcript.Count; index++)
        {
            SessionTranscriptItem line = transcript[index];
            if (!onTrack(line) || line.IsMarker || line.AudioAt is not double start)
            {
                lines.Add(line);
                continue;
            }

            double length = line.AudioLength ?? EstimateLength(transcript, index, onTrack);
            List<(int Voice, double Start, double End)> turns = TurnsWithin(sorted, start, start + Math.Max(0.5, length));
            if (turns.Count == 0)
            {
                lines.Add(line);
                continue;
            }

            List<(int Voice, double Start, double End)> real = MergeTurns(turns.Where(t => t.End - t.Start >= MinTurnSeconds).ToList());
            string[] words = line.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (real.Count >= 2 && words.Length >= 3 * real.Count && !line.HasTranslation && !line.IsPrompter)
            {
                foreach ((SessionTranscriptItem piece, int voice) in Split(line, words, real))
                {
                    Note(order, voice);
                    lines.Add(piece);
                    assigned.Add((piece, voice));
                }

                continue;
            }

            int dominant = turns.GroupBy(t => t.Voice).OrderByDescending(g => g.Sum(t => t.End - t.Start)).First().Key;
            Note(order, dominant);
            lines.Add(line);
            assigned.Add((line, dominant));
        }

        // Voices are numbered in the order they first speak in the transcript: «Собеседник 1» is heard first.
        foreach ((SessionTranscriptItem line, int raw) in assigned)
        {
            int number = order[raw];
            line.Voice = number;
            line.SpeakerName = nameOf(number);
            line.SummaryReadyText = TranscriptTextPipeline.BuildSummaryReadyText(line.SpeakerName, line.Text);
        }

        List<SessionVoice> voices = order
            .OrderBy(pair => pair.Value)
            .Select(pair => new SessionVoice
            {
                Number = pair.Value,
                Name = nameOf(pair.Value),
                Seconds = Math.Round(sorted.Where(s => s.Voice == pair.Key).Sum(s => s.End - s.Start), 1)
            })
            .ToList();
        return new Result(lines, voices);
    }

    private static void Note(Dictionary<int, int> order, int voice)
    {
        if (!order.ContainsKey(voice))
        {
            order[voice] = order.Count + 1;
        }
    }

    /// <summary>A line from before 1.1.5 has no length: up to the next line of the same sound, at most 30 s.</summary>
    private static double EstimateLength(IReadOnlyList<SessionTranscriptItem> transcript, int index, Func<SessionTranscriptItem, bool> onTrack)
    {
        double start = transcript[index].AudioAt ?? 0;
        for (int i = index + 1; i < transcript.Count; i++)
        {
            if (onTrack(transcript[i]) && transcript[i].AudioAt is double next && next > start)
            {
                return Math.Min(30, next - start);
            }
        }

        int words = transcript[index].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return Math.Clamp(words / 2.5, 1, 30);
    }

    /// <summary>The voices heard between <paramref name="from"/> and <paramref name="to"/>, cut to that time.</summary>
    private static List<(int Voice, double Start, double End)> TurnsWithin(List<VoiceStretch> sorted, double from, double to)
    {
        var turns = new List<(int, double, double)>();
        foreach (VoiceStretch stretch in sorted)
        {
            if (stretch.Start >= to)
            {
                break;
            }

            if (stretch.End <= from)
            {
                continue;
            }

            turns.Add((stretch.Voice, Math.Max(from, stretch.Start), Math.Min(to, stretch.End)));
        }

        if (turns.Count == 0)
        {
            // Recognition heard words where the voices found only a pause: the voice right next to it, within 2 s.
            VoiceStretch? near = sorted
                .Where(s => s.End > from - 2 && s.Start < to + 2)
                .OrderBy(s => Math.Min(Math.Abs(s.End - from), Math.Abs(s.Start - to)))
                .FirstOrDefault();
            if (near != null)
            {
                turns.Add((near.Voice, from, to));
            }
        }

        return turns;
    }

    private static List<(int Voice, double Start, double End)> MergeTurns(List<(int Voice, double Start, double End)> turns)
    {
        var merged = new List<(int Voice, double Start, double End)>();
        foreach ((int voice, double start, double end) in turns.OrderBy(t => t.Start))
        {
            if (merged.Count > 0 && merged[^1].Voice == voice)
            {
                merged[^1] = (voice, merged[^1].Start, Math.Max(merged[^1].End, end));
            }
            else
            {
                merged.Add((voice, start, end));
            }
        }

        return merged;
    }

    /// <summary>
    /// One line → a line per turn. Words go to the turns in proportion to their time; a cut moves to the end of a
    /// sentence when one is within three words. Each piece keeps at least two words.
    /// </summary>
    private static IEnumerable<(SessionTranscriptItem Piece, int Voice)> Split(
        SessionTranscriptItem line,
        string[] words,
        List<(int Voice, double Start, double End)> turns)
    {
        double total = turns.Sum(t => t.End - t.Start);
        var cuts = new List<int>();
        double spoken = 0;
        for (int i = 0; i < turns.Count - 1; i++)
        {
            spoken += turns[i].End - turns[i].Start;
            int cut = (int)Math.Round(words.Length * spoken / total);
            cut = SnapToSentence(words, cut);
            int previous = cuts.Count > 0 ? cuts[^1] : 0;
            int min = previous + 2;
            cut = Math.Clamp(cut, min, Math.Max(min, words.Length - 2 * (turns.Count - 1 - i)));
            cuts.Add(cut);
        }

        cuts.Add(words.Length);
        int from = 0;
        double lineStart = line.AudioAt ?? turns[0].Start;
        for (int i = 0; i < turns.Count; i++)
        {
            int to = cuts[i];
            if (to <= from)
            {
                continue;
            }

            string text = string.Join(' ', words[from..to]);
            from = to;
            double start = turns[i].Start;
            double end = i + 1 < turns.Count ? turns[i + 1].Start : (line.AudioAt ?? 0) + (line.AudioLength ?? turns[i].End - lineStart);
            yield return (new SessionTranscriptItem
            {
                Timestamp = line.Timestamp + TimeSpan.FromSeconds(Math.Max(0, start - lineStart)),
                Source = line.Source,
                SpeakerName = line.SpeakerName,
                RawText = text,
                Text = text,
                FormattedText = (line.Source == SessionSource.System ? "SYSTEM: " : "MIC: ") + text,
                SummaryReadyText = line.SummaryReadyText,
                Language = line.Language,
                AudioAt = Math.Round(start, 2),
                AudioLength = Math.Round(Math.Max(0.5, end - start), 2)
            }, turns[i].Voice);
        }
    }

    private static int SnapToSentence(string[] words, int cut)
    {
        for (int distance = 0; distance <= 3; distance++)
        {
            foreach (int candidate in new[] { cut - distance, cut + distance })
            {
                if (candidate > 1 && candidate < words.Length - 1 && words[candidate - 1].Length > 0 &&
                    ".?!…".Contains(words[candidate - 1][^1]))
                {
                    return candidate;
                }
            }
        }

        return cut;
    }
}
