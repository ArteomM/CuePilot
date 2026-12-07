using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;

namespace ReplioDesktop.Services;

public enum ExportFormat
{
    Docx,
    Pdf,
    Markdown,
    Text,
    /// <summary>A page that opens in any browser: only the group's report is saved so (GroupReportHtml.cs).</summary>
    Html
}

public enum ExportBlockKind
{
    Heading,
    Bullet,
    Paragraph
}

public sealed record ExportRun(string Text, bool Bold);

public sealed record ExportBlock(ExportBlockKind Kind, IReadOnlyList<ExportRun> Runs, int Level = 0)
{
    public string PlainText => string.Concat(Runs.Select(r => r.Text));
}

/// <summary>A summary, transcript or email ready to be written to a file: the meeting's name, a line under it, the text.</summary>
public sealed record ExportDocument(string Title, string Subtitle, IReadOnlyList<ExportBlock> Blocks);

/// <summary>
/// «Сохранить ▾» next to «Копировать» (Arteom 2026-11-28, plan v2, stage 1): Word, PDF, Markdown and plain text, made
/// here without Office. Word is a small hand-written .docx; PDF is laid out with PdfPig (already in the app for reading
/// PDFs) in Manrope, the app's font, which has Latin and Cyrillic: other scripts (Chinese, emoji) come out as «?» in PDF
/// only.
/// </summary>
public static class SessionExport
{
    private static readonly Regex Heading = new(@"^\s{0,3}(#{1,6})\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^(\s*)[-*•]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[([^\]\n]+)\]\(([^)\s]+)\)", RegexOptions.Compiled);
    private static readonly Regex Emphasis = new(@"(?<![\*\w])\*(?!\s)([^*\n]+?)\*(?!\*)|`([^`\n]+)`", RegexOptions.Compiled);

    public static string Extension(ExportFormat format) => format switch
    {
        ExportFormat.Docx => "docx",
        ExportFormat.Pdf => "pdf",
        ExportFormat.Markdown => "md",
        ExportFormat.Html => "html",
        _ => "txt"
    };

    public static string MimeType(ExportFormat format) => format switch
    {
        ExportFormat.Docx => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ExportFormat.Pdf => "application/pdf",
        ExportFormat.Markdown => "text/markdown",
        ExportFormat.Html => "text/html",
        _ => "text/plain"
    };

    /// <summary>A file name from the meeting's name: no characters Windows or macOS refuse, not too long.</summary>
    public static string FileName(string name, ExportFormat format)
    {
        string clean = Regex.Replace(name ?? string.Empty, @"[\\/:*?""<>|\r\n\t]+", " ");
        clean = Regex.Replace(clean, @"\s{2,}", " ").Trim().Trim('.');
        if (clean.Length > 90)
        {
            clean = clean[..90].TrimEnd();
        }

        return (clean.Length == 0 ? "Replio" : clean) + "." + Extension(format);
    }

    /// <summary>Summary or email text: «## » headings, «- » points, **bold**; links keep their words.</summary>
    public static ExportDocument FromMarkdown(string title, string subtitle, string markdown)
    {
        var blocks = new List<ExportBlock>();
        foreach (string raw in (markdown ?? string.Empty).Replace("\r", string.Empty).Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            Match heading = Heading.Match(raw);
            if (heading.Success)
            {
                blocks.Add(new ExportBlock(ExportBlockKind.Heading, Runs(heading.Groups[2].Value, allBold: true), heading.Groups[1].Value.Length));
                continue;
            }

            Match bullet = Bullet.Match(raw);
            if (bullet.Success)
            {
                int level = Math.Min(3, bullet.Groups[1].Value.Replace("\t", "  ").Length / 2);
                blocks.Add(new ExportBlock(ExportBlockKind.Bullet, Runs(bullet.Groups[2].Value), level));
                continue;
            }

            blocks.Add(new ExportBlock(ExportBlockKind.Paragraph, Runs(raw.Trim())));
        }

        return new ExportDocument(title, subtitle, blocks);
    }

