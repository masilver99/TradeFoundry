using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradeFoundry.Core;

namespace TradeFoundry.Services.Social;

/// <summary>The post to send. <paramref name="PublicImageUrl"/> is used by platforms that fetch images themselves (Threads).</summary>
/// <param name="IdempotencyKey">Stable for the local post, so a retried request does not post twice: Mastodon's Idempotency-Key, and the seed of Bluesky's record key.</param>
/// <param name="CreatedUtc">When the local post was created; with the idempotency key it fixes Bluesky's record key across attempts.</param>
/// <param name="IsRetry">A later attempt at a post that may already have gone out; clients look for it before sending.</param>
/// <param name="PendingRemoteId">What an earlier attempt left on the platform before it failed (a Threads container).</param>
/// <param name="OnPending">Called with that id as soon as the platform returns it, so it survives a failure later in the attempt.</param>
public sealed record SocialPublishRequest(string Text, string? LinkUrl, byte[]? Image, string? ImageContentType, string ImageAlt, string? PublicImageUrl,
    SocialReplyTarget? Reply, string Visibility, Guid IdempotencyKey, int ImageWidth = 0, int ImageHeight = 0,
    DateTimeOffset? CreatedUtc = null, bool IsRetry = false, string? PendingRemoteId = null, Action<string>? OnPending = null);

/// <summary>What a reply points at: the thread's first post and the post replied to. Bluesky needs both ids and content ids.</summary>
public sealed record SocialReplyTarget(string RootId, string RootCid, string ParentId, string ParentCid);

public sealed record SocialPublishResult(string RemoteId, string RemoteCid, string Url);

/// <param name="NewCredential">A refreshed credential to store instead of the old one (Threads tokens are refreshed before they expire).</param>
public sealed record SocialCredentialCheck(string Handle, string RemoteUserId, int? MaxCharacters, DateTimeOffset? ExpiresUtc, string? NewCredential = null);

public interface ISocialPlatformClient
{
    string Platform { get; }
    Task<SocialCredentialCheck> VerifyAsync(SocialAccount account, string credential, CancellationToken cancellationToken);
    Task<SocialPublishResult> PublishAsync(SocialAccount account, string credential, SocialPublishRequest request, CancellationToken cancellationToken);
}

public sealed class SocialPlatformException(string message) : InvalidOperationException(message);

internal static class SocialHttp
{
    public const string ClientName = "Social";

    public static async Task<JsonNode> ReadJson(HttpResponseMessage response, string platform, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new SocialPlatformException($"{SocialPlatforms.Label(platform)} rejected the request (HTTP {(int)response.StatusCode}): {ErrorText(body)}");
        try { return JsonNode.Parse(body) ?? throw new JsonException(); }
        catch (JsonException) { throw new SocialPlatformException($"{SocialPlatforms.Label(platform)} returned a response TradeFoundry could not read."); }
    }

    /// <summary>The platform's own error message: Bluesky's "message", Mastodon's "error", Threads' "error.message", Telegram's "description".</summary>
    public static string ErrorText(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            var text = node?["message"]?.GetValue<string>()
                ?? (node?["error"] is JsonObject error ? error["message"]?.GetValue<string>() : node?["error"]?.GetValue<string>())
                ?? node?["error_description"]?.GetValue<string>()
                ?? node?["description"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(text)) return text.Length > 500 ? text[..500] : text;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return string.IsNullOrWhiteSpace(body) ? "no details" : body.Length > 300 ? body[..300] : body;
    }

    public static string Required(JsonNode node, string name, string platform) =>
        node[name]?.GetValue<object>()?.ToString() is { Length: > 0 } value ? value
            : throw new SocialPlatformException($"{SocialPlatforms.Label(platform)}'s response was missing \"{name}\".");

    public static Uri BaseUrl(string server, string platform)
    {
        var value = server.Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback) || uri.UserInfo.Length > 0)
            throw new SocialPlatformException($"Enter the {SocialPlatforms.Label(platform)} server as an HTTPS address, such as https://mastodon.social.");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }
}

