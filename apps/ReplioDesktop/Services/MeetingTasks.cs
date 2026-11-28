using System.Text;
using System.Text.RegularExpressions;

namespace ReplioDesktop.Services;

/// <summary>A task or a promise from a meeting's summary: what, who and by when (the last two may be empty).</summary>
public sealed record MeetingTask(string Text, string Owner, string Due, string Key);

/// <summary>
/// «Задачи» on the home screen: the «## Задачи» bullets every summary already has
/// («- <что> **(Ответственный: <кто>, Срок: <когда>)**»), read without asking the model again.
/// </summary>
public static class MeetingTasks
{
    private static readonly string[] TaskHeadings = ["задачи", "action items", "tasks", "поручения", "обещания"];
    private static readonly string[] NoTasks = ["нет явных", "нет данных", "нет задач", "no explicit", "none"];

    private static readonly Regex Bullet = new(@"^(?<indent>\s*)(?:[-*•]|\d+[.)])\s+(?<text>.+)$", RegexOptions.Compiled);
    private static readonly Regex Meta = new(@"\*{0,2}\((?<meta>[^()]*?(?:Ответственн|Срок|Owner|Due|Deadline)[^()]*)\)\*{0,2}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Marker = new(@"\[(?:снимок|важно|screenshot)\s*\d+\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Emphasis = new(@"\*\*|__|(?<!\w)[*_](?=\S)|(?<=\S)[*_](?!\w)", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    public static IReadOnlyList<MeetingTask> Parse(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return [];
        }

        var tasks = new List<MeetingTask>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        bool inTasks = false;
        foreach (string raw in SessionScreenshots.StripLinks(summary).Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            string trimmed = line.Trim();
            if (trimmed.StartsWith('#'))
            {
                string heading = trimmed.TrimStart('#', ' ').Trim().ToLowerInvariant();
                inTasks = TaskHeadings.Any(heading.StartsWith);
                continue;
            }

            if (!inTasks || trimmed.Length == 0)
            {
                continue;
            }

            Match bullet = Bullet.Match(line);
            if (!bullet.Success)
            {
                continue;
            }

            // A sub-point says more about the task above it.
            if (bullet.Groups["indent"].Value.Length >= 2 && tasks.Count > 0)
            {
                string detail = Clean(bullet.Groups["text"].Value).Text;
                if (detail.Length > 0)
                {
                    MeetingTask parent = tasks[^1];
                    tasks[^1] = parent with { Text = parent.Text.TrimEnd('.', ';') + "; " + detail };
                }

                continue;
            }

            (string text, string owner, string due) = Clean(bullet.Groups["text"].Value);
            if (text.Length < 3 || NoTasks.Any(no => text.StartsWith(no, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string key = KeyOf(text);
            if (keys.Add(key))
            {
                tasks.Add(new MeetingTask(text, owner, due, key));
            }
        }

        return tasks;
    }

    /// <summary>What marks a task done: its words, so a summary made again keeps the ticks of the same tasks.</summary>
    public static string KeyOf(string text)
    {
        var key = new StringBuilder(text.Length);
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                key.Append(c == 'ё' ? 'е' : c);
            }
            else if (key.Length > 0 && key[^1] != ' ')
            {
                key.Append(' ');
            }
        }

        string result = key.ToString().Trim();
        return result.Length <= 160 ? result : result[..160];
    }

    private static (string Text, string Owner, string Due) Clean(string text)
    {
        string owner = string.Empty;
        string due = string.Empty;
        text = Meta.Replace(text, match =>
        {
            foreach (string part in match.Groups["meta"].Value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int colon = part.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string name = part[..colon].Trim().ToLowerInvariant();
                string value = Tidy(part[(colon + 1)..]);
                if (IsUnknown(value))
                {
                    continue;
                }

                if (name.StartsWith("ответственн") || name.StartsWith("owner"))
                {
                    owner = value;
                }
                else if (name.StartsWith("срок") || name.StartsWith("due") || name.StartsWith("deadline"))
                {
                    due = value;
                }
            }

            return " ";
        });
        return (Tidy(Marker.Replace(text, " ")).TrimEnd(' ', ',', ';', '—', '-'), owner, due);
    }

    private static string Tidy(string text) => Spaces.Replace(Emphasis.Replace(text, string.Empty), " ").Trim();

    private static bool IsUnknown(string value) =>
        value.Length == 0 ||
        value.StartsWith("не указ", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("не назнач", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("нет", StringComparison.OrdinalIgnoreCase) ||
        value is "—" or "-" or "?" ||
        value.StartsWith("not ", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("n/a", StringComparison.OrdinalIgnoreCase);
}
