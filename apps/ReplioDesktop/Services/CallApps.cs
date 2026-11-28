namespace ReplioDesktop.Services;

/// <summary>
/// «Начать запись?»: which app is holding the microphone, by its program file, package or bundle name. Only apps
/// made for calls count (and browsers, where Google Meet, Телемост and others run); Replio itself never does.
/// </summary>
public static class CallApps
{
    /// <summary>The name a browser gets; the screen says «в браузере».</summary>
    public const string Browser = "browser";

    private static readonly (string Fragment, string Name)[] Known =
    [
        ("vkteams", "VK Teams"),
        ("vk teams", "VK Teams"),
        ("zoom", "Zoom"),
        ("teams", "Teams"),
        ("telemost", "Телемост"),
        ("telegram", "Telegram"),
        ("whatsapp", "WhatsApp"),
        ("discord", "Discord"),
        ("skype", "Skype"),
        ("slack", "Slack"),
        ("webex", "Webex"),
        ("ciscocollabhost", "Webex"),
        ("trueconf", "TrueConf"),
        ("salutejazz", "SaluteJazz"),
        ("sbermeet", "SaluteJazz"),
        ("ktalk", "Контур.Толк"),
        ("dion", "Dion"),
        ("facetime", "FaceTime"),
        ("viber", "Viber"),
        ("mattermost", "Mattermost"),
        ("rocket.chat", "Rocket.Chat")
    ];

    private static readonly string[] Browsers =
    [
        "chrome", "msedge", "edgemac", "firefox", "safari", "yandex", "browser", "opera", "brave", "vivaldi", "chromium", "arc"
    ];

    /// <summary>The call app behind a program, package or bundle name; null for anything else (and for Replio).</summary>
    public static string? NameOf(string? program)
    {
        if (string.IsNullOrWhiteSpace(program))
        {
            return null;
        }

        string id = program.Trim().ToLowerInvariant();
        if (id.Contains("replio") || id.Contains("desktopcapture"))
        {
            return null;
        }

        foreach ((string fragment, string name) in Known)
        {
            if (id.Contains(fragment))
            {
                return name;
            }
        }

        string last = id.Split('.', '\\', '/').LastOrDefault(part => part.Length > 0) ?? id;
        foreach (string browser in Browsers)
        {
            if (browser == "arc" ? last == "arc" || id.Contains("company.thebrowser") : id.Contains(browser))
            {
                return Browser;
            }
        }

        return null;
    }
}