/// <summary>Bluesky over the AT Protocol, signed in with an app password.</summary>
public sealed class BlueskyClient(IHttpClientFactory clients, TimeProvider? time = null) : ISocialPlatformClient
{
    /// <summary>Bluesky's image blob limit.</summary>
    public const int MaxImageBytes = 1_000_000;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (string Jwt, string Did, string Handle, DateTimeOffset Expires)> _sessions = new();

    public string Platform => SocialPlatforms.Bluesky;

    public async Task<SocialCredentialCheck> VerifyAsync(SocialAccount account, string credential, CancellationToken cancellationToken)
    {
        _sessions.TryRemove(SessionKey(account), out _);
        var session = await Session(account, credential, cancellationToken);
        return new(session.Handle, session.Did, 300, null);
    }

    public async Task<SocialPublishResult> PublishAsync(SocialAccount account, string credential, SocialPublishRequest request, CancellationToken cancellationToken)
    {
        var session = await Session(account, credential, cancellationToken);
        var service = Service(account);
        var http = clients.CreateClient(SocialHttp.ClientName);
        var recordKey = RecordKey(request.IdempotencyKey, request.CreatedUtc ?? _time.GetUtcNow());
        if (request.IsRetry)
        {
            // The earlier attempt may have created the record before failing; the fixed key finds it.
            using var existing = await http.GetAsync(new Uri(service, $"xrpc/com.atproto.repo.getRecord?repo={Uri.EscapeDataString(session.Did)}"
                + $"&collection=app.bsky.feed.post&rkey={recordKey}"), cancellationToken);
            if (existing.IsSuccessStatusCode)
            {
                var found = await SocialHttp.ReadJson(existing, Platform, cancellationToken);
                var foundUri = SocialHttp.Required(found, "uri", Platform);
                return new(foundUri, SocialHttp.Required(found, "cid", Platform), $"https://bsky.app/profile/{session.Handle}/post/{recordKey}");
            }
        }
        var record = new JsonObject
        {
            ["$type"] = "app.bsky.feed.post",
            ["text"] = request.Text,
            ["createdAt"] = _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["langs"] = new JsonArray("en")
        };
        if (LinkFacets(request.Text, request.LinkUrl) is { Count: > 0 } facets) record["facets"] = facets;
        if (request.Image is { Length: > 0 } image)
        {
            var (content, contentType) = SocialCardRenderer.Fit(image, request.ImageContentType ?? "image/png", MaxImageBytes);
            using var upload = new HttpRequestMessage(HttpMethod.Post, new Uri(service, "xrpc/com.atproto.repo.uploadBlob")) { Content = new ByteArrayContent(content) };
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            upload.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Jwt);
            using var uploaded = await http.SendAsync(upload, cancellationToken);
            var blob = (await SocialHttp.ReadJson(uploaded, Platform, cancellationToken))["blob"] ?? throw new SocialPlatformException("Bluesky did not return the uploaded image.");
            var entry = new JsonObject { ["alt"] = request.ImageAlt, ["image"] = blob.DeepClone() };
            if (request.ImageWidth > 0 && request.ImageHeight > 0) entry["aspectRatio"] = new JsonObject { ["width"] = request.ImageWidth, ["height"] = request.ImageHeight };
            record["embed"] = new JsonObject { ["$type"] = "app.bsky.embed.images", ["images"] = new JsonArray(entry) };
        }
        if (request.Reply is { } reply)
            record["reply"] = new JsonObject
            {
                ["root"] = new JsonObject { ["uri"] = reply.RootId, ["cid"] = reply.RootCid },
                ["parent"] = new JsonObject { ["uri"] = reply.ParentId, ["cid"] = reply.ParentCid }
            };
        using var create = new HttpRequestMessage(HttpMethod.Post, new Uri(service, "xrpc/com.atproto.repo.createRecord"))
        {
            Content = JsonContent.Create(new JsonObject { ["repo"] = session.Did, ["collection"] = "app.bsky.feed.post", ["rkey"] = recordKey, ["record"] = record })
        };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Jwt);
        using var created = await http.SendAsync(create, cancellationToken);
        var result = await SocialHttp.ReadJson(created, Platform, cancellationToken);
        var uri = SocialHttp.Required(result, "uri", Platform);
        return new(uri, SocialHttp.Required(result, "cid", Platform), $"https://bsky.app/profile/{session.Handle}/post/{uri[(uri.LastIndexOf('/') + 1)..]}");
    }

    private const string TidAlphabet = "234567abcdefghijklmnopqrstuvwxyz";

    /// <summary>
    /// A record key in Bluesky's TID format (microseconds since 1970 and a 10-bit clock id, in sortable base32), fixed for
    /// the local post so every attempt writes the same record: a second create fails instead of posting twice.
    /// </summary>
    public static string RecordKey(Guid postId, DateTimeOffset createdUtc)
    {
        var micros = (ulong)Math.Max(0, (createdUtc.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10) & ((1UL << 53) - 1);
        var bytes = postId.ToByteArray();
        var value = (micros << 10) | (ulong)((bytes[0] << 8 | bytes[1]) & 0x3FF);
        var chars = new char[13];
        for (var i = 12; i >= 0; i--) { chars[i] = TidAlphabet[(int)(value & 31)]; value >>= 5; }
        return new string(chars);
    }

    /// <summary>Bluesky only links text that a facet marks, by UTF-8 byte range.</summary>
    public static JsonArray LinkFacets(string text, string? link)
    {
        var facets = new JsonArray();
        if (string.IsNullOrEmpty(link)) return facets;
        var index = text.IndexOf(link, StringComparison.Ordinal);
        if (index < 0) return facets;
        var start = Encoding.UTF8.GetByteCount(text.AsSpan(0, index));
        facets.Add(new JsonObject
        {
            ["index"] = new JsonObject { ["byteStart"] = start, ["byteEnd"] = start + Encoding.UTF8.GetByteCount(link) },
            ["features"] = new JsonArray(new JsonObject { ["$type"] = "app.bsky.richtext.facet#link", ["uri"] = link })
        });
        return facets;
    }

    private static Uri Service(SocialAccount account) => SocialHttp.BaseUrl(string.IsNullOrWhiteSpace(account.Server) ? "https://bsky.social" : account.Server, SocialPlatforms.Bluesky);
    private static string SessionKey(SocialAccount account) => $"{account.Server}|{account.Handle}";

    private async Task<(string Jwt, string Did, string Handle, DateTimeOffset Expires)> Session(SocialAccount account, string credential, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(account.Handle)) throw new SocialPlatformException("Enter your Bluesky handle, such as name.bsky.social.");
        var key = SessionKey(account);
        if (_sessions.TryGetValue(key, out var cached) && cached.Expires > _time.GetUtcNow()) return cached;
        using var response = await clients.CreateClient(SocialHttp.ClientName).PostAsJsonAsync(new Uri(Service(account), "xrpc/com.atproto.server.createSession"),
            new { identifier = account.Handle.Trim().TrimStart('@'), password = credential }, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SocialPlatformException("Bluesky rejected the handle or app password. Create a new app password in Bluesky's Settings → Privacy and security → App passwords.");
        var json = await SocialHttp.ReadJson(response, Platform, cancellationToken);
        var session = (SocialHttp.Required(json, "accessJwt", Platform), SocialHttp.Required(json, "did", Platform), SocialHttp.Required(json, "handle", Platform),
            _time.GetUtcNow().AddMinutes(10));
        _sessions[key] = session;
        return session;
    }
}

