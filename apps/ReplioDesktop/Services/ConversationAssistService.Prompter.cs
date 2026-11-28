using System.Text;
using System.Text.Json;

namespace ReplioDesktop.Services;

/// <summary>The prompter's translation of one line of the other side: its language and the Russian text (empty when it is Russian).</summary>
public sealed record PrompterTranslation(string Language, string Russian, AssistTokenUsage? Usage);

/// <summary>
/// Translations for «Суфлёр», through the same gateway as the live hints (with «X-Replio-Purpose: prompter»: the endpoint
/// comes from MainViewModel.PrompterEndpoint). The client is called directly: these prompts name their target language
/// themselves and must not be switched to English with the interface.
/// </summary>
public partial class ConversationAssistService
{
    /// <summary>
    /// Gemini Flash thinks for ~4 s by default before a one-line translation; «low» brings it to ~2 s. Claude models
    /// (Haiku) answer in ~1 s without thinking, and asking them to reason would only slow them down.
    /// </summary>
    private static string? PrompterReasoning(string model) =>
        model.Contains("haiku", StringComparison.OrdinalIgnoreCase) || model.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
        model.Contains("anthropic", StringComparison.OrdinalIgnoreCase)
            ? null
            : "low";

    /// <summary>The prompter key went down: the connection to the service is opened while the user is still speaking.</summary>
    public Task WarmUpAsync(LlmEndpoint endpoint) => _openAiClient.WarmUpAsync(endpoint);

    /// <summary>One line of the other side into Russian, with the language it was in.</summary>
    public async Task<PrompterTranslation> TranslateToRussianAsync(
        string text,
        string expectedLanguage,
        string glossary,
        IReadOnlyList<string> previousLines,
        string model,
        LlmEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        string systemPrompt =
            "You translate live subtitles of a call for a Russian-speaking user. " +
            "Reply with JSON only, no markdown: {\"lang\":\"<ISO 639-1 code of the original>\",\"ru\":\"<Russian translation>\"}. " +
            "If the original is already Russian, put an empty string in \"ru\". " +
            "Translate the meaning faithfully in natural spoken Russian, as short as the original, no comments. " +
            "Keep personal names, company and product names and the listed terms as they are: do not translate or transliterate them.";
        var prompt = new StringBuilder();
        AppendGlossary(prompt, glossary);
        if (!string.IsNullOrWhiteSpace(expectedLanguage))
        {
            prompt.Append("The other side usually speaks: ").Append(expectedLanguage).Append('\n');
        }

        if (previousLines.Count > 0)
        {
            prompt.Append("Previous lines, for context only:\n");
            foreach (string line in previousLines)
            {
                prompt.Append("- ").Append(line).Append('\n');
            }
        }

        prompt.Append("Line to translate:\n").Append(text.Trim());
        LlmResponse response = await _openAiClient.CompleteAsync(
            endpoint,
            new LlmRequest
            {
                Model = model,
                SystemPrompt = systemPrompt,
                UserPrompt = prompt.ToString(),
                ReasoningEffort = PrompterReasoning(model),
                ForceReasoning = true,
                Temperature = 0.1,
                MaxTokens = 400
            },
            cancellationToken);
        (string language, string russian) = ParseIncoming(response.Text);
        return new PrompterTranslation(language, russian, response.Usage);
    }

    /// <summary>The user's Russian phrase into the other side's language, to be read out by the user.</summary>
    public async Task<AssistResult> TranslatePhraseAsync(
        string russian,
        string targetLanguage,
        string glossary,
        string conversation,
        string model,
        LlmEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        string systemPrompt =
            $"You help a Russian speaker talk in a call in {targetLanguage}. Translate the user's Russian phrase into natural " +
            $"spoken {targetLanguage} that the user will read out loud right now. Keep the meaning and the tone, keep it short " +
            "and easy to pronounce. Use the polite form of address where the language has one (Sie, vous, usted, Lei…) unless " +
            "the conversation is clearly informal. Keep personal names, company and product names and the listed terms unchanged. " +
            "Return only the translation, without quotes, notes or transliteration.";
        var prompt = new StringBuilder();
        AppendGlossary(prompt, glossary);
        if (!string.IsNullOrWhiteSpace(conversation))
        {
            prompt.Append("Recent conversation (latest last):\n").Append(conversation.Trim()).Append("\n\n");
        }

        prompt.Append("Russian phrase:\n").Append(russian.Trim());
        LlmResponse response = await _openAiClient.CompleteAsync(
            endpoint,
            new LlmRequest
            {
                Model = model,
                SystemPrompt = systemPrompt,
                UserPrompt = prompt.ToString(),
                ReasoningEffort = PrompterReasoning(model),
                ForceReasoning = true,
                Temperature = 0.2,
                MaxTokens = 400
            },
            cancellationToken);
        return AssistResult.From(response, CleanPhrase(response.Text));
    }

    private static void AppendGlossary(StringBuilder prompt, string glossary)
    {
        if (!string.IsNullOrWhiteSpace(glossary))
        {
            prompt.Append("Names and terms of this group (keep as written): ").Append(glossary.Trim()).Append('\n');
        }
    }

    /// <summary>{"lang":"en","ru":"…"}, tolerant of a code fence or text around it; plain text counts as the translation.</summary>
    private static (string Language, string Russian) ParseIncoming(string raw)
    {
        string text = (raw ?? string.Empty).Trim();
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text[start..(end + 1)]);
                JsonElement root = document.RootElement;
                string language = root.TryGetProperty("lang", out JsonElement lang) && lang.ValueKind == JsonValueKind.String
                    ? (lang.GetString() ?? string.Empty).Trim().ToLowerInvariant()
                    : string.Empty;
                string russian = root.TryGetProperty("ru", out JsonElement ru) && ru.ValueKind == JsonValueKind.String
                    ? (ru.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                return (language.Length is >= 2 and <= 3 ? language : string.Empty, russian);
            }
            catch (JsonException)
            {
                // Not JSON after all: the text below is the best there is.
            }
        }

        return (string.Empty, CleanPhrase(text));
    }

    private static string CleanPhrase(string raw)
    {
        string text = (raw ?? string.Empty).Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            text = text.Trim('`').Trim();
        }

        if (text.Length >= 2 && (text[0] == '"' || text[0] == '«' || text[0] == '“') && (text[^1] == '"' || text[^1] == '»' || text[^1] == '”'))
        {
            text = text[1..^1].Trim();
        }

        return text;
    }
}
