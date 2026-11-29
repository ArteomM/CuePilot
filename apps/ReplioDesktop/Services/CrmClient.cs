using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReplioDesktop.Services;

/// <summary>A deal of the CRM: its id there, its name and its stage as the CRM names it.</summary>
public sealed record CrmDeal(string Id, string Title, string Stage)
{
    public override string ToString() => Title;
}

/// <summary>Something the CRM refused, said so the user can act on it (the token expired, no access to deals).</summary>
public sealed class CrmException(string message, bool authProblem = false) : Exception(message)
{
    /// <summary>The address or the key no longer opens the CRM: it has to be connected again.</summary>
    public bool AuthProblem { get; } = authProblem;
}

/// <summary>
/// Битрикс24 (an incoming webhook with the «CRM» right) or amoCRM (a private integration's long-lived token), from
/// the user's device: find deals, add a comment to a deal's history, add a task to it. Replio's server is not in the
/// way; the address and the key stay in this device's settings. Messages of <see cref="CrmException"/> are for the
/// user, in Russian or English as <paramref name="english"/> says.
/// </summary>
public sealed class CrmClient
{
    public const string Bitrix24 = "bitrix24";
    public const string AmoCrm = "amocrm";

    private static readonly HttpClient Http = CreateHttp();
    private readonly string _kind;
    private readonly string _address;
    private readonly string _token;
    private readonly bool _english;