/// <summary>Mastodon with an access token created in the server's Preferences → Development.</summary>
public sealed class MastodonClient(IHttpClientFactory clients, Func<TimeSpan, CancellationToken, Task>? delay = null) : ISocialPlatformClient
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public string Platform => SocialPlatforms.Mastodon;

    public async Task<SocialCredentialCheck> VerifyAsync(SocialAccount account, string credential, CancellationToken cancellationToken)
    {
        var server = SocialHttp.BaseUrl(account.Server, Platform);
        var http = clients.CreateClient(SocialHttp.ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server, "api/v1/accounts/verify_credentials"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new SocialPlatformException("Mastodon rejected the access token. Create one in Preferences → Development with the write:statuses and write:media scopes.");
        var me = await SocialHttp.ReadJson(response, Platform, cancellationToken);
        int? max = null;
        try
        {
            using var instance = await http.GetAsync(new Uri(server, "api/v2/instance"), cancellationToken);
            if (instance.IsSuccessStatusCode)
                max = (await SocialHttp.ReadJson(instance, Platform, cancellationToken))["configuration"]?["statuses"]?["max_characters"]?.GetValue<int>();
        }
        catch (Exception ex) when (ex is SocialPlatformException or InvalidOperationException or FormatException) { }
        return new("@" + SocialHttp.Required(me, "acct", Platform) + "@" + server.Host, SocialHttp.Required(me, "id", Platform), max, null);
    }

    public async Task<SocialPublishResult> PublishAsync(SocialAccount account, string credential, SocialPublishRequest request, CancellationToken cancellationToken)
    {
        var server = SocialHttp.BaseUrl(account.Server, Platform);
        var http = clients.CreateClient(SocialHttp.ClientName);
        var mediaIds = new JsonArray();
        if (request.Image is { Length: > 0 } image)
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(image);
            file.Headers.ContentType = new MediaTypeHeaderValue(request.ImageContentType ?? "image/png");
            form.Add(file, "file", request.ImageContentType == "image/jpeg" ? "card.jpg" : "card.png");
            form.Add(new StringContent(request.ImageAlt), "description");
            using var upload = new HttpRequestMessage(HttpMethod.Post, new Uri(server, "api/v2/media")) { Content = form };
            upload.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var uploaded = await http.SendAsync(upload, cancellationToken);
            var media = await SocialHttp.ReadJson(uploaded, Platform, cancellationToken);
            var id = SocialHttp.Required(media, "id", Platform);
            // 202 means the server is still processing the file; a status that names it before then is rejected.
            if (uploaded.StatusCode == HttpStatusCode.Accepted || media["url"] is null) await WaitForMedia(http, server, credential, id, cancellationToken);
            mediaIds.Add(id);
        }
        var status = new JsonObject { ["status"] = request.Text, ["visibility"] = request.Visibility, ["language"] = "en" };
        if (mediaIds.Count > 0) status["media_ids"] = mediaIds;
        if (request.Reply is { } reply) status["in_reply_to_id"] = reply.ParentId;
        using var post = new HttpRequestMessage(HttpMethod.Post, new Uri(server, "api/v1/statuses")) { Content = JsonContent.Create(status) };
        post.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        post.Headers.Add("Idempotency-Key", request.IdempotencyKey.ToString("N"));
        using var posted = await http.SendAsync(post, cancellationToken);
        var result = await SocialHttp.ReadJson(posted, Platform, cancellationToken);
        return new(SocialHttp.Required(result, "id", Platform), "", result["url"]?.GetValue<string>() ?? "");
    }

    private async Task WaitForMedia(HttpClient http, Uri server, string credential, string id, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            await _delay(TimeSpan.FromSeconds(1), cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server, $"api/v1/media/{Uri.EscapeDataString(id)}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK) return;
            if (response.StatusCode != HttpStatusCode.PartialContent) await SocialHttp.ReadJson(response, Platform, cancellationToken);
        }
        throw new SocialPlatformException("Mastodon is still processing the image. Try again in a minute.");
    }
}

