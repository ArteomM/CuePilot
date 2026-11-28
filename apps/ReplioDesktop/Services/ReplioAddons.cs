using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ReplioDesktop.Services;

/// <summary>
/// The add-ons «Суфлёр» and «Локально» as GET /account reports them (contract of 2026-11-27):
/// features.prompter; addons.prompter {active, trial_available, trial_started, trial_minutes_left}; addons.local {active};
/// defaults.prompter; addons_url. A server without these fields (before they are published) leaves everything available,
/// as before: <see cref="Known"/> is false then.
/// For development only, REPLIO_DEV_ADDONS overrides what the server said (never shown in the app), for example
/// «prompter=0;trial=1;trial_left=30;local=0;team_member=1;private=0;known=1».
/// </summary>
public sealed record ReplioAddons
{
    public const string DefaultAddonsUrl = "https://replio.ru/account.html#addons";

    /// <summary>The server reports add-ons at all (features.prompter is present).</summary>
    public bool Known { get; init; }

    /// <summary>features.prompter: the add-on, the owner's account or a started trial with minutes left.</summary>
    public bool Prompter { get; init; } = true;

    public bool PrompterActive { get; init; }

    /// <summary>«Попробовать 30 минут» is offered only while this is true.</summary>
    public bool TrialAvailable { get; init; }

    public bool TrialStarted { get; init; }

    public int TrialMinutesLeft { get; init; }

    /// <summary>addons.local.active: the «Локально» add-on (speech on this computer, an own server can be set up).</summary>
    public bool LocalActive { get; init; }

    /// <summary>defaults.prompter: the translation model of the prompter («replio-fast-haiku»), null when not allowed.</summary>
    public string? PrompterModel { get; init; }

    public string AddonsUrl { get; init; } = DefaultAddonsUrl;

    /// <summary>
    /// A member of a «Команда» who does not pay for it: «Подключает тот, кто оплачивает команду» instead of the link.
    /// Only team_member = true (the field comes later; today a «Команда» is one account with seats, all devices are the
    /// payer's): without it the ordinary «Подключить на replio.ru».
    /// </summary>
    public bool TeamMember { get; init; }

    /// <summary>Overridden for development: no add-on hints are offered on «Приватный».</summary>
    public bool? PrivateOverride { get; init; }

    /// <summary>features.local_stt as overridden for development; null = as the server said.</summary>
    public bool? LocalSttOverride { get; init; }

    public static ReplioAddons Unknown { get; } = new();

    public static ReplioAddons Parse(JsonElement root)
    {
        JsonElement features = Json.Object(root, "features");
        JsonElement addons = Json.Object(root, "addons");
        JsonElement prompter = Json.Object(addons, "prompter");
        JsonElement local = Json.Object(addons, "local");
        JsonElement defaults = Json.Object(root, "defaults");
        bool known = features.ValueKind == JsonValueKind.Object && features.TryGetProperty("prompter", out JsonElement flag) &&
                     flag.ValueKind is JsonValueKind.True or JsonValueKind.False;
        var parsed = new ReplioAddons
        {
            Known = known,
            Prompter = !known || Json.Bool(features, "prompter"),
            PrompterActive = Json.Bool(prompter, "active"),
            TrialAvailable = Json.Bool(prompter, "trial_available"),
            TrialStarted = Json.Bool(prompter, "trial_started"),
            TrialMinutesLeft = Math.Max(0, Json.Int(prompter, "trial_minutes_left") ?? 0),
            LocalActive = Json.Bool(local, "active"),
            PrompterModel = Json.Text(defaults, "prompter"),
            AddonsUrl = Json.Text(root, "addons_url") is { Length: > 0 } url ? url : DefaultAddonsUrl,
            TeamMember = Json.Bool(root, "team_member")
        };
        return parsed.WithDevelopmentOverrides(Environment.GetEnvironmentVariable("REPLIO_DEV_ADDONS"));
    }

    /// <summary>«prompter=0;trial=1;trial_left=30;local=0;team_member=1;private=1;known=1»: development only.</summary>
    public ReplioAddons WithDevelopmentOverrides(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return this;
        }

        ReplioAddons result = this;
        foreach (string part in spec.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split('=', 2);
            if (pair.Length != 2)
            {
                continue;
            }

            string name = pair[0].Trim().ToLowerInvariant();
            string value = pair[1].Trim();
            bool on = value is "1" or "true" or "on" or "yes";
            result = name switch
            {
                "known" => result with { Known = on },
                "prompter" => result with { Known = true, Prompter = on, PrompterActive = on && result.PrompterActive, PrompterModel = on ? result.PrompterModel ?? "replio-fast-haiku" : null },
                "prompter_active" => result with { Known = true, PrompterActive = on, Prompter = on || result.Prompter },
                "trial" => result with { Known = true, TrialAvailable = on },
                "trial_started" => result with { Known = true, TrialStarted = on },
                "trial_left" => result with { TrialMinutesLeft = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int left) ? Math.Max(0, left) : result.TrialMinutesLeft },
                "local" => result with { Known = true, LocalActive = on, LocalSttOverride = on },
                "team_member" => result with { TeamMember = on },
                "private" => result with { PrivateOverride = on },
                "url" => result with { AddonsUrl = value },
                _ => result
            };
        }

        return result;
    }
}

/// <summary>What «Попробовать 30 минут» brought: the fresh account, or the server's words when it refused.</summary>
public sealed record PrompterTrialResult(ReplioAccountInfo? Account, string Error);

public static class ReplioAddonCalls
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>
    /// POST /v1/addons/prompter/trial with the device key, no body. 200 {"ok":true,"account":{…}} (also when the add-on is
    /// already active or the trial runs); 409 trial_used, 403 feature_not_in_plan and, before the server has it, 404:
    /// {"error":{"code","message"}} — the message is shown as it is. Runs off the UI thread. The one place to change
    /// when the contract changes.
    /// </summary>
    public static async Task<PrompterTrialResult> StartPrompterTrialAsync(string key, string deviceId, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ReplioApi.BaseUrl + "/addons/prompter/trial");
            request.Headers.AcceptLanguage.ParseAdd("ru");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            foreach ((string name, string value) in ReplioApi.Headers(deviceId, null))
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            using HttpResponseMessage response = await Http.SendAsync(request, token).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                using JsonDocument document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("account", out JsonElement account) && account.ValueKind == JsonValueKind.Object)
                {
                    return new PrompterTrialResult(ReplioAccountInfo.Parse(account.GetRawText()), string.Empty);
                }

                // An answer without the account: the caller reads /account again.
                return new PrompterTrialResult(null, string.Empty);
            }

            ReplioApiException? error = ReplioApiException.TryParse(status, body);
            if (error != null)
            {
                return new PrompterTrialResult(null, error.Message);
            }

            // Not the gateway's error format (a 404 page of the web server): the text of the answer, kept short.
            string text = body.Trim();
            return new PrompterTrialResult(null, "HTTP " + status + (text.Length > 0 && text.Length <= 200 && !text.StartsWith('<') ? ": " + text : string.Empty));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return new PrompterTrialResult(null, ex.Message);
        }
    }
}
