using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace ReplioDesktop.Services;

/// <summary>
/// A Telegram chat connected to the account: the user's own chat or a group with the Replio bot. Paused: «Пауза» in the
/// bot or in Replio, nothing is sent there. Blocked: the person stopped the bot in Telegram («Перезапустить» brings it back).
/// </summary>
public sealed record TelegramChat(int Id, string Title, string Kind)
{
    public bool IsGroup => Kind != "private";

    public bool Paused { get; init; }

    public bool Blocked { get; init; }

    public DateTime? LastSent { get; init; }

    /// <summary>When the chat was linked (again): a chat that was already in the list and is linked anew counts as connected.</summary>
    public DateTime? Linked { get; init; }

    /// <summary>As the list shows it: «Анна», «Отдел продаж (группа)» (set by the view model in the interface language).</summary>
    public string Display { get; init; } = Title;

    /// <summary>«● работает · последнее сегодня в 13:05», «⏸ на паузе», «⚠ бот остановлен…» (set by the view model).</summary>
    public string StateText { get; init; } = string.Empty;

    public bool IsWorking => !Paused && !Blocked;

    public bool CanResume => Paused && !Blocked;
}

/// <summary>What the app itself sends to a chat, for the bot's «Статус»: after meetings «all», «some» or «none», and the «Итоги дня» hour.</summary>
public sealed record TelegramRule(int Id, string After, int? Day);

/// <summary>
/// Where to connect a chat: the bot's link for a private chat and for adding it to a group, the bot's name and the code
/// in the link (the user can send the code to the bot by hand when the link does not open Telegram).
/// </summary>
public sealed record TelegramLink(string PrivateUrl, string GroupUrl, string Bot = "", string Code = "");

/// <summary>Telegram through the Replio server (server/api/src/telegram.php): the text goes on to the chat and is not kept.</summary>
public sealed partial class ReplioClient
{
    public async Task<TelegramLink> LinkTelegramAsync(string key, CancellationToken token)
    {
        using HttpRequestMessage request = Build(HttpMethod.Post, "/telegram/link", key, new { });
        (int status, string body) = await SendAsync(request, token).ConfigureAwait(false);
        EnsureSuccess(status, body);
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        string privateUrl = Json.Text(root, "private_url") ?? throw new InvalidDataException("private_url is missing");
        // A server from before the «code» field: the code is the link's «start=».
        string code = Json.Text(root, "code") ?? CodeFromLink(privateUrl);
        return new TelegramLink(privateUrl, Json.Text(root, "group_url") ?? string.Empty, (Json.Text(root, "bot") ?? string.Empty).TrimStart('@'), code);
    }

    private static string CodeFromLink(string url)
    {
        int at = url.IndexOf("start=", StringComparison.Ordinal);
        if (at < 0)
        {
            return string.Empty;
        }

        string code = url[(at + "start=".Length)..];
        int end = code.IndexOf('&');
        return end >= 0 ? code[..end] : code;
    }

    public async Task<IReadOnlyList<TelegramChat>> GetTelegramChatsAsync(string key, CancellationToken token)
    {
        using HttpRequestMessage request = Build(HttpMethod.Get, "/telegram/chats", key, null);
        (int status, string body) = await SendAsync(request, token).ConfigureAwait(false);
        EnsureSuccess(status, body);
        return ParseChats(body);
    }

    public async Task<IReadOnlyList<TelegramChat>> RemoveTelegramChatAsync(string key, int chatId, CancellationToken token)
    {
        using HttpRequestMessage request = Build(HttpMethod.Post, "/telegram/chats/" + chatId + "/remove", key, new { });
        (int status, string body) = await SendAsync(request, token).ConfigureAwait(false);
        EnsureSuccess(status, body);
        return ParseChats(body);
    }

    /// <summary>«Проверить» (a test message from the bot), «Пауза» and «Продолжить»: the chats as they are after it.</summary>
    public async Task<IReadOnlyList<TelegramChat>> TelegramChatActionAsync(string key, int chatId, string action, CancellationToken token)
    {
        using HttpRequestMessage request = Build(HttpMethod.Post, "/telegram/chats/" + chatId + "/" + action, key, new { });
        (int status, string body) = await SendAsync(request, token).ConfigureAwait(false);
        EnsureSuccess(status, body);
        return ParseChats(body);
    }

    /// <summary>Only what the bot's «Статус» needs: no group names, no meeting texts.</summary>
    public async Task SendTelegramRulesAsync(string key, IReadOnlyList<TelegramRule> rules, CancellationToken token)
    {
        using HttpRequestMessage request = Build(HttpMethod.Post, "/telegram/rules", key,
            new { chats = rules.Select(r => new { id = r.Id, after = r.After, day = r.Day }).ToList() });
        (int status, string body) = await SendAsync(request, token).ConfigureAwait(false);
        EnsureSuccess(status, body);
    }

    /// <summary>The messages, already in Telegram's HTML (TelegramFormat), go one after another.</summary>
    public async Task SendTelegramAsync(string key, int chatId, IReadOnlyList<string> parts, CancellationToken token)
    {
        using HttpRequestMessage request = Build(HttpMethod.Post, "/telegram/send", key, new { chat = chatId, parts });
        (int status, string body) = await SendAsync(request, token).ConfigureAwait(false);
        EnsureSuccess(status, body);
    }

    private static IReadOnlyList<TelegramChat> ParseChats(string body)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("chats", out JsonElement chats) || chats.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return chats.EnumerateArray()
            .Select(chat => new TelegramChat(Json.Int(chat, "id") ?? 0, Json.Text(chat, "title") ?? "Telegram", Json.Text(chat, "kind") ?? "private")
            {
                Paused = Json.Bool(chat, "paused"),
                Blocked = Json.Bool(chat, "blocked"),
                LastSent = Utc(Json.Text(chat, "last_sent")),
                Linked = Utc(Json.Text(chat, "linked"))
            })
            .Where(chat => chat.Id > 0)
            .ToList();
    }

    private static DateTime? Utc(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime time)
            ? time
            : null;
}