/// <summary>
/// Threads through Meta's Threads API, with a long-lived access token for your own account. Threads downloads images
/// from a public URL, so image posts need the public journal to host the card.
/// </summary>
public sealed class ThreadsClient(IHttpClientFactory clients, TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? delay = null) : ISocialPlatformClient
{
    public static readonly Uri Graph = new("https://graph.threads.net/");
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public string Platform => SocialPlatforms.Threads;

    /// <summary>Checks the token and refreshes it when it is at least a day old, which extends it another 60 days.</summary>
    public async Task<SocialCredentialCheck> VerifyAsync(SocialAccount account, string credential, CancellationToken cancellationToken)
    {
        var http = clients.CreateClient(SocialHttp.ClientName);
        using var response = await http.GetAsync(new Uri(Graph, $"v1.0/me?fields=id,username&access_token={Uri.EscapeDataString(credential)}"), cancellationToken);
        var me = await SocialHttp.ReadJson(response, Platform, cancellationToken);
        string? refreshed = null;
        var expires = account.CredentialExpiresUtc;
        var now = _time.GetUtcNow();
        if (account.CredentialRefreshedUtc is not { } last || now - last > TimeSpan.FromDays(1))
        {
            try
            {
                using var refresh = await http.GetAsync(new Uri(Graph, $"refresh_access_token?grant_type=th_refresh_token&access_token={Uri.EscapeDataString(credential)}"), cancellationToken);
                if (refresh.IsSuccessStatusCode)
                {
                    var token = await SocialHttp.ReadJson(refresh, Platform, cancellationToken);
                    refreshed = token["access_token"]?.GetValue<string>();
                    if (token["expires_in"]?.GetValue<long>() is { } seconds) expires = now.AddSeconds(seconds);
                }
            }
            catch (Exception ex) when (ex is SocialPlatformException or InvalidOperationException or FormatException) { }
        }
        return new("@" + SocialHttp.Required(me, "username", Platform), SocialHttp.Required(me, "id", Platform), 500, expires, refreshed);
    }