    /// <summary>Transcript lines: «[10:02:15] Имя:» in bold, then the words; the prompter's translation as its own line.</summary>
    public static ExportDocument FromTranscript(string title, string subtitle, IEnumerable<(string Time, string Speaker, string Text, string? Translation)> lines)
    {
        var blocks = new List<ExportBlock>();
        foreach ((string time, string speaker, string text, string? translation) in lines)
        {
            string head = "[" + time + "]" + (string.IsNullOrWhiteSpace(speaker) ? string.Empty : " " + speaker.Trim() + ":");
            blocks.Add(new ExportBlock(ExportBlockKind.Paragraph, [new ExportRun(head + " ", true), new ExportRun(text.Trim(), false)]));
            if (!string.IsNullOrWhiteSpace(translation))
            {
                blocks.Add(new ExportBlock(ExportBlockKind.Paragraph, [new ExportRun("↳ " + translation.Trim(), false)], 1));
            }
        }

        return new ExportDocument(title, subtitle, blocks);
    }

    public static byte[] Build(ExportDocument document, ExportFormat format) => format switch
    {
        ExportFormat.Docx => BuildDocx(document),
        ExportFormat.Pdf => BuildPdf(document),
        ExportFormat.Markdown => Encoding.UTF8.GetBytes(BuildMarkdown(document)),
        ExportFormat.Html => throw new NotSupportedException("A page is made by GroupReportHtml."),
        _ => Encoding.UTF8.GetBytes(BuildText(document))
    };

    private static List<ExportRun> Runs(string text, bool allBold = false)
    {
        // Links keep their words (a local screenshot address means nothing in a file sent on), *x* and `x` lose the marks.
        text = Link.Replace(text, m => m.Groups[2].Value.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? m.Groups[1].Value + " (" + m.Groups[2].Value + ")"
            : m.Groups[1].Value);
        text = Emphasis.Replace(text, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        var runs = new List<ExportRun>();
        string[] parts = text.Split("**");
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
            {
                runs.Add(new ExportRun(parts[i], allBold || i % 2 == 1));
            }
        }

        return runs;
    }

    private static string BuildMarkdown(ExportDocument document)
    {
        var text = new StringBuilder();
        text.Append("# ").AppendLine(document.Title).AppendLine();
        if (document.Subtitle.Length > 0)
        {
            text.Append('*').Append(document.Subtitle).AppendLine("*").AppendLine();
        }

        ExportBlockKind? previous = null;
        foreach (ExportBlock block in document.Blocks)
        {
            string line = string.Concat(block.Runs.Select(r => r.Bold && block.Kind != ExportBlockKind.Heading ? "**" + r.Text.Trim() + "** " : r.Text)).TrimEnd();
            switch (block.Kind)
            {
                case ExportBlockKind.Heading:
                    if (previous != null)
                    {
                        text.AppendLine();
                    }

                    text.Append(new string('#', Math.Clamp(block.Level, 2, 6))).Append(' ').AppendLine(line).AppendLine();
                    break;
                case ExportBlockKind.Bullet:
                    text.Append(new string(' ', block.Level * 2)).Append("- ").AppendLine(line);
                    break;
                default:
                    if (previous == ExportBlockKind.Bullet)
                    {
                        text.AppendLine();
                    }

                    text.AppendLine(line).AppendLine();
                    break;
            }

            previous = block.Kind;
        }

        return text.ToString().TrimEnd() + Environment.NewLine;
    }

    /// <summary>The document as plain text (headings in capitals, bullets «•»), as the «.txt» file has it.</summary>
    public static string ToPlainText(ExportDocument document) => BuildText(document);

    private static string BuildText(ExportDocument document)
    {
        var text = new StringBuilder();
        text.AppendLine(document.Title);
        if (document.Subtitle.Length > 0)
        {
            text.AppendLine(document.Subtitle);
        }

        text.AppendLine();
        foreach (ExportBlock block in document.Blocks)
        {
            switch (block.Kind)
            {
                case ExportBlockKind.Heading:
                    if (!text.ToString().EndsWith(Environment.NewLine + Environment.NewLine, StringComparison.Ordinal))
                    {
                        text.AppendLine();
                    }

                    text.AppendLine(block.PlainText.Trim().ToUpperInvariant());
                    break;
                case ExportBlockKind.Bullet:
                    text.Append(new string(' ', block.Level * 2)).Append("• ").AppendLine(block.PlainText.Trim());
                    break;
                default:
                    text.Append(new string(' ', block.Level * 2)).AppendLine(block.PlainText.Trim());
                    break;
            }
        }

        return text.ToString().TrimEnd() + Environment.NewLine;
    }

