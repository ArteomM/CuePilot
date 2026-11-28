using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace ReplioDesktop.ViewModels;

/// <summary>
/// «Вопросы» on «Все встречи»: a question about every meeting recorded (ConversationAssistService.AskHistoryAsync),
/// in the same dialog as a group's questions; the questions are kept in home.json.
/// </summary>
public partial class MainViewModel
{
    private const int MaxHistoryQuestions = 100;

    private readonly JsonHomeStore _homeStore = new();
    private HomeData _home = new();

    /// <summary>«Все встречи» is the selected list (not a group, not «Без группы»).</summary>
    public bool IsAllMeetingsSelected => _selectedTopicItem == null || _selectedTopicItem.Kind == TopicItemKind.All;

    /// <summary>The questions shown in «Вопросы»: the group's, or those about all meetings; null on «Без группы».</summary>
    private List<TopicQuestionEntry>? CurrentQuestions =>
        SelectedTopic?.Questions ?? (IsAllMeetingsSelected ? _home.Questions : null);

    public string QuestionsEmptyTitleText => L[IsTopicSelected ? "QuestionsEmptyTitle" : "HistoryQuestionsEmptyTitle"];
    public string QuestionsEmptyHintText => L[IsTopicSelected ? "QuestionsEmptyHint" : "HistoryQuestionsEmptyHint"];
    public string AskPlaceholderText => L[IsTopicSelected ? "TopicAskPlaceholder" : "HistoryAskPlaceholder"];
    public string AskBoxTipText => L[IsTopicSelected ? "TipTopicAskBox" : "TipHistoryAskBox"];
    public string AskTipText => L[IsTopicSelected ? "TipTopicAsk" : "TipHistoryAsk"];
    public string QuestionSuggestion1Text => L[IsTopicSelected ? "QuestionSuggestion1" : "HistorySuggestion1"];
    public string QuestionSuggestion2Text => L[IsTopicSelected ? "QuestionSuggestion2" : "HistorySuggestion2"];
    public string QuestionSuggestion3Text => L[IsTopicSelected ? "QuestionSuggestion3" : "HistorySuggestion3"];
    public string QuestionSuggestion4Text => L[IsTopicSelected ? "QuestionSuggestion4" : "HistorySuggestion4"];

    /// <summary>Before the lists are built, so «Вопросы» of «Все встречи» show the saved questions from the start.</summary>
    private void InitializeHistory()
    {
        try
        {
            _home = _homeStore.Load();
        }
        catch (Exception ex)
        {
            AppendLog("[home] Load failed: " + ex.Message);
        }
    }

    /// <summary>The texts of «Вопросы» say «группа» in a group and «все встречи» on the home list.</summary>
    private void OnQuestionsScopeChanged()
    {
        OnPropertyChanged(nameof(IsAllMeetingsSelected));
        OnPropertyChanged(nameof(QuestionsEmptyTitleText));
        OnPropertyChanged(nameof(QuestionsEmptyHintText));
        OnPropertyChanged(nameof(AskPlaceholderText));
        OnPropertyChanged(nameof(AskBoxTipText));
        OnPropertyChanged(nameof(AskTipText));
        OnPropertyChanged(nameof(QuestionSuggestion1Text));
        OnPropertyChanged(nameof(QuestionSuggestion2Text));
        OnPropertyChanged(nameof(QuestionSuggestion3Text));
        OnPropertyChanged(nameof(QuestionSuggestion4Text));
    }

    private void SaveHome()
    {
        try
        {
            _homeStore.Save(_home);
        }
        catch (Exception ex)
        {
            NotificationRequested?.Invoke(L["ErrorTitle"], ex.Message, true);
            AppendLog("[home] Save failed: " + ex.Message);
        }
    }

    private Dictionary<string, string> GroupNames() =>
        _topics.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First().Name);

    /// <summary>A question about every meeting: the answer names the meetings it comes from.</summary>
    private async Task AskHistoryAsync(string questionText)
    {
        string question = questionText.Trim();
        if (!IsAllMeetingsSelected || IsTopicQuestionBusy || question.Length == 0 || CompletedSessions.Count == 0)
        {
            return;
        }

        if (!TryValidateAssistSettings(out string settingsError))
        {
            NotificationRequested?.Invoke(L["ErrorTitle"], settingsError, true);
            return;
        }

        List<SessionSummary> sessions = CompletedSessions.ToList();
        List<TopicQuestionEntry> questions = _home.Questions;
        var pending = NewQuestionItem(new TopicQuestionEntry { Question = question }, expanded: true);
        pending.IsPending = true;
        QuestionItems.Insert(0, pending);
        OnQuestionItemsChanged();
        TopicQuestionText = string.Empty;
        IsTopicQuestionBusy = true;
        try
        {
            AssistOptions options = BuildAssistOptions();
            List<TopicQuestionEntry> history = questions.ToList();
            Dictionary<string, string> groups = GroupNames();
            // Matching the question against every meeting is real work: it runs off the UI thread together with the request.
            AssistResult result = await Task.Run(() => _conversationAssistService.AskHistoryAsync(sessions, groups, history, question, options));
            if (string.IsNullOrWhiteSpace(result.Text))
            {
                throw new InvalidOperationException(L["TopicKnowledgeEmptyAnswer"]);
            }

            pending.Entry.Answer = result.Text;
            pending.Entry.AskedAt = DateTime.Now;
            pending.Entry.CostRub = result.Usage?.CostRub;
            questions.Add(pending.Entry);
            if (questions.Count > MaxHistoryQuestions)
            {
                questions.RemoveRange(0, questions.Count - MaxHistoryQuestions);
            }

            SaveHome();
            pending.IsPending = false;
            pending.Refresh();
            string cost = result.Usage?.CostRub is double rub ? $", {rub:0.##} ₽" : string.Empty;
            AppendLog($"[home] Question about all meetings answered: {sessions.Count} meeting(s), tokens={result.Usage?.TotalTokens ?? 0}{cost}.");
        }
        catch (Exception ex)
        {
            QuestionItems.Remove(pending);
            if (IsAllMeetingsSelected && string.IsNullOrWhiteSpace(TopicQuestionText))
            {
                TopicQuestionText = question;
            }

            NotificationRequested?.Invoke(L["ErrorTitle"], $"{L["OpenAiRequestFailed"]}\n{ex.Message}", true);
            AppendLog("[home] Question about all meetings failed: " + ex.Message);
        }
        finally
        {
            IsTopicQuestionBusy = false;
            OnQuestionItemsChanged();
        }
    }
}