    public async Task<SocialPublishResult> PublishAsync(SocialAccount account, string credential, SocialPublishRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(account.RemoteUserId)) throw new SocialPlatformException("Check the Threads connection in Settings → Social first.");
        var http = clients.CreateClient(SocialHttp.ClientName);
        var user = Uri.EscapeDataString(account.RemoteUserId);
        if (request.IsRetry && !string.IsNullOrEmpty(request.PendingRemoteId))
        {
            // An earlier attempt made a container. Publish it if it's ready, or find the post if it already went out.
            var earlier = await ContainerStatus(http, request.PendingRemoteId, credential, cancellationToken);
            if (earlier == "PUBLISHED") return await FindPublished(http, user, request.Text, credential, cancellationToken);
            if (earlier == "FINISHED") return await PublishContainer(http, user, request.PendingRemoteId, credential, cancellationToken);
        }
        var fields = new Dictionary<string, string>
        {
            ["media_type"] = request.PublicImageUrl is null ? "TEXT" : "IMAGE",
            ["text"] = request.Text,
            ["access_token"] = credential
        };
        if (request.PublicImageUrl is { } imageUrl)
        {
            fields["image_url"] = imageUrl;
            if (!string.IsNullOrWhiteSpace(request.ImageAlt)) fields["alt_text"] = request.ImageAlt;
        }
        else if (!string.IsNullOrEmpty(request.LinkUrl)) fields["link_attachment"] = request.LinkUrl;
        if (request.Reply is { } reply) fields["reply_to_id"] = reply.ParentId;
        using var container = await http.PostAsync(new Uri(Graph, $"v1.0/{user}/threads"), new FormUrlEncodedContent(fields), cancellationToken);
        var creation = SocialHttp.Required(await SocialHttp.ReadJson(container, Platform, cancellationToken), "id", Platform);
        request.OnPending?.Invoke(creation);
        await WaitForContainer(http, creation, credential, cancellationToken);
        return await PublishContainer(http, user, creation, credential, cancellationToken);
    }

    private async Task<SocialPublishResult> PublishContainer(HttpClient http, string user, string creation, string credential, CancellationToken cancellationToken)
    {
        using var publish = await http.PostAsync(new Uri(Graph, $"v1.0/{user}/threads_publish"),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["creation_id"] = creation, ["access_token"] = credential }), cancellationToken);
        var id = SocialHttp.Required(await SocialHttp.ReadJson(publish, Platform, cancellationToken), "id", Platform);
        // The post is live from here on: a failed permalink lookup must not turn it into a failure that invites a retry.
        var url = "";
        try
        {
            using var permalink = await http.GetAsync(new Uri(Graph, $"v1.0/{Uri.EscapeDataString(id)}?fields=permalink&access_token={Uri.EscapeDataString(credential)}"), cancellationToken);
            url = (await SocialHttp.ReadJson(permalink, Platform, cancellationToken))["permalink"]?.GetValue<string>() ?? "";
        }
        catch (Exception ex) when (ex is SocialPlatformException or InvalidOperationException or HttpRequestException or JsonException
            || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested) { }
        return new(id, "", url);
    }

    private async Task<string?> ContainerStatus(HttpClient http, string creation, string credential, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(Graph, $"v1.0/{Uri.EscapeDataString(creation)}?fields=status,error_message&access_token={Uri.EscapeDataString(credential)}"), cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        return (await SocialHttp.ReadJson(response, Platform, cancellationToken))["status"]?.GetValue<string>();
    }

    /// <summary>The account's recent post with exactly this text: what an attempt published before it lost the answer.</summary>
    private async Task<SocialPublishResult> FindPublished(HttpClient http, string user, string text, string credential, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(Graph, $"v1.0/{user}/threads?fields=id,text,permalink&limit=25&access_token={Uri.EscapeDataString(credential)}"), cancellationToken);
        var posts = (await SocialHttp.ReadJson(response, Platform, cancellationToken))["data"] as JsonArray ?? new JsonArray();
        var match = posts.OfType<JsonObject>().FirstOrDefault(post => post["text"]?.GetValue<string>() == text)
            ?? throw new SocialPlatformException("Threads says this post was already published, but it isn't among your recent posts. Check your profile before trying again.");
        return new(SocialHttp.Required(match, "id", Platform), "", match["permalink"]?.GetValue<string>() ?? "");
    }

    private async Task WaitForContainer(HttpClient http, string creation, string credential, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var response = await http.GetAsync(new Uri(Graph, $"v1.0/{Uri.EscapeDataString(creation)}?fields=status,error_message&access_token={Uri.EscapeDataString(credential)}"), cancellationToken);
            var state = await SocialHttp.ReadJson(response, Platform, cancellationToken);
            switch (state["status"]?.GetValue<string>())
            {
                case "FINISHED" or "PUBLISHED": return;
                case "ERROR" or "EXPIRED":
                    throw new SocialPlatformException($"Threads could not prepare the post: {state["error_message"]?.GetValue<string>() ?? "no details"}.");
            }
            await _delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        throw new SocialPlatformException("Threads is still preparing the post. Try again in a minute.");
    }
}

