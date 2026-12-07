using System.Globalization;
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A row of «Сохранить ▾»: Word, PDF, Markdown or plain text.</summary>
public sealed record ExportFormatOption(ExportFormat Format, string Title);

/// <summary>
/// «Сохранить ▾» next to «Копировать» on «Итоги», «Транскрипт» and «Письмо» (Arteom 2026-11-28, plan v2, stage 1):
/// the text shown there goes into a Word, PDF, Markdown or text file the user picks (SessionExport.cs). The file is
/// made off the UI thread; the save dialog is the system's own.
/// </summary>
public partial class MainViewModel
{
    public const string ExportSummary = "summary";
    public const string ExportTranscript = "transcript";
    public const string ExportEmail = "email";

    public IReadOnlyList<ExportFormatOption> ExportFormats =>
    [
        new(ExportFormat.Docx, L["ExportFormatDocx"]),
        new(ExportFormat.Pdf, L["ExportFormatPdf"]),
        new(ExportFormat.Markdown, L["ExportFormatMarkdown"]),
        new(ExportFormat.Text, L["ExportFormatText"])
    ];

    /// <param name="what"><see cref="ExportSummary"/>, <see cref="ExportTranscript"/> or <see cref="ExportEmail"/>.</param>
    public async Task ExportAsync(string what, ExportFormat format)
    {
        if (what == ExportReport)
        {
            await ExportReportAsync(format);
            return;
        }

        if (SelectedSession is not { } session)
        {
            return;
        }

        string date = session.StartedAt.ToString("g", CultureInfo.CurrentCulture);
        ExportDocument? document = what switch
        {
            ExportSummary when !string.IsNullOrWhiteSpace(DisplayedSummary) => SessionExport.FromMarkdown(
                session.Title,
                date + " · " + L["ExportKindSummary"] + (IsSummaryVariantSelected && SelectedSummaryVariant is { } v ? " (" + v.Title + ")" : string.Empty),
                SessionScreenshots.RemoveSection(DisplayedSummary)),
            ExportEmail when HasFollowUpEmail => SessionExport.FromMarkdown(session.Title, date + " · " + L["ExportKindEmail"], CurrentFollowUpEmail),
            ExportTranscript when session.Transcript.Count > 0 => SessionExport.FromTranscript(
                session.Title,
                date + " · " + L["ExportKindTranscript"],
                session.Transcript.Select(line => (
                    line.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    line.IsMarker ? string.Empty : line.SpeakerName,
                    line.Text,
                    line.HasTranslation ? line.Translation : null)).ToList()),
            _ => null
        };
        if (document == null)
        {
            ShowFeedback(L["ExportEmpty"]);
            return;
        }

        string kind = what switch
        {
            ExportTranscript => L["ExportKindTranscript"],
            ExportEmail => L["ExportKindEmail"],
            _ => L["ExportKindSummary"]
        };
        try
        {
            byte[] content = await Task.Run(() => SessionExport.Build(document, format));
            string? saved = await SaveFileAsync(
                L["ExportSaveTitle"],
                SessionExport.FileName(session.Title + " — " + kind, format),
                ExportFormats.First(f => f.Format == format).Title,
                SessionExport.Extension(format),
                SessionExport.MimeType(format),
                content);
            if (saved != null)
            {
                ShowFeedback(string.Format(L["ExportSaved"], saved));
                AppendLog($"[export] {what} saved as .{SessionExport.Extension(format)}.");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[export] {what} not saved: " + ex.Message);
            NotificationRequested?.Invoke(L["ErrorTitle"], string.Format(L["ExportFailed"], ex.Message), true);
        }
    }
}
