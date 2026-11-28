namespace ReplioDesktop.Services;

/// <summary>A row of «Язык собеседника»: «auto» or a language code with its own name.</summary>
public sealed record PrompterLanguageOption(string Code, string Title)
{
    public override string ToString() => Title;
}

/// <summary>The other side's languages the prompter offers, their names for the prompts and a quick «is it Russian» check.</summary>
public static class PrompterLanguages
{
    public const string Auto = "auto";

    /// <summary>Codes in menu order after «Авто»; titles are the languages' own names.</summary>
    public static readonly (string Code, string Title, string EnglishName)[] All =
    [
        ("en", "English", "English"),
        ("de", "Deutsch", "German"),
        ("fr", "Français", "French"),
        ("es", "Español", "Spanish"),
        ("it", "Italiano", "Italian"),
        ("pt", "Português", "Portuguese"),
        ("pl", "Polski", "Polish"),
        ("tr", "Türkçe", "Turkish"),
        ("zh", "中文", "Chinese (Simplified)"),
        ("ja", "日本語", "Japanese"),
        ("ko", "한국어", "Korean"),
        ("ar", "العربية", "Arabic"),
        ("hi", "हिन्दी", "Hindi"),
        ("uk", "Українська", "Ukrainian"),
        ("kk", "Қазақша", "Kazakh")
    ];

    public static string Normalize(string? code)
    {
        string value = (code ?? string.Empty).Trim().ToLowerInvariant();
        return value.Length == 0 ? Auto : value;
    }

    /// <summary>«English», «German»… for the prompts; the code itself for a language not in the list.</summary>
    public static string EnglishName(string code)
    {
        foreach ((string c, string _, string name) in All)
        {
            if (c == code)
            {
                return name;
            }
        }

        return code;
    }

    /// <summary>Short mark over a translation: «EN», «DE»…</summary>
    public static string Badge(string? code) => string.IsNullOrWhiteSpace(code) ? string.Empty : code.Trim().ToUpperInvariant();

    /// <summary>
    /// Mostly Cyrillic without Ukrainian-only letters: Russian, no translation needed (and no request is made).
    /// Short or mixed text is not decided here.
    /// </summary>
    public static bool LooksRussian(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        int cyrillic = 0, letters = 0, ukrainian = 0;
        foreach (char c in text)
        {
            if (!char.IsLetter(c))
            {
                continue;
            }

            letters++;
            if (c >= 'Ѐ' && c <= 'ӿ')
            {
                cyrillic++;
                if ("іїєґІЇЄҐ".IndexOf(c) >= 0)
                {
                    ukrainian++;
                }
            }
        }

        return letters >= 3 && cyrillic >= letters * 0.8 && ukrainian == 0;
    }
}