/// <summary>
/// Telegram through the Bot API: a bot made with @BotFather posts to a channel or group it administers. The bot token is
/// the credential; the account's handle names the chat (@channelname or a numeric id) and the check records its numeric id.
/// Messages are sent as plain text, so Telegram links the URLs itself and nothing needs escaping.
/// </summary>
public sealed class TelegramClient(IHttpClientFactory clients) : ISocialPlatformClient
{
    public static readonly Uri Api = new("https://api.telegram.org/");
    /// <summary>A named client of its own, registered without request logging: the Bot API puts the token in the URL path.</summary>
    public const string ClientName = "Telegram";
    /// <summary>The Bot API's upload limit for photos.</summary>
    public const int MaxImageBytes = 10_000_000;

    public string Platform => SocialPlatforms.Telegram;

    public async Task<SocialCredentialCheck> VerifyAsync(SocialAccount account, string credential, CancellationToken cancellationToken)
    {
        var target = ChatTarget(account.Handle);
        var http = clients.CreateClient(ClientName);
        var bot = await Call(http, credential, "getMe", new Dictionary<string, string>(), cancellationToken,
            "Telegram rejected the bot token. Copy it again from @BotFather.");
        var chat = await Call(http, credential, "getChat", new() { ["chat_id"] = target }, cancellationToken,
            $"The bot can't see {target}. Add the bot to the channel or group as an administrator, then try again.");
        var chatId = SocialHttp.Required(chat, "id", Platform);
        var botId = SocialHttp.Required(bot, "id", Platform);
        // getChat accepts the bot's own username, but a bot can't send messages to itself (Telegram answers 403).
        if (chatId == botId)
            throw new SocialPlatformException($"{target} is the bot itself. Enter the channel or group the bot posts to, such as @mychannel, or your numeric chat id.");
        var member = await Call(http, credential, "getChatMember", new() { ["chat_id"] = chatId, ["user_id"] = botId }, cancellationToken);
        var status = member["status"]?.GetValue<string>();
        if (status is "left" or "kicked")
            throw new SocialPlatformException("The bot isn't a member of that chat. Add it, then try again.");
        var canPostInChannel = status == "creator" || status == "administrator" && member["can_post_messages"]?.GetValue<bool>() != false;
        if (chat["type"]?.GetValue<string>() == "channel" && !canPostInChannel)
            throw new SocialPlatformException("The bot isn't allowed to post in that channel. Make it an administrator with permission to post messages.");
        var username = chat["username"]?.GetValue<string>();
        return new(username is { Length: > 0 } ? "@" + username : target, chatId, null, null);
    }