    // ---------- Word ----------

    private static byte[] BuildDocx(ExportDocument document)
    {
        var body = new StringBuilder();
        body.Append(Paragraph([new ExportRun(document.Title, true)], size: 36, after: 80));
        if (document.Subtitle.Length > 0)
        {
            body.Append(Paragraph([new ExportRun(document.Subtitle, false)], size: 20, after: 240, color: "6B7280"));
        }

        foreach (ExportBlock block in document.Blocks)
        {
            body.Append(block.Kind switch
            {
                ExportBlockKind.Heading => Paragraph(block.Runs, size: block.Level <= 1 ? 32 : 28, before: 240, after: 80, keepNext: true),
                ExportBlockKind.Bullet => Paragraph([new ExportRun("•\t", false), .. block.Runs], after: 60, indent: 360 + block.Level * 360, hanging: 240),
                _ => Paragraph(block.Runs, after: 120, indent: block.Level * 360)
            });
        }

        string documentXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
            body +
            "<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\" w:header=\"709\" w:footer=\"709\" w:gutter=\"0\"/></w:sectPr>" +
            "</w:body></w:document>";
        const string styles =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<w:styles xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">" +
            "<w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Arial\" w:hAnsi=\"Arial\" w:eastAsia=\"Arial\" w:cs=\"Arial\"/>" +
            "<w:sz w:val=\"22\"/><w:szCs w:val=\"22\"/><w:lang w:val=\"ru-RU\"/></w:rPr></w:rPrDefault>" +
            "<w:pPrDefault><w:pPr><w:spacing w:after=\"120\" w:line=\"276\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults>" +
            "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style>" +
            "</w:styles>";
        const string contentTypes =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
            "<Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/>" +
            "</Types>";
        const string rels =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
            "</Relationships>";
        const string documentRels =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
            "</Relationships>";

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string content)
            {
                ZipArchiveEntry entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                entryStream.Write(bytes, 0, bytes.Length);
            }