    public CrmClient(string kind, string address, string token, bool english)
    {
        _kind = kind;
        _address = address;
        _token = token;
        _english = english;
    }

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Replio-CRM/1.0");
        return client;
    }

    /// <summary>
    /// The address as it should be kept: a Битрикс24 webhook ends with «/» (https://firm.bitrix24.ru/rest/1/abc/),
    /// amoCRM is only its site (https://firm.amocrm.ru). Empty when it is not such an address.
    /// </summary>
    public static string NormalizeAddress(string kind, string text)
    {
        string value = text.Trim().Trim('"', '\'', '<', '>');
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0)
        {
            return string.Empty;
        }

        if (kind == AmoCrm)
        {
            return "https://" + uri.Host;
        }

        // …/rest/<user>/<code>/ and maybe a method after it (…/profile.json): only the webhook itself.
        string[] path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int rest = Array.FindIndex(path, p => p.Equals("rest", StringComparison.OrdinalIgnoreCase));
        if (rest < 0 || path.Length < rest + 3)
        {
            return string.Empty;
        }

        return $"https://{uri.Authority}/{string.Join('/', path.Take(rest + 3))}/";
    }

    /// <summary>The CRM's own name for the account («firm.bitrix24.ru», the amoCRM account name); throws when it does not open.</summary>
    public async Task<string> CheckAsync(CancellationToken cancellationToken)
    {
        if (_kind == Bitrix24)
        {
            await BitrixAsync("crm.deal.list", new JsonObject { ["select"] = new JsonArray("ID"), ["start"] = -1 }, cancellationToken);
            return new Uri(_address).Host;
        }

        JsonNode? account = await AmoAsync(HttpMethod.Get, "/api/v4/account", null, cancellationToken);
        return account?["name"]?.GetValue<string>() is { Length: > 0 } name ? name : new Uri(_address).Host;
    }

    /// <summary>Deals whose name has <paramref name="query"/>, the recently changed first; with no query, the recent ones.</summary>
    public async Task<IReadOnlyList<CrmDeal>> FindDealsAsync(string query, CancellationToken cancellationToken)
    {
        query = query.Trim();
        var deals = new List<CrmDeal>();
        if (_kind == Bitrix24)
        {
            var request = new JsonObject
            {
                ["select"] = new JsonArray("ID", "TITLE", "STAGE_ID"),
                ["order"] = new JsonObject { ["DATE_MODIFY"] = "DESC" },
                ["start"] = -1
            };
            if (query.Length > 0)
            {
                request["filter"] = new JsonObject { ["%TITLE"] = query };
            }

            JsonNode? result = await BitrixAsync("crm.deal.list", request, cancellationToken);
            if (result is JsonArray items)
            {
                foreach (JsonNode? item in items.Take(30))
                {
                    string id = Text(item?["ID"]);
                    if (id.Length > 0)
                    {
                        deals.Add(new CrmDeal(id, Text(item?["TITLE"]), Text(item?["STAGE_ID"])));
                    }
                }
            }

            return deals;
        }

        string path = "/api/v4/leads?limit=30&order[updated_at]=desc" + (query.Length > 0 ? "&query=" + Uri.EscapeDataString(query) : string.Empty);
        JsonNode? leads = await AmoAsync(HttpMethod.Get, path, null, cancellationToken);
        if (leads?["_embedded"]?["leads"] is JsonArray list)
        {
            foreach (JsonNode? lead in list)
            {
                string id = Text(lead?["id"]);
                if (id.Length > 0)
                {
                    deals.Add(new CrmDeal(id, Text(lead?["name"]), string.Empty));
                }
            }
        }

        return deals;
    }

    /// <summary>A comment in the deal's history (Битрикс24: the timeline; amoCRM: a note).</summary>
    public async Task AddNoteAsync(string dealId, string text, CancellationToken cancellationToken)
    {
        if (_kind == Bitrix24)
        {
            await BitrixAsync("crm.timeline.comment.add", new JsonObject
            {
                ["fields"] = new JsonObject { ["ENTITY_ID"] = Number(dealId), ["ENTITY_TYPE"] = "deal", ["COMMENT"] = text }
            }, cancellationToken);
            return;
        }

        await AmoAsync(HttpMethod.Post, "/api/v4/leads/notes", new JsonArray(new JsonObject
        {
            ["entity_id"] = Number(dealId),
            ["note_type"] = "common",
            ["params"] = new JsonObject { ["text"] = text }
        }), cancellationToken);
    }

    /// <summary>A task in the deal (Битрикс24: a «дело» of the deal; amoCRM: a task of the lead) due at <paramref name="due"/>.</summary>
    public async Task AddTaskAsync(string dealId, string title, string description, DateTime due, CancellationToken cancellationToken)
    {
        if (_kind == Bitrix24)
        {
            await BitrixAsync("crm.activity.todo.add", new JsonObject
            {
                ["ownerTypeId"] = 2,   // a deal
                ["ownerId"] = Number(dealId),
                ["deadline"] = new DateTimeOffset(due).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
                ["title"] = title.Length > 250 ? title[..247] + "…" : title,
                ["description"] = description
            }, cancellationToken);
            return;
        }

        string text = description.Length > 0 ? title + "\n" + description : title;
        await AmoAsync(HttpMethod.Post, "/api/v4/tasks", new JsonArray(new JsonObject
        {
            ["text"] = text,
            ["complete_till"] = new DateTimeOffset(due).ToUnixTimeSeconds(),
            ["entity_id"] = Number(dealId),
            ["entity_type"] = "leads"
        }), cancellationToken);
    }

    // ---------- Битрикс24 ----------

    private async Task<JsonNode?> BitrixAsync(string method, JsonObject request, CancellationToken cancellationToken)
    {
        using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await Http.PostAsync(_address + method + ".json", content, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new CrmException(Say("Битрикс24 не ответил. Проверьте интернет и попробуйте ещё раз.", "Bitrix24 did not answer. Check the internet and try again."));
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonNode? root = Parse(body);
            string error = Text(root?["error"]);
            if (response.IsSuccessStatusCode && error.Length == 0)
            {
                return root?["result"];
            }

            string description = Text(root?["error_description"]);
            throw error switch
            {
                "insufficient_scope" => new CrmException(Say(
                    "У вебхука Битрикс24 нет права «CRM». Откройте вебхук в Битрикс24, отметьте право «CRM (crm)» и сохраните.",
                    "The Bitrix24 webhook has no «CRM» right. Open the webhook in Bitrix24, tick «CRM (crm)» and save."), true),
                "INVALID_CREDENTIALS" or "invalid_token" or "expired_token" or "NO_AUTH_FOUND" => new CrmException(Say(
                    "Битрикс24 не принял адрес вебхука: его удалили или изменили. Создайте вебхук заново и подключите его.",
                    "Bitrix24 did not accept the webhook: it was deleted or changed. Create it again and connect it."), true),
                "ERROR_METHOD_NOT_FOUND" when method == "crm.activity.todo.add" => new CrmException(Say(
                    "Этот Битрикс24 не умеет создавать дела через вебхук. Обновите коробочную версию Битрикс24.",
                    "This Bitrix24 cannot add to-dos through a webhook. Update the on-premise Bitrix24.")),
                "QUERY_LIMIT_EXCEEDED" => new CrmException(Say(
                    "Битрикс24 просит подождать. Попробуйте через минуту.", "Bitrix24 asks to wait. Try again in a minute.")),
                "ACCESS_DENIED" => new CrmException(Say(
                    "Битрикс24: нет доступа к этой сделке у пользователя вебхука.", "Bitrix24: the webhook's user has no access to this deal.")),
                "NOT_FOUND" => new CrmException(Say("В Битрикс24 нет такой сделки (её удалили?).", "Bitrix24 has no such deal (deleted?).")),
                _ when response.StatusCode == HttpStatusCode.NotFound => new CrmException(Say(
                    "По этому адресу нет вебхука Битрикс24. Скопируйте адрес вебхука целиком.",
                    "There is no Bitrix24 webhook at this address. Copy the whole webhook address."), true),
                _ => new CrmException(Say("Битрикс24 не принял запрос: ", "Bitrix24 refused: ") +
                                      (description.Length > 0 ? description : error.Length > 0 ? error : ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)))
            };
        }
    }

    // ---------- amoCRM ----------

    private async Task<JsonNode?> AmoAsync(HttpMethod method, string path, JsonNode? payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, _address + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (payload != null)
        {
            request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new CrmException(Say("amoCRM не ответила. Проверьте интернет и адрес и попробуйте ещё раз.", "amoCRM did not answer. Check the internet and the address and try again."));
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return null;   // nothing found
            }

            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return Parse(body);
            }

            JsonNode? root = Parse(body);
            string detail = Text(root?["detail"]) is { Length: > 0 } d ? d : Text(root?["title"]);
            throw (int)response.StatusCode switch
            {
                401 => new CrmException(Say(
                    "amoCRM не приняла ключ: он истёк или его отозвали. Создайте новый долгосрочный токен и подключите заново.",
                    "amoCRM did not accept the key: it expired or was revoked. Make a new long-lived token and connect again."), true),
                402 => new CrmException(Say("Аккаунт amoCRM не оплачен: amoCRM не пускает запросы.", "The amoCRM account is not paid: amoCRM refuses requests.")),
                403 => new CrmException(Say("amoCRM: у ключа нет доступа к сделкам.", "amoCRM: the key has no access to deals."), true),
                404 => new CrmException(Say("amoCRM: нет такого аккаунта или сделки. Проверьте адрес.", "amoCRM: no such account or deal. Check the address.")),
                429 => new CrmException(Say("amoCRM просит подождать. Попробуйте через минуту.", "amoCRM asks to wait. Try again in a minute.")),
                _ => new CrmException(Say("amoCRM не приняла запрос: ", "amoCRM refused: ") + (detail.Length > 0 ? detail : ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)))
            };
        }
    }

    // ---------- small things ----------

    private string Say(string russian, string english) => _english ? english : russian;

    private static JsonNode? Parse(string body)
    {
        try
        {
            return body.Length == 0 ? null : JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Text(JsonNode? node) =>
        node is JsonValue value
            ? value.TryGetValue(out string? s) ? s ?? string.Empty
            : value.TryGetValue(out long l) ? l.ToString(CultureInfo.InvariantCulture)
            : value.ToJsonString()
            : string.Empty;

    private static JsonNode Number(string id) =>
        long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) ? JsonValue.Create(number) : JsonValue.Create(id);
}