    public async Task<SocialPublishResult> PublishAsync(SocialAccount account, string credential, SocialPublishRequest request, CancellationToken cancellationToken)
    {
        var chatId = string.IsNullOrWhiteSpace(account.RemoteUserId) ? ChatTarget(account.Handle) : account.RemoteUserId;
        var http = clients.CreateClient(ClientName);
        string? reply = null;
        if (request.Reply is { } target)
        {
            if (!long.TryParse(target.ParentId, NumberStyles.None, CultureInfo.InvariantCulture, out var parentId))
                throw new SocialPlatformException("The post this replies to has no Telegram message id. Share it without adding it to the day's thread.");
            reply = JsonSerializer.Serialize(new { message_id = parentId, allow_sending_without_reply = true });
        }
        JsonNode message;
        if (request.Image is { Length: > 0 } image)
        {
            var (content, contentType) = SocialCardRenderer.Fit(image, request.ImageContentType ?? "image/png", MaxImageBytes);
            using var form = new MultipartFormDataContent
            {
                { new StringContent(chatId), "chat_id" },
                { new StringContent(request.Text), "caption" }
            };
            if (reply is not null) form.Add(new StringContent(reply), "reply_parameters");
            var file = new ByteArrayContent(content);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            form.Add(file, "photo", contentType == "image/jpeg" ? "card.jpg" : "card.png");
            message = await Send(http, credential, "sendPhoto", form, cancellationToken);
        }
        else
        {
            var fields = new Dictionary<string, string> { ["chat_id"] = chatId, ["text"] = request.Text };
            if (reply is not null) fields["reply_parameters"] = reply;
            if (string.IsNullOrEmpty(request.LinkUrl)) fields["link_preview_options"] = """{"is_disabled":true}""";
            message = await Send(http, credential, "sendMessage", new FormUrlEncodedContent(fields), cancellationToken);
        }
        var id = SocialHttp.Required(message, "message_id", Platform);
        return new(id, "", MessageUrl(message["chat"], id));
    }

    /// <summary>The public link to a message: t.me/name/id for a public chat, t.me/c/id/id for a private supergroup or channel.</summary>
    public static string MessageUrl(JsonNode? chat, string messageId)
    {
        if (chat?["username"]?.GetValue<string>() is { Length: > 0 } username) return $"https://t.me/{username}/{messageId}";
        var id = chat?["id"]?.GetValue<long>().ToString(CultureInfo.InvariantCulture) ?? "";
        return id.StartsWith("-100", StringComparison.Ordinal) ? $"https://t.me/c/{id[4..]}/{messageId}" : "";
    }

