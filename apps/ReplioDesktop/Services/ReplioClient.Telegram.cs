using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace ReplioDesktop.Services;

/// <summary>A Telegram chat connected to the account: the user's own chat or a group with the Replio bot.</summary>
public sealed record TelegramChat(int Id, string Title, string Kind)
{
    public bool IsGroup => Kind != "private";

    /// <summary>As the list shows it: «Анна», «Отдел продаж (группа)» (set by the view model in the interface language).</summary>
    public string Display { get; init; } = Title;
}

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
            .Select(chat => new TelegramChat(Json.Int(chat, "id") ?? 0, Json.Text(chat, "title") ?? "Telegram", Json.Text(chat, "kind") ?? "private"))
            .Where(chat => chat.Id > 0)
            .ToList();
    }
}
