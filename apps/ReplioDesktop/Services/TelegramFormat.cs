using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ReplioDesktop.Services;

/// <summary>
/// Markdown of a summary, an email or a list → the HTML Telegram understands (bold, italics, code, links), cut into
/// messages of at most <see cref="MaxPart"/> characters at line ends. Every tag opens and closes on one line, so
/// any cut between lines leaves each message valid. Headings become bold lines, bullets «•», tables plain rows.
/// </summary>
public static class TelegramFormat
{
    /// <summary>Telegram takes 4096 characters a message; the tags count too, so a margin is kept.</summary>
    public const int MaxPart = 3800;

    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s+(?<text>.+?)\s*#*\s*$", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^(?<indent>\s*)(?:[-*+•])\s+(?<text>.*)$", RegexOptions.Compiled);
    private static readonly Regex Numbered = new(@"^(?<indent>\s*)(?<n>\d+[.)])\s+(?<text>.*)$", RegexOptions.Compiled);
    private static readonly Regex Checkbox = new(@"^\[(?<x>[ xX])\]\s*", RegexOptions.Compiled);
    private static readonly Regex TableSeparator = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$", RegexOptions.Compiled);
    private static readonly Regex Rule = new(@"^\s*([-*_])(\s*\1){2,}\s*$", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[(?<text>[^\]]+)\]\((?<url>[^)\s]+)\)", RegexOptions.Compiled);
    private static readonly Regex Code = new(@"`(?<code>[^`]+)`", RegexOptions.Compiled);
    private static readonly Regex Bold = new(@"\*\*(?<t>[^*]+?)\*\*|__(?<t>[^_]+?)__", RegexOptions.Compiled);
    private static readonly Regex Italic = new(@"(?<![\w*])\*(?<t>[^*\s][^*]*?)\*(?![\w*])|(?<![\w_])_(?<t>[^_\s][^_]*?)_(?![\w_])", RegexOptions.Compiled);

    /// <summary>A title in bold and a line in italics under it (the date, the group), then the text.</summary>
    public static string Header(string title, string? subtitle)
    {
        var header = new StringBuilder();
        header.Append("<b>").Append(Escape(title.Trim())).Append("</b>");
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            header.Append('\n').Append("<i>").Append(Escape(subtitle.Trim())).Append("</i>");
        }

        return header.ToString();
    }

    public static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>Plain text (an email, a transcript): only escaped, line breaks kept.</summary>
    public static string FromPlain(string text) => Escape(text.Replace("\r\n", "\n").Trim());

    public static string FromMarkdown(string markdown)
    {
        var output = new List<string>();
        bool blank = true;
        foreach (string raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.Trim().Length == 0)
            {
                if (!blank)
                {
                    output.Add(string.Empty);
                    blank = true;
                }

                continue;
            }

            if (Rule.IsMatch(line) || TableSeparator.IsMatch(line) && line.Contains('-'))
            {
                continue;
            }

            Match heading = Heading.Match(line);
            if (heading.Success)
            {
                if (!blank)
                {
                    output.Add(string.Empty);
                }

                output.Add("<b>" + Inline(StripEmphasis(heading.Groups["text"].Value)) + "</b>");
                blank = false;
                continue;
            }

            string trimmed = line.Trim();
            if (trimmed.StartsWith('|') && trimmed.EndsWith('|') && trimmed.Length > 1)
            {
                // A table row: its cells joined, the first one in bold.
                string[] cells = trimmed.Trim('|').Split('|').Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();
                if (cells.Length > 0)
                {
                    output.Add(cells.Length == 1
                        ? Inline(cells[0])
                        : "<b>" + Inline(StripEmphasis(cells[0])) + "</b> — " + string.Join(" · ", cells.Skip(1).Select(Inline)));
                    blank = false;
                }

                continue;
            }

            if (trimmed.StartsWith('>'))
            {
                output.Add("<i>" + Inline(StripEmphasis(trimmed.TrimStart('>', ' '))) + "</i>");
                blank = false;
                continue;
            }

            Match bullet = Bullet.Match(line);
            if (bullet.Success)
            {
                string text = bullet.Groups["text"].Value;
                Match box = Checkbox.Match(text);
                string mark = box.Success ? (box.Groups["x"].Value == " " ? "☐ " : "☑ ") : Level(bullet.Groups["indent"].Value) == 0 ? "• " : "◦ ";
                if (box.Success)
                {
                    text = text[box.Length..];
                }

                output.Add(Indent(bullet.Groups["indent"].Value) + mark + Inline(text));
                blank = false;
                continue;
            }

            Match numbered = Numbered.Match(line);
            if (numbered.Success)
            {
                output.Add(Indent(numbered.Groups["indent"].Value) + numbered.Groups["n"].Value + " " + Inline(numbered.Groups["text"].Value));
                blank = false;
                continue;
            }

            output.Add(Inline(trimmed));
            blank = false;
        }

        while (output.Count > 0 && output[^1].Length == 0)
        {
            output.RemoveAt(output.Count - 1);
        }

        return string.Join("\n", output);
    }

    /// <summary>
    /// The header and the body as messages: cut at blank lines where possible, else at line ends; a line longer than a
    /// message (rare: a transcript paragraph) is cut at a space, its tags dropped.
    /// </summary>
    public static IReadOnlyList<string> Split(string header, string body, int maxPart = MaxPart)
    {
        string text = string.IsNullOrWhiteSpace(header) ? body : body.Length == 0 ? header : header + "\n\n" + body;
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (string line in SplitLongLines(text.Split('\n'), maxPart))
        {
            if (current.Length > 0 && current.Length + 1 + line.Length > maxPart)
            {
                parts.Add(current.ToString().TrimEnd('\n'));
                current.Clear();
                if (line.Length == 0)
                {
                    continue;
                }
            }

            if (current.Length > 0)
            {
                current.Append('\n');
            }

            current.Append(line);
        }

        if (current.ToString().Trim().Length > 0)
        {
            parts.Add(current.ToString().TrimEnd('\n'));
        }

        return parts;
    }

    private static IEnumerable<string> SplitLongLines(IEnumerable<string> lines, int maxPart)
    {
        foreach (string line in lines)
        {
            if (line.Length <= maxPart)
            {
                yield return line;
                continue;
            }

            string plain = Escape(WebUtility.HtmlDecode(Regex.Replace(line, "<[^>]+>", string.Empty)));
            int start = 0;
            while (start < plain.Length)
            {
                int length = Math.Min(maxPart, plain.Length - start);
                if (start + length < plain.Length)
                {
                    int space = plain.LastIndexOf(' ', start + length - 1, length);
                    int amp = plain.LastIndexOf('&', start + length - 1, length);
                    if (space > start + maxPart / 2)
                    {
                        length = space - start;
                    }
                    else if (amp > start + length - 8)
                    {
                        length = amp - start;   // do not cut «&amp;» in half
                    }
                }

                yield return plain.Substring(start, length).Trim();
                start += length;
            }
        }
    }

    private static int Level(string indent) => indent.Replace("\t", "    ").Length / 2;

    private static string Indent(string indent) => new(' ', Math.Min(6, Level(indent) * 2));

    private static string StripEmphasis(string text) => text.Replace("**", string.Empty).Replace("__", string.Empty);

    /// <summary>Escapes the text, then turns code, links, bold and italics into tags (code first: nothing inside it changes).</summary>
    private static string Inline(string text)
    {
        var codes = new List<string>();
        text = Code.Replace(text, m =>
        {
            codes.Add("<code>" + Escape(m.Groups["code"].Value) + "</code>");
            return "\u0001" + (codes.Count - 1) + "\u0002";
        });
        var links = new List<string>();
        text = Link.Replace(text, m =>
        {
            string url = m.Groups["url"].Value;
            string label = m.Groups["text"].Value;
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                return label;   // a file of the meeting: only its name
            }

            links.Add("<a href=\"" + Escape(url).Replace("\"", "&quot;", StringComparison.Ordinal) + "\">" + Escape(StripEmphasis(label)) + "</a>");
            return "\u0003" + (links.Count - 1) + "\u0004";
        });
        text = Escape(text);
        text = Bold.Replace(text, m => "<b>" + m.Groups["t"].Value + "</b>");
        text = Italic.Replace(text, m => "<i>" + m.Groups["t"].Value + "</i>");
        text = Regex.Replace(text, "\u0003(\\d+)\u0004", m => links[int.Parse(m.Groups[1].Value)]);
        return Regex.Replace(text, "\u0001(\\d+)\u0002", m => codes[int.Parse(m.Groups[1].Value)]);
    }
}