    /// <summary>The chat as the Bot API takes it: a numeric id, or @name (also accepted as a t.me link or a bare name).</summary>
    public static string ChatTarget(string handle)
    {
        var value = handle.Trim();
        foreach (var prefix in new[] { "https://t.me/", "http://t.me/", "t.me/", "https://telegram.me/", "telegram.me/" })
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) value = value[prefix.Length..].Trim('/');
        if (value.Length == 0) throw new SocialPlatformException("Enter the Telegram channel or group the bot posts to, such as @mychannel or its numeric chat id.");
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) return value;
        value = value.TrimStart('@');
        if (value.Length < 4 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new SocialPlatformException("That doesn't look like a Telegram channel. Use @channelname, or the numeric chat id for a private chat.");
        return "@" + value;
    }

    private Task<JsonNode> Call(HttpClient http, string token, string method, Dictionary<string, string> fields, CancellationToken cancellationToken, string? rejected = null) =>
        Send(http, token, method, new FormUrlEncodedContent(fields), cancellationToken, rejected);

    private async Task<JsonNode> Send(HttpClient http, string token, string method, HttpContent content, CancellationToken cancellationToken, string? rejected = null)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Any(c => char.IsWhiteSpace(c) || c == '/'))
            throw new SocialPlatformException("That isn't a Telegram bot token. Copy it from @BotFather; it looks like 123456:ABC-DEF….");
        // Not new Uri(Api, relative): "bot123:ABC/…" would parse as a URI with the scheme "bot123".
        using var response = await http.PostAsync(new Uri($"{Api.AbsoluteUri}bot{token}/{method}"), content, cancellationToken);
        if (rejected is not null && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
            throw new SocialPlatformException(rejected);
        var json = await SocialHttp.ReadJson(response, Platform, cancellationToken);
        if (json["ok"]?.GetValue<bool>() != true || json["result"] is not { } result)
            throw new SocialPlatformException($"Telegram rejected the request: {json["description"]?.GetValue<string>() ?? "no details"}");
        return result;
    }
}

/// <summary>Web addresses that open each platform's composer with the text filled in, for posting by hand.</summary>
public static class SocialIntents
{
    /// <param name="replyToUrl">X only: the post to reply to. Other platforms' composers can't be opened as a reply.</param>
    public static string? Compose(SocialAccount account, string text, string? replyToUrl = null)
    {
        var encoded = Uri.EscapeDataString(text);
        switch (account.Platform)
        {
            case SocialPlatforms.X:
                var reply = XStatusId(replyToUrl) is { } id ? $"&in_reply_to={id}" : "";
                return $"https://x.com/intent/post?text={encoded}{reply}";
            case SocialPlatforms.Bluesky:
                return $"https://bsky.app/intent/compose?text={encoded}";
            case SocialPlatforms.Threads:
                return $"https://www.threads.com/intent/post?text={encoded}";
            case SocialPlatforms.Telegram:
                // Telegram's share page puts "url" first in the message; the whole post goes there so its order is kept.
                return $"https://t.me/share/url?url={encoded}";
            case SocialPlatforms.Mastodon:
                if (string.IsNullOrWhiteSpace(account.Server)) return null;
                try { return $"{SocialHttp.BaseUrl(account.Server, SocialPlatforms.Mastodon)}share?text={encoded}"; }
                catch (SocialPlatformException) { return null; }
            default:
                return null;
        }
    }

    /// <summary>The numeric post id in an x.com or twitter.com status link.</summary>
    public static string? XStatusId(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.TrimStart('w', '.') is not ("x.com" or "twitter.com" or "mobile.twitter.com" or "mobile.x.com")) return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var index = Array.IndexOf(segments, "status");
        return index >= 0 && index + 1 < segments.Length && segments[index + 1].All(char.IsAsciiDigit) ? segments[index + 1] : null;
    }

    /// <summary>Checks that a pasted link is a post on that platform, so a stray URL isn't recorded.</summary>
    public static bool LooksLikePost(SocialAccount account, string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https") return false;
        var host = uri.Host.ToLowerInvariant();
        return account.Platform switch
        {
            SocialPlatforms.X => XStatusId(url) is not null,
            SocialPlatforms.Bluesky => host == "bsky.app" && uri.AbsolutePath.Contains("/post/", StringComparison.Ordinal),
            SocialPlatforms.Threads => host is "threads.net" or "www.threads.net" or "threads.com" or "www.threads.com",
            SocialPlatforms.Mastodon => uri.AbsolutePath.Length > 1,
            SocialPlatforms.Telegram => host is "t.me" or "telegram.me" && uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } parts
                && parts[^1].All(char.IsAsciiDigit),
            _ => false
        };
    }
}