            Add("[Content_Types].xml", contentTypes);
            Add("_rels/.rels", rels);
            Add("word/document.xml", documentXml);
            Add("word/_rels/document.xml.rels", documentRels);
            Add("word/styles.xml", styles);
        }

        return stream.ToArray();
    }

    private static string Paragraph(
        IEnumerable<ExportRun> runs,
        int size = 0,
        int before = 0,
        int after = -1,
        int indent = 0,
        int hanging = 0,
        string? color = null,
        bool keepNext = false)
    {
        var p = new StringBuilder("<w:p><w:pPr>");
        if (keepNext)
        {
            p.Append("<w:keepNext/>");
        }

        if (before > 0 || after >= 0)
        {
            p.Append("<w:spacing");
            if (before > 0)
            {
                p.Append(" w:before=\"").Append(before).Append('"');
            }

            if (after >= 0)
            {
                p.Append(" w:after=\"").Append(after).Append('"');
            }

            p.Append("/>");
        }

        if (indent > 0 || hanging > 0)
        {
            p.Append("<w:ind w:left=\"").Append(indent).Append('"');
            if (hanging > 0)
            {
                p.Append(" w:hanging=\"").Append(hanging).Append('"');
            }

            p.Append("/>");
        }

        p.Append("</w:pPr>");
        foreach (ExportRun run in runs)
        {
            p.Append("<w:r><w:rPr>");
            if (run.Bold)
            {
                p.Append("<w:b/><w:bCs/>");
            }

            if (color != null)
            {
                p.Append("<w:color w:val=\"").Append(color).Append("\"/>");
            }

            if (size > 0)
            {
                p.Append("<w:sz w:val=\"").Append(size).Append("\"/><w:szCs w:val=\"").Append(size).Append("\"/>");
            }

            p.Append("</w:rPr>");
            string[] pieces = run.Text.Split('\t');
            for (int i = 0; i < pieces.Length; i++)
            {
                if (i > 0)
                {
                    p.Append("<w:tab/>");
                }

                if (pieces[i].Length > 0)
                {
                    p.Append("<w:t xml:space=\"preserve\">").Append(SecurityElement.Escape(CleanXml(pieces[i]))).Append("</w:t>");
                }
            }

            p.Append("</w:r>");
        }

        return p.Append("</w:p>").ToString();
    }

    /// <summary>Characters XML 1.0 does not allow (control codes) would make Word refuse the file.</summary>
    private static string CleanXml(string text) =>
        new(text.Where(c => c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c != 0xFFFE && c != 0xFFFF)).ToArray());

    // ---------- PDF ----------

    private const double PageWidth = 595.28;
    private const double PageHeight = 841.89;
    private const double Margin = 56;

    private static byte[] BuildPdf(ExportDocument document)
    {
        byte[] regularBytes = Font("Manrope-Regular.ttf");
        byte[] boldBytes = Font("Manrope-Bold.ttf");
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont regular = builder.AddTrueTypeFont(regularBytes);
        PdfDocumentBuilder.AddedFont bold = builder.AddTrueTypeFont(boldBytes);
        var writer = new PdfWriter(builder, regular, bold);

        writer.Write([new ExportRun(document.Title, true)], 18, 0, 6);
        if (document.Subtitle.Length > 0)
        {
            writer.Write([new ExportRun(document.Subtitle, false)], 10, 0, 14, gray: true);
        }

        foreach (ExportBlock block in document.Blocks)
        {
            switch (block.Kind)
            {
                case ExportBlockKind.Heading:
                    writer.Space(10);
                    writer.Write(block.Runs, block.Level <= 1 ? 15 : 13, 0, 4, keepWithNext: true);
                    break;
                case ExportBlockKind.Bullet:
                    writer.Write(block.Runs, 11, 14 + block.Level * 14, 3, bullet: true);
                    break;
                default:
                    writer.Write(block.Runs, 11, block.Level * 14, 6);
                    break;
            }
        }

        return builder.Build();
    }

    internal static byte[] Font(string name)
    {
        using Stream? stream = typeof(SessionExport).Assembly.GetManifestResourceStream("Replio.Fonts." + name);
        if (stream == null)
        {
            throw new InvalidOperationException("Font not found: " + name);
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Lays text out top to bottom with word wrap and new pages; bold and regular words share a line.</summary>
    private sealed class PdfWriter(PdfDocumentBuilder builder, PdfDocumentBuilder.AddedFont regular, PdfDocumentBuilder.AddedFont bold)
    {
        private static readonly char[] WordBreaks = [' ', '\t', '\n'];
        private PdfPageBuilder? _page;
        private double _y;
        private readonly Dictionary<(bool Bold, int Rune), bool> _supported = [];
        private readonly Dictionary<(bool Bold, double Size, string Text), double> _widths = [];

        public void Space(double points) => _y -= points;

        public void Write(IReadOnlyList<ExportRun> runs, double size, double indent, double after, bool gray = false, bool bullet = false, bool keepWithNext = false)
        {
            double lineHeight = size * 1.45;
            double left = Margin + indent;
            double width = PageWidth - Margin - left;
            List<List<(string Word, bool Bold, double Width)>> lines = Wrap(runs, size, width);
            if (lines.Count == 0)
            {
                return;
            }

            // A heading is not left alone at the bottom of a page.
            EnsureRoom(lineHeight * (keepWithNext ? lines.Count + 2 : 1));
            for (int i = 0; i < lines.Count; i++)
            {
                EnsureRoom(lineHeight);
                _y -= size;
                if (bullet && i == 0)
                {
                    _page!.AddText("•", size, new PdfPoint(left - 10, _y), regular);
                }

                if (gray)
                {
                    _page!.SetTextAndFillColor(107, 114, 128);
                }

                double x = left;
                double space = SpaceWidth(size);
                foreach ((string word, bool isBold, double wordWidth) in lines[i])
                {
                    _page!.AddText(word, size, new PdfPoint(x, _y), isBold ? bold : regular);
                    x += wordWidth + space;
                }

                if (gray)
                {
                    _page!.ResetColor();
                }

                _y -= lineHeight - size;
            }

            _y -= after;
        }

        /// <summary>Measuring needs a page; the first one is made early, never an extra one.</summary>
        private PdfPageBuilder Page()
        {
            if (_page == null)
            {
                _page = builder.AddPage(PageWidth, PageHeight);
                _y = PageHeight - Margin;
            }

            return _page;
        }

        private void EnsureRoom(double height)
        {
            if (_page == null || _y - height < Margin)
            {
                _page = builder.AddPage(PageWidth, PageHeight);
                _y = PageHeight - Margin;
            }
        }

        private List<List<(string Word, bool Bold, double Width)>> Wrap(IReadOnlyList<ExportRun> runs, double size, double width)
        {
            var lines = new List<List<(string, bool, double)>>();
            var line = new List<(string, bool, double)>();
            double used = 0;
            double space = SpaceWidth(size);
            foreach (ExportRun run in runs)
            {
                foreach (string piece in run.Text.Split(WordBreaks, StringSplitOptions.RemoveEmptyEntries))
                {
                    string word = Printable(piece, run.Bold);
                    if (word.Length == 0)
                    {
                        continue;
                    }

                    double w = Measure(word, run.Bold, size);
                    if (line.Count > 0 && used + space + w > width)
                    {
                        lines.Add(line);
                        line = [];
                        used = 0;
                    }

                    // A word longer than the line (a long link) is cut into pieces that fit.
                    while (w > width && word.Length > 1)
                    {
                        int cut = word.Length - 1;
                        while (cut > 1 && Measure(word[..cut], run.Bold, size) > width)
                        {
                            cut = Math.Max(1, cut * 3 / 4);
                        }

                        lines.Add([(word[..cut], run.Bold, Measure(word[..cut], run.Bold, size))]);
                        word = word[cut..];
                        w = Measure(word, run.Bold, size);
                    }

                    used += (line.Count > 0 ? space : 0) + w;
                    line.Add((word, run.Bold, w));
                }
            }

            if (line.Count > 0)
            {
                lines.Add(line);
            }

            return lines;
        }

        private double SpaceWidth(double size) => size * 0.26;

        private double Measure(string text, bool isBold, double size)
        {
            if (_widths.TryGetValue((isBold, size, text), out double cached))
            {
                return cached;
            }

            var letters = Page().MeasureText(text, size, new PdfPoint(0, 0), isBold ? bold : regular);
            double width = letters.Count == 0 ? 0 : letters[^1].EndBaseLine.X - letters[0].StartBaseLine.X;
            _widths[(isBold, size, text)] = width;
            return width;
        }

        /// <summary>Characters the font has; common signs get a lookalike, anything else (Chinese, emoji) a «?».</summary>
        private string Printable(string text, bool isBold)
        {
            var result = new StringBuilder(text.Length);
            foreach (Rune rune in text.EnumerateRunes())
            {
                string value = rune.ToString();
                if (Supports(rune, isBold))
                {
                    result.Append(value);
                    continue;
                }

                string substitute = rune.Value switch
                {
                    0x2B50 or 0x2605 or 0x2606 => "*",
                    0x2713 or 0x2714 => "v",
                    0x21B3 or 0x2192 => "->",
                    0x2190 => "<-",
                    0x00A0 or 0x2009 or 0x202F => " ",
                    _ => rune.Value >= 0x1F000 || char.IsSurrogate(value, 0) || rune.Value is >= 0x2600 and < 0x2800 ? string.Empty : "?"
                };
                result.Append(substitute);
            }

            return result.ToString().Trim();
        }

        private bool Supports(Rune rune, bool isBold)
        {
            if (_supported.TryGetValue((isBold, rune.Value), out bool ok))
            {
                return ok;
            }

            try
            {
                ok = rune.Value >= 0x20 && Page().MeasureText(rune.ToString(), 10, new PdfPoint(0, 0), isBold ? bold : regular).Count > 0;
            }
            catch (InvalidOperationException)
            {
                ok = false;
            }

            _supported[(isBold, rune.Value)] = ok;
            return ok;
        }
    }
}
