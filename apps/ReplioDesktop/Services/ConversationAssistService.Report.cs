using ReplioDesktop.Models;

namespace ReplioDesktop.Services;

/// <summary>«Отчёт» of a group (GroupReport.cs): one call on the analysis model; links and the number check are Replio's.</summary>
public partial class ConversationAssistService
{
    public async Task<(AssistResult Result, GroupReportResult Report)> BuildGroupReportAsync(
        GroupReportInput input,
        AssistOptions options,
        CancellationToken cancellationToken = default)
    {
        ReportContext context = GroupReport.Prepare(input);
        string systemPrompt =
            "You write a status report of a project or a client from the user's meetings and the group's documents, " +
            "for a manager who has two minutes. Be factual, terse and concrete; prefer facts with dates, numbers and names. " +
            "Every fact carries its source label; a fact without a source is not written. Never invent labels, numbers, dates or names. " +
            "Judge the status honestly: «Есть риски» when something threatens a date, money or quality; «Отстаём» when a date was already missed " +
            "or tasks are overdue. Write in Russian.";
        string userPrompt = context.Text + "\n" + GroupReport.Instructions(input.English);
        LlmResponse response = await CompleteAsync(options, AssistModelTier.Analysis, systemPrompt, userPrompt, [], cancellationToken);
        GroupReportResult report = GroupReport.Finish(response.Text ?? string.Empty, input, context);
        return (AssistResult.From(response, report.Markdown), report);
    }
}
