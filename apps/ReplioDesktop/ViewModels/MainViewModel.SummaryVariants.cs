using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>A summary the «Итоги» tab can show: the main one (empty key) or one made by a template.</summary>
public sealed record SummaryVariantOption(string Key, string Title)
{
    public override string ToString() => Title;
}

/// <summary>A template of «Ещё итоги»: a ready meeting variant (MeetingPresets.Builtin).</summary>
public sealed record SummaryTemplateOption(string Id, string Title);

/// <summary>
/// «Ещё итоги» (Arteom 2026-11-28, plan v2, stage 1): the same meeting summarised again by another template (sale,
/// interview, lecture…). The main summary stays as it is; each template keeps its latest summary, and the «Итоги» tab
/// switches between them. Made in the background: other hints and summaries keep working meanwhile.
/// </summary>
public partial class MainViewModel
{
    private string _summaryVariantKey = string.Empty;
    private IReadOnlyList<SummaryVariantOption> _summaryVariants = [];
    private readonly HashSet<string> _summaryVariantsInProgress = [];

    public RelayCommand DeleteSummaryVariantCommand { get; private set; } = null!;

    private void InitializeSummaryVariants()
    {
        DeleteSummaryVariantCommand = new RelayCommand(DeleteSelectedSummaryVariant, () => _summaryVariantKey.Length > 0);
    }

    /// <summary>The templates offered by «Ещё итоги», in the order of the ready variants.</summary>
    public IReadOnlyList<SummaryTemplateOption> SummaryTemplates =>
        MeetingPresets.Builtin.Select(id => new SummaryTemplateOption(id, L[MeetingPresets.NameKey(id)])).ToList();

    /// <summary>«Основные итоги» and the ones made by templates; shown as a choice only when there is more than one.</summary>
    public IReadOnlyList<SummaryVariantOption> SummaryVariants => _summaryVariants;

    public bool HasSummaryVariants => _summaryVariants.Count > 1;

    /// <summary>«Ещё итоги» is offered for a finished meeting with words in it, not while its file is still being transcribed.</summary>
    public bool CanMakeSummaryVariant =>
        SelectedSession is { Status: SessionStatus.Completed, ImportState: null } session && !IsEmptyRecording(session);

    public bool IsSummaryVariantSelected => _summaryVariantKey.Length > 0;

    public SummaryVariantOption? SelectedSummaryVariant
    {
        get => _summaryVariants.FirstOrDefault(v => v.Key == _summaryVariantKey) ?? _summaryVariants.FirstOrDefault();
        set
        {
            string key = value?.Key ?? string.Empty;
            if (key == _summaryVariantKey)
            {
                return;
            }

            _summaryVariantKey = key;
            OnSummaryVariantChanged();
        }
    }

    /// <summary>What the «Итоги» tab shows and «Копировать итоги» copies.</summary>
    public string DisplayedSummary
    {
        get
        {
            SessionSummaryVariant? variant = _summaryVariantKey.Length == 0
                ? null
                : SelectedSession?.ExtraSummaries?.FirstOrDefault(v => v.Preset == _summaryVariantKey);
            return variant == null
                ? CurrentSessionSummary ?? string.Empty
                : ConversationAssistService.LocalizeSummaryHeadings(variant.Text, IsEnglishInterface);
        }
    }

    /// <summary>The variants of the meeting just opened (or changed); the main summary is shown unless another is asked for.</summary>
    private void RefreshSummaryVariants(SessionSummary? session, string? select = null)
    {
        var list = new List<SummaryVariantOption> { new(string.Empty, L["SummaryVariantMain"]) };
        foreach (SessionSummaryVariant variant in session?.ExtraSummaries?.OrderBy(v => v.CreatedAt) ?? Enumerable.Empty<SessionSummaryVariant>())
        {
            string title = MeetingPresets.IsBuiltin(variant.Preset) ? L[MeetingPresets.NameKey(variant.Preset)] : variant.Title;
            list.Add(new SummaryVariantOption(variant.Preset, title));
        }

        _summaryVariants = list;
        _summaryVariantKey = select != null && list.Any(v => v.Key == select) ? select : string.Empty;
        OnPropertyChanged(nameof(SummaryVariants));
        OnPropertyChanged(nameof(HasSummaryVariants));
        OnPropertyChanged(nameof(CanMakeSummaryVariant));
        OnSummaryVariantChanged();
    }

    private void OnSummaryVariantChanged()
    {
        OnPropertyChanged(nameof(SelectedSummaryVariant));
        OnPropertyChanged(nameof(IsSummaryVariantSelected));
        OnPropertyChanged(nameof(DisplayedSummary));
        DeleteSummaryVariantCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>«Ещё итоги» → a template: the summary is written in the background and shown when it is ready.</summary>
    public async Task MakeSummaryVariantAsync(string preset)
    {
        if (SelectedSession is not { } session || !CanMakeSummaryVariant || !MeetingPresets.IsBuiltin(preset))
        {
            return;
        }

        string title = L[MeetingPresets.NameKey(preset)];
        string job = session.Id + "|" + preset;
        if (!_summaryVariantsInProgress.Add(job))
        {
            ShowFeedback(string.Format(L["SummaryVariantBusy"], title));
            return;
        }

        if (!TryValidateAssistSettings(out string settingsError))
        {
            _summaryVariantsInProgress.Remove(job);
            NotificationRequested?.Invoke(L["ErrorTitle"], settingsError, true);
            return;
        }

        ShowFeedback(string.Format(L["SummaryVariantBusy"], title));
        AppendLog($"[assist] Summary by the template «{preset}» requested.");
        try
        {
            // A meeting from a file is a recording: its summaries count like the recording's own (gateway «record»).
            AssistOptions options = BuildAssistOptions(BuildTopicHintContext(session), session, session.ImportedFrom != null ? "record" : null);
            AssistResult result = await _conversationAssistService.BuildTemplateSummaryAsync(
                session, options, title, L[MeetingPresets.FormatKey(preset)]);
            RecordAssistUsage(session, L["MoreSummaries"], result);
            string text = (result.Text ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                throw new InvalidOperationException("empty answer");
            }

            _sessionLifecycleService.SetSummaryVariant(session.Id, new SessionSummaryVariant
            {
                Preset = preset,
                Title = title,
                Text = text,
                CreatedAt = DateTime.Now
            });
            AppendLog($"[assist] Summary by the template «{preset}» ready.");
            if (ReferenceEquals(SelectedSession, session))
            {
                RefreshSummaryVariants(session, preset);
                SelectedSessionTab = "Summary";
            }

            ShowFeedback(string.Format(L["SummaryVariantReady"], title));
        }
        catch (Exception ex)
        {
            AppendLog($"[assist] Summary by the template «{preset}» failed: " + ex.Message);
            NotificationRequested?.Invoke(L["ErrorTitle"], string.Format(L["SummaryVariantFailed"], title), true);
        }
        finally
        {
            _summaryVariantsInProgress.Remove(job);
        }
    }

    private void DeleteSelectedSummaryVariant()
    {
        if (SelectedSession is not { } session || _summaryVariantKey.Length == 0)
        {
            return;
        }

        string preset = _summaryVariantKey;
        _sessionLifecycleService.RemoveSummaryVariant(session.Id, preset);
        AppendLog($"[session] Summary by the template «{preset}» deleted.");
        RefreshSummaryVariants(session);
    }
}
