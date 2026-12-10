using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.PublicJournal;
using TradeFoundry.Publishing;
using TradeFoundry.Services;
using TradeFoundry.Services.Ai;
using TradeFoundry.Services.Social;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class SocialSharingTests
{
    // ------------------------------------------------------------ public site

    [Fact]
    public void SchemaSevenTradesCarryStableUniquePermalinkIds()
    {
        var journal = new Journal { Id = Guid.NewGuid(), TimeZone = "UTC", Currency = "USD", StartingEquity = 1000 };
        var trades = new[] { Trade(journal.Id, 50, new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero), "key-a"), Trade(journal.Id, -20, new(2026, 7, 1, 14, 0, 0, TimeSpan.Zero), "key-b") };
        var first = Snapshot(journal, trades);
        var second = Snapshot(journal, trades);
        Assert.Equal(7, first.SchemaVersion);
        var ids = first.Days.SelectMany(d => d.Trades).Select(t => t.Id).ToArray();
        Assert.All(ids, id => Assert.True(PublicationValidation.IsTradeId(id)));
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(ids, second.Days.SelectMany(d => d.Trades).Select(t => t.Id));
        Assert.Equal(PublicationExportService.PublicTradeId(journal.Id, trades[0]), ids.Single(id => id == PublicationExportService.PublicTradeId(journal.Id, trades[0])));
        Assert.DoesNotContain("key-a", JsonSerializer.Serialize(first, PublicationJson.Options));

        var day = first.Days[0];
        Assert.Throws<InvalidOperationException>(() => PublicationValidation.Validate(first with { Days = [day with { Trades = [day.Trades[0] with { Id = null }, day.Trades[1]] }] }));
        Assert.Throws<InvalidOperationException>(() => PublicationValidation.Validate(first with { Days = [day with { Trades = [day.Trades[0], day.Trades[1] with { Id = day.Trades[0].Id }] }] }));
        Assert.Throws<InvalidOperationException>(() => PublicationValidation.Validate(first with { SchemaVersion = 6 }));
        PublicationValidation.Validate(first with { SchemaVersion = 6, Days = [day with { Trades = day.Trades.Select(t => t with { Id = null }).ToList() }] });
    }

    [Fact]
    public async Task PublicSiteServesTradePermalinksAndSharedImages()
    {
        await using var host = await PublicHost.Start();
        using var visitor = new HttpClient { BaseAddress = host.Client.BaseAddress };
        var journal = new Journal { Id = Guid.NewGuid(), TimeZone = "UTC", Currency = "USD", StartingEquity = 1000 };
        var snapshot = Snapshot(journal, [Trade(journal.Id, 50, new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero), "key-a")]);
        var tradeId = snapshot.Days[0].Trades[0].Id!;
        var image = Png();

        // Images are only accepted for a published journal.
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync($"/api/v1/share-media/{Guid.NewGuid():N}",
            new ShareMediaUpload("image/png", image, tradeId), PublicationJson.Options)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsJsonAsync("/api/v1/publication", new PublicationUpload(0, snapshot), PublicationJson.Options)).StatusCode);

        var page = await visitor.GetStringAsync($"/trade/{tradeId}");
        Assert.Contains($"/trade/{tradeId}\">", page);
        Assert.Contains($"id=\"trade-{tradeId}\" open", page);
        Assert.Contains("is-focused", page);
        Assert.Contains("name=\"twitter:card\" content=\"summary\"", page);
        Assert.Contains("Link to this trade", await visitor.GetStringAsync("/"));
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/trade/0000000000000000")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/trade/NOT-AN-ID")).StatusCode);

        var mediaId = Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.Unauthorized, (await visitor.PutAsJsonAsync($"/api/v1/share-media/{mediaId}", new ShareMediaUpload("image/png", image), PublicationJson.Options)).StatusCode);
        var stored = await host.Client.PutAsJsonAsync($"/api/v1/share-media/{mediaId}", new ShareMediaUpload("image/png", image, tradeId, Alt: "Chart"), PublicationJson.Options);
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        var result = await stored.Content.ReadFromJsonAsync<ShareMediaResult>(PublicationJson.Options);
        Assert.EndsWith($"/media/{mediaId}.png", result!.Url);
        Assert.Equal(image, await visitor.GetByteArrayAsync($"/media/{mediaId}.png"));
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/media/{mediaId}.jpg")).StatusCode);
        // Retrying the same upload is safe; reusing the id for other bytes is not.
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PutAsJsonAsync($"/api/v1/share-media/{mediaId}", new ShareMediaUpload("image/png", image, tradeId, Alt: "Chart"), PublicationJson.Options)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PutAsJsonAsync($"/api/v1/share-media/{mediaId}", new ShareMediaUpload("image/png", OtherPng(), tradeId), PublicationJson.Options)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PutAsJsonAsync($"/api/v1/share-media/{Guid.NewGuid():N}", new ShareMediaUpload("image/gif", image), PublicationJson.Options)).StatusCode);

        page = await visitor.GetStringAsync($"/trade/{tradeId}");
        Assert.Contains($"property=\"og:image\" content=\"{host.Client.BaseAddress}media/{mediaId}.png\"", page);
        Assert.Contains("summary_large_image", page);

        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/v1/publication")
        { Content = JsonContent.Create(new PublicationDelete(1, journal.Id), options: PublicationJson.Options) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/media/{mediaId}.png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/trade/{tradeId}")).StatusCode);
    }

    [Fact]
    public async Task SharingLinksPublishedTradesAndHostsTheirImage()
    {
        await using var host = await PublicHost.Start();
        using var data = new LocalData();
        ImportTwoTrades(data);
        var workflow = Workflow(data);
        await workflow.SaveSettings(data.Journal.Id, new(host.Client.BaseAddress!.AbsoluteUri, "Public"), host.Token, default);
        var sharing = Sharing(data, workflow, new FakeClient(SocialPlatforms.Bluesky));
        var key = data.Database.GetAllTrades(data.Journal.Id).OrderBy(t => t.EntryUtc).First().ReviewKey;
        var subject = new ShareSubject(data.Journal.Id, default, key);

        var draft = sharing.Draft(subject);
        Assert.Equal(ShareLinkState.NotPublished, draft.LinkState);
        Assert.Equal($"{host.Client.BaseAddress}trade/{draft.PublicTradeId}", draft.PendingLinkUrl);

        // Publishing first makes the link real.
        var outcomes = await sharing.ShareAsync(new ShareRequest(subject, SocialUnits.Points, draft.Header, "Waited for the pullback.", "none",
            [new SharePlatformChoice(SocialPlatforms.X, true, false)], PublishFirst: true), default);
        var post = Assert.Single(outcomes).Post;
        Assert.Equal(SocialPostStatuses.Pending, post.Status);
        Assert.Equal($"{host.Client.BaseAddress}trade/{draft.PublicTradeId}", post.LinkUrl);
        Assert.Contains(Uri.EscapeDataString(post.LinkUrl!), outcomes[0].ComposeUrl);
        Assert.Equal(ShareLinkState.Ready, sharing.Draft(subject).LinkState);
        Assert.Equal(HttpStatusCode.OK, (await new HttpClient().GetAsync(post.LinkUrl)).StatusCode);
    }

    [Fact]
    public async Task PublishFirstSendsNothingWhenTheFilterLeavesTheTradeOut()
    {
        await using var host = await PublicHost.Start();
        using var data = new LocalData();
        ImportTwoTrades(data);
        var workflow = Workflow(data);
        await workflow.SaveSettings(data.Journal.Id, new(host.Client.BaseAddress!.AbsoluteUri, "Public"), host.Token, default);
        var sharing = Sharing(data, workflow);
        var longTrade = data.Database.GetAllTrades(data.Journal.Id).Single(t => t.Direction == "Long");
        var subject = new ShareSubject(data.Journal.Id, default, longTrade.ReviewKey);
        var shortsOnly = new JournalFilterScope(new JournalFilter { Side = "short" }, "UTC", null, null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sharing.ShareAsync(new ShareRequest(subject, SocialUnits.Points, "Header", "", "none",
            [new SharePlatformChoice(SocialPlatforms.X, true, false)], PublishFirst: true, PublishFilter: shortsOnly), default));
        Assert.Contains("Nothing was published", error.Message);
        var status = await host.Client.GetFromJsonAsync<PublicationStatus>("api/v1/publication", PublicationJson.Options);
        Assert.Null(status!.SnapshotId);
        Assert.Empty(data.Database.GetSocialPostsForTrade(data.Journal.Id, longTrade.ReviewKey));
    }

    [Fact]
    public async Task ANewPreviewDoesNotHideLinksToTheLiveSnapshot()
    {
        await using var host = await PublicHost.Start();
        using var data = new LocalData();
        ImportTwoTrades(data);
        var workflow = Workflow(data);
        await workflow.SaveSettings(data.Journal.Id, new(host.Client.BaseAddress!.AbsoluteUri, "Public"), host.Token, default);
        var sharing = Sharing(data, workflow);
        var longTrade = data.Database.GetAllTrades(data.Journal.Id).Single(t => t.Direction == "Long");
        var subject = new ShareSubject(data.Journal.Id, default, longTrade.ReviewKey);

        await workflow.PublishNow(data.Journal.Id, null, default);
        Assert.Equal(ShareLinkState.Ready, sharing.Draft(subject).LinkState);

        // A preview that leaves the trade out replaces the draft but not the live site.
        await workflow.Preview(data.Journal.Id, new JournalFilterScope(new JournalFilter { Side = "short" }, "UTC", null, null), default);
        Assert.Equal(ShareLinkState.Ready, sharing.Draft(subject).LinkState);
        Assert.Equal(ShareLinkState.Ready, sharing.Draft(new ShareSubject(data.Journal.Id, new(2026, 9, 10), null)).LinkState);
    }

    [Fact]
    public async Task WebpScreenshotsAreSharedAsPng()
    {
        using var data = new LocalData();
        ImportTwoTrades(data);
        var mastodon = new FakeClient(SocialPlatforms.Mastodon);
        var sharing = Sharing(data, Workflow(data), mastodon);
        await sharing.SaveAccountAsync(SocialPlatforms.Mastodon, true, "", "https://mastodon.example", "token", false, SocialLinkPolicies.Never, default);
        var trade = data.Database.GetAllTrades(data.Journal.Id).First();
        using var source = new ImageMagick.MagickImage(ImageMagick.MagickColors.Blue, 40, 30);
        var webp = source.ToByteArray(ImageMagick.MagickFormat.WebP);
        var attachment = await new TradeReviewService(data.Database).SaveAttachmentAsync(data.Journal.Id, trade.ReviewKey, new MemoryStream(webp), "shot.webp", "image/webp", webp.Length, null);
        Assert.Equal("image/webp", attachment.ContentType);

        var subject = new ShareSubject(data.Journal.Id, default, trade.ReviewKey);
        var outcome = Assert.Single(await sharing.ShareAsync(new ShareRequest(subject, SocialUnits.Points, "Header", "", $"attachment:{attachment.Id:D}",
            [new SharePlatformChoice(SocialPlatforms.Mastodon, false, false)]), default));
        Assert.True(outcome.Post.IsLive);
        Assert.Equal("image/png", mastodon.Requests.Single().ImageContentType);
        using var sent = new ImageMagick.MagickImage(mastodon.Requests.Single().Image!);
        Assert.Equal(ImageMagick.MagickFormat.Png, sent.Format);
    }

    // ------------------------------------------------------------ text

    [Fact]
    public void ComposedTextFitsEachPlatformAndKeepsHeaderAndLink()
    {
        const string header = "Long MES · in 09:42 → out 09:58 ET · +1.8R";
        const string link = "https://trades.example.com/trade/0123456789abcdef";
        var commentary = string.Join(' ', Enumerable.Repeat("patience paid off", 40));
        var x = SocialShareService.ComposeText(SocialPlatforms.X, 280, header, commentary, link);
        Assert.StartsWith(header, x);
        Assert.EndsWith(link, x);
        Assert.Contains("…", x);
        Assert.True(SocialShareService.Count(SocialPlatforms.X, x) <= 280);
        var bluesky = SocialShareService.ComposeText(SocialPlatforms.Bluesky, 300, header, commentary, link);
        Assert.True(SocialShareService.Count(SocialPlatforms.Bluesky, bluesky) <= 300);
        // Links count as 23 on X and Mastodon, so more commentary fits there than on Bluesky.
        Assert.True(x.Length > bluesky.Length - 30);
        Assert.Equal($"{header}\n\nShort note\n\n{link}", SocialShareService.ComposeText(SocialPlatforms.Mastodon, 500, header, " Short note ", link));
        Assert.Equal(header, SocialShareService.ComposeText(SocialPlatforms.Threads, 500, header, "", null));
        Assert.Equal(2, SocialShareService.Count(SocialPlatforms.X, "🙂"));
        Assert.Equal(1, SocialShareService.Count(SocialPlatforms.Bluesky, "🙂"));
        Assert.Equal(23, SocialShareService.Count(SocialPlatforms.Mastodon, link));
    }

    [Fact]
    public void BlueskyLinkFacetsUseUtf8ByteOffsets()
    {
        const string link = "https://trades.example.com/trade/abc";
        var text = $"Win 🙂 é\n\n{link}";
        var facet = BlueskyClient.LinkFacets(text, link).Single()!;
        var start = facet["index"]!["byteStart"]!.GetValue<int>();
        var end = facet["index"]!["byteEnd"]!.GetValue<int>();
        Assert.Equal(link, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)[start..end]));
        Assert.Equal(link, facet["features"]![0]!["uri"]!.GetValue<string>());
        Assert.Empty(BlueskyClient.LinkFacets(text, null));
    }

    [Fact]
    public void ComposeLinksOpenEachPlatformsComposer()
    {
        Assert.Equal("https://x.com/intent/post?text=Hi%20there&in_reply_to=12345",
            SocialIntents.Compose(SocialAccount.Empty(SocialPlatforms.X), "Hi there", "https://x.com/me/status/12345?s=20"));
        Assert.StartsWith("https://bsky.app/intent/compose?text=", SocialIntents.Compose(SocialAccount.Empty(SocialPlatforms.Bluesky), "Hi"));
        Assert.StartsWith("https://www.threads.com/intent/post?text=", SocialIntents.Compose(SocialAccount.Empty(SocialPlatforms.Threads), "Hi"));
        Assert.Null(SocialIntents.Compose(SocialAccount.Empty(SocialPlatforms.Mastodon), "Hi"));
        Assert.Equal("https://mastodon.social/share?text=Hi", SocialIntents.Compose(SocialAccount.Empty(SocialPlatforms.Mastodon) with { Server = "mastodon.social" }, "Hi"));
        Assert.Null(SocialIntents.XStatusId("https://example.com/me/status/1"));
        Assert.True(SocialIntents.LooksLikePost(SocialAccount.Empty(SocialPlatforms.Bluesky), "https://bsky.app/profile/me.bsky.social/post/3abc"));
        Assert.False(SocialIntents.LooksLikePost(SocialAccount.Empty(SocialPlatforms.X), "https://x.com/me"));
        Assert.Equal("https://t.me/share/url?url=Hi%20there%0A%0Ahttps%3A%2F%2Fsite%2Fx", SocialIntents.Compose(SocialAccount.Empty(SocialPlatforms.Telegram), "Hi there\n\nhttps://site/x"));
        Assert.True(SocialIntents.LooksLikePost(SocialAccount.Empty(SocialPlatforms.Telegram), "https://t.me/mychannel/42"));
        Assert.True(SocialIntents.LooksLikePost(SocialAccount.Empty(SocialPlatforms.Telegram), "https://t.me/c/1234567890/42"));
        Assert.False(SocialIntents.LooksLikePost(SocialAccount.Empty(SocialPlatforms.Telegram), "https://t.me/mychannel"));
    }

    [Fact]
    public async Task TelegramChecksTheBotAndChannelThenPostsPhotosAndReplies()
    {
        var canPost = true;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/botgood:token/getMe" => Json(HttpStatusCode.OK, """{"ok":true,"result":{"id":99,"is_bot":true,"username":"tf_bot"}}"""),
            "/botgood:token/getChat" => Json(HttpStatusCode.OK, """{"ok":true,"result":{"id":-1001234567890,"type":"channel","title":"My trades","username":"mytrades"}}"""),
            "/botgood:token/getChatMember" => Json(HttpStatusCode.OK, $$$"""{"ok":true,"result":{"status":"administrator","can_post_messages":{{{(canPost ? "true" : "false")}}}}}"""),
            "/botgood:token/sendPhoto" => Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":7,"chat":{"id":-1001234567890,"type":"channel","username":"mytrades"}}}"""),
            "/botgood:token/sendMessage" => Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":8,"chat":{"id":-1001234567890,"type":"channel"}}}"""),
            _ => Json(HttpStatusCode.Unauthorized, """{"ok":false,"error_code":401,"description":"Unauthorized"}""")
        });
        var client = new TelegramClient(new Factory(handler));
        var account = SocialAccount.Empty(SocialPlatforms.Telegram) with { Handle = "https://t.me/mytrades" };

        var check = await client.VerifyAsync(account, "good:token", default);
        Assert.Equal("@mytrades", check.Handle);
        Assert.Equal("-1001234567890", check.RemoteUserId);
        Assert.Contains("chat_id=%40mytrades", handler.Requests.Single(r => r.Path.EndsWith("/getChat", StringComparison.Ordinal)).Body);
        canPost = false;
        await Assert.ThrowsAsync<SocialPlatformException>(() => client.VerifyAsync(account, "good:token", default));
        var rejected = await Assert.ThrowsAsync<SocialPlatformException>(() => client.VerifyAsync(account, "bad:token", default));
        Assert.Contains("BotFather", rejected.Message);
        await Assert.ThrowsAsync<SocialPlatformException>(() => client.VerifyAsync(account, "has/slash", default));

        account = account with { RemoteUserId = check.RemoteUserId };
        var photo = await client.PublishAsync(account, "good:token",
            new SocialPublishRequest("Recap\n\nhttps://site/x", "https://site/x", Png(), "image/png", "A chart", null, null, "public", Guid.NewGuid()), default);
        Assert.Equal("7", photo.RemoteId);
        Assert.Equal("https://t.me/mytrades/7", photo.Url);
        var sent = handler.Requests.Single(r => r.Path.EndsWith("/sendPhoto", StringComparison.Ordinal)).Body!;
        Assert.Contains("-1001234567890", sent);
        Assert.Contains("Recap", sent);
        Assert.DoesNotContain("reply_parameters", sent);

        var reply = await client.PublishAsync(account, "good:token",
            new SocialPublishRequest("Trade 1", null, null, null, "", null, new("7", "", "7", ""), "public", Guid.NewGuid()), default);
        Assert.Equal("https://t.me/c/1234567890/8", reply.Url);
        var text = handler.Requests.Single(r => r.Path.EndsWith("/sendMessage", StringComparison.Ordinal)).Body!;
        Assert.Contains("reply_parameters=%7B%22message_id%22%3A7", text);
        Assert.Contains("link_preview_options", text);
        // The token is only ever in the path, never sent as a field.
        Assert.All(handler.Requests, r => Assert.DoesNotContain("good:token", r.Body ?? ""));

        Assert.Equal("-100123", TelegramClient.ChatTarget(" -100123 "));
        Assert.Equal("@my_channel", TelegramClient.ChatTarget("my_channel"));
        Assert.Throws<SocialPlatformException>(() => TelegramClient.ChatTarget("bad channel!"));
        Assert.Equal(17, SocialShareService.Count(SocialPlatforms.Telegram, "Hi 👋 https://a.b"));
        Assert.Equal(1024, SocialAccount.Empty(SocialPlatforms.Telegram).EffectiveMaxCharacters);
        Assert.False(SocialAccount.Empty(SocialPlatforms.Telegram).Enabled);
    }

    [Fact]
    public async Task TelegramRejectsTheBotItselfAsTheChat()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/botgood:token/getMe" => Json(HttpStatusCode.OK, """{"ok":true,"result":{"id":99,"is_bot":true,"username":"tf_bot"}}"""),
            "/botgood:token/getChat" => Json(HttpStatusCode.OK, """{"ok":true,"result":{"id":99,"type":"private","username":"tf_bot"}}"""),
            _ => Json(HttpStatusCode.Unauthorized, """{"ok":false,"error_code":401,"description":"Unauthorized"}""")
        });
        var client = new TelegramClient(new Factory(handler));
        var account = SocialAccount.Empty(SocialPlatforms.Telegram) with { Handle = "@tf_bot" };

        var rejected = await Assert.ThrowsAsync<SocialPlatformException>(() => client.VerifyAsync(account, "good:token", default));
        Assert.Contains("the bot itself", rejected.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("/getChatMember", StringComparison.Ordinal));
    }

    [Fact]
    public void SocialTablesFromBeforeTelegramAreRebuiltWithTheirRows()
    {
        using var directory = new TestDirectory();
        var options = Options.Create(new StorageOptions { DataDirectory = directory.Path, DatabaseFileName = "journal.db" });
        var database = new TradeFoundryDb(options);
        database.CreateOwner("Owner", "test-hash");
        var journal = database.CreateJournal("J", "live", "", "UTC", "USD", "flat_to_flat");
        using (var connection = new SqliteConnection($"Data Source={System.IO.Path.Combine(directory.Path, "journal.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // The version 9 tables, with the old platform CHECKs, holding one account and one post.
            command.CommandText = """
                DROP TABLE social_accounts; DROP TABLE social_posts;
                CREATE TABLE social_accounts (platform TEXT PRIMARY KEY CHECK(platform IN ('x','bluesky','mastodon','threads')), enabled INTEGER NOT NULL DEFAULT 0 CHECK(enabled IN (0,1)),
                    handle TEXT NOT NULL DEFAULT '', server TEXT NOT NULL DEFAULT '', protected_credential TEXT NOT NULL DEFAULT '', credential_expires_utc TEXT NULL,
                    credential_refreshed_utc TEXT NULL, remote_user_id TEXT NOT NULL DEFAULT '', max_characters INTEGER NULL, link_policy TEXT NOT NULL DEFAULT '', updated_utc TEXT NOT NULL);
                CREATE TABLE social_posts (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE,
                    platform TEXT NOT NULL CHECK(platform IN ('','x','bluesky','mastodon','threads')), kind TEXT NOT NULL CHECK(kind IN ('trade','day')), review_key TEXT NULL,
                    trading_date TEXT NOT NULL, method TEXT NOT NULL CHECK(method IN ('api','manual','none')),
                    status TEXT NOT NULL CHECK(status IN ('pending','posting','posted','failed','skipped','removed')), text TEXT NOT NULL DEFAULT '', link_url TEXT NULL,
                    image_content_type TEXT NULL, image BLOB NULL, image_alt TEXT NOT NULL DEFAULT '', units TEXT NOT NULL DEFAULT 'currency', values_json TEXT NOT NULL DEFAULT '{}',
                    thread_root_id TEXT NULL, parent_id TEXT NULL, remote_id TEXT NOT NULL DEFAULT '', remote_cid TEXT NOT NULL DEFAULT '', remote_url TEXT NOT NULL DEFAULT '',
                    error TEXT NOT NULL DEFAULT '', created_utc TEXT NOT NULL, posted_utc TEXT NULL, CHECK((kind = 'trade') = (review_key IS NOT NULL)));
                INSERT INTO social_accounts (platform, enabled, handle, updated_utc) VALUES ('bluesky', 1, 'me.bsky.social', '2026-12-01T00:00:00+00:00');
                PRAGMA user_version = 9;
                """;
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO social_posts (id, journal_id, platform, kind, trading_date, method, status, text, created_utc) VALUES ($id, $journal, 'x', 'day', '2026-12-01', 'manual', 'posted', 'Old post', '2026-12-01T00:00:00+00:00')";
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("$journal", journal.Id.ToString());
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var upgraded = new TradeFoundryDb(options);
        Assert.Equal("me.bsky.social", upgraded.GetSocialAccount(SocialPlatforms.Bluesky).Handle);
        Assert.Equal("Old post", Assert.Single(upgraded.GetSocialPostsForDay(journal.Id, new DateOnly(2026, 12, 1))).Text);
        upgraded.SaveSocialAccount(SocialAccount.Empty(SocialPlatforms.Telegram) with { Enabled = true, Handle = "@mytrades" });
        Assert.True(upgraded.GetSocialAccount(SocialPlatforms.Telegram).Enabled);
        upgraded.AddSocialPost(new SocialPost { JournalId = journal.Id, Platform = SocialPlatforms.Telegram, Kind = SocialPostKinds.Day, TradingDate = new DateOnly(2026, 12, 1), Text = "New" });
        Assert.Equal(2, upgraded.GetSocialPostsForDay(journal.Id, new DateOnly(2026, 12, 1)).Count);
        SqliteConnection.ClearAllPools();
    }

    // ------------------------------------------------------------ records

    [Fact]
    public void PostsAreAppendOnlyOnceLive()
    {
        using var data = new LocalData();
        var post = data.Database.AddSocialPost(new SocialPost
        {
            JournalId = data.Journal.Id, Platform = SocialPlatforms.Mastodon, Kind = SocialPostKinds.Day, TradingDate = new(2026, 9, 10),
            Method = SocialPostMethods.Api, Status = SocialPostStatuses.Posting, Text = "Recap", Values = new() { NetPnl = 12.5m, TradeCount = 2 }
        }, Png());
        Assert.Equal(10, TradeFoundryDb.SchemaVersion);
        Assert.NotNull(data.Database.CompleteSocialPost(data.Journal.Id, post.Id, SocialPostStatuses.Posted, "109", "", "https://mastodon.social/@me/109", postedUtc: DateTimeOffset.UtcNow));
        Assert.Null(data.Database.CompleteSocialPost(data.Journal.Id, post.Id, SocialPostStatuses.Failed, error: "late"));
        Assert.False(data.Database.DiscardSocialPost(data.Journal.Id, post.Id));
        var stored = data.Database.GetSocialPost(data.Journal.Id, post.Id)!;
        Assert.True(stored.IsLive);
        Assert.Equal(12.5m, stored.Values.NetPnl);
        Assert.Equal(Png(), data.Database.GetSocialPostImage(data.Journal.Id, post.Id)!.Value.Content);
        Assert.NotNull(data.Database.CompleteSocialPost(data.Journal.Id, post.Id, SocialPostStatuses.Removed));
        Assert.Throws<InvalidOperationException>(() => data.Database.AddSocialPost(new SocialPost { JournalId = data.Journal.Id, Platform = "myspace", Kind = SocialPostKinds.Day }));
        Assert.Throws<InvalidOperationException>(() => data.Database.AddSocialPost(new SocialPost { JournalId = data.Journal.Id, Platform = SocialPlatforms.X, Kind = SocialPostKinds.Trade }));
    }

    [Fact]
    public void BackupsDropSocialCredentials()
    {
        using var data = new LocalData();
        data.Database.SaveSocialAccount(SocialAccount.Empty(SocialPlatforms.Bluesky) with { Enabled = true, Handle = "me.bsky.social", ProtectedCredential = "secret-token" });
        var copy = Path.Combine(data.Directory.Path, "copy.db");
        SqliteConnection.ClearAllPools();
        using (var source = new SqliteConnection($"Data Source={data.Database.DatabasePath}"))
        using (var target = new SqliteConnection($"Data Source={copy}"))
        {
            source.Open();
            target.Open();
            source.BackupDatabase(target);
        }
        TradeFoundry.Services.Backup.SqliteSnapshot.Prepare(copy);
        SqliteConnection.ClearAllPools();
        using var check = new SqliteConnection($"Data Source={copy}");
        check.Open();
        using var command = check.CreateCommand();
        command.CommandText = "SELECT protected_credential, handle FROM social_accounts";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("", reader.GetString(0));
        Assert.Equal("me.bsky.social", reader.GetString(1));
    }

    // ------------------------------------------------------------ sharing

    [Fact]
    public async Task DayThreadsChainRepliesAndManualPostsWaitForConfirmation()
    {
        using var data = new LocalData();
        ImportTwoTrades(data);
        var bluesky = new FakeClient(SocialPlatforms.Bluesky);
        var sharing = Sharing(data, Workflow(data), bluesky);
        await sharing.SaveAccountAsync(SocialPlatforms.Bluesky, true, "me.bsky.social", "", "app-password", false, SocialLinkPolicies.Always, default);
        await sharing.SaveAccountAsync(SocialPlatforms.X, true, "@me", "", null, false, SocialLinkPolicies.Summary, default);
        Assert.True(data.Database.GetSocialAccount(SocialPlatforms.Bluesky).UsesApi);
        Assert.NotEqual("app-password", data.Database.GetSocialAccount(SocialPlatforms.Bluesky).ProtectedCredential);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sharing.SaveAccountAsync(SocialPlatforms.X, true, "@me", "", "token", false, SocialLinkPolicies.Summary, default));

        var date = new DateOnly(2026, 9, 10);
        var day = new ShareSubject(data.Journal.Id, date, null);
        var draft = sharing.Draft(day, SocialUnits.Currency);
        Assert.Equal(2, draft.DayTrades.Count);
        Assert.Contains("2 trades · 1W/1L", draft.Header);
        Assert.NotNull(sharing.RenderCard(draft));

        var keys = draft.DayTrades.Select(t => t.ReviewKey).ToArray();
        var outcomes = await sharing.ShareDayThreadAsync(new ShareRequest(day, SocialUnits.Currency, draft.Header, "Two trades, one rule broken.", "chart",
            [new SharePlatformChoice(SocialPlatforms.Bluesky, false, true), new SharePlatformChoice(SocialPlatforms.X, true, true)]), keys, default);
        Assert.Equal(3, outcomes.Count);
        Assert.All(outcomes, outcome => Assert.True(outcome.Post.IsLive));
        Assert.Null(bluesky.Requests[0].Reply);
        Assert.NotNull(bluesky.Requests[0].Image);
        Assert.Equal(new SocialReplyTarget("remote-1", "cid-1", "remote-1", "cid-1"), bluesky.Requests[1].Reply);
        Assert.Equal(new SocialReplyTarget("remote-1", "cid-1", "remote-2", "cid-2"), bluesky.Requests[2].Reply);
        Assert.Equal(outcomes[0].Post.Id, outcomes[2].Post.ThreadRootId);

        // X is posted by hand: it waits, and replies to the day's X thread once a post there is confirmed.
        var manual = await sharing.ShareAsync(new ShareRequest(day, SocialUnits.Currency, draft.Header, "", "chart", [new SharePlatformChoice(SocialPlatforms.X, false, true)]), default);
        var pending = Assert.Single(manual).Post;
        Assert.Equal(SocialPostStatuses.Pending, pending.Status);
        Assert.DoesNotContain("in_reply_to", manual[0].ComposeUrl);
        Assert.Throws<InvalidOperationException>(() => sharing.ConfirmManual(data.Journal.Id, pending.Id, "https://example.com/not-x"));
        sharing.ConfirmManual(data.Journal.Id, pending.Id, "https://x.com/me/status/777");
        var trade = new ShareSubject(data.Journal.Id, default, keys[0]);
        var reply = await sharing.ShareAsync(new ShareRequest(trade, SocialUnits.Points, sharing.Draft(trade, SocialUnits.Points).Header, "", "none",
            [new SharePlatformChoice(SocialPlatforms.X, false, true)]), default);
        Assert.Contains("in_reply_to=777", reply[0].ComposeUrl);
        Assert.Contains("pts", reply[0].Post.Text);

        // Skipping takes a trade out of the queue; undoing a skip removes the entry.
        var skip = sharing.Skip(data.Journal.Id, keys[1]);
        Assert.Equal(SocialPostStatuses.Skipped, skip.Status);
        Assert.True(data.Database.DiscardSocialPost(data.Journal.Id, skip.Id));
    }

    [Fact]
    public async Task JournalSummaryFitsThePlatformAfterTheFirstLineAndLink()
    {
        using var data = new LocalData();
        ImportTwoTrades(data);
        var sharing = Sharing(data, Workflow(data));
        var date = new DateOnly(2026, 9, 10);
        var header = sharing.Draft(new ShareSubject(data.Journal.Id, date, null), SocialUnits.Currency).Header;
        var provider = new ScriptedProvider();
        var summaries = new SocialSummaryService(data.Database, new TradeReviewService(data.Database), sharing, provider, Options.Create(new AiOptions { Enabled = true }));

        // No journal entry: nothing to summarize, and nothing is sent.
        await Assert.ThrowsAsync<InvalidOperationException>(() => summaries.SummarizeDayAsync(data.Journal.Id, date, SocialPlatforms.Bluesky, header, false, null, default));
        Assert.Empty(provider.Requests);

        data.Database.SaveDailyJournal(data.Journal.Id, date, "Waited for the open drive. Took the pullback long, then chased a breakout short and gave half back.", 0);
        var budget = SocialSummaryService.Budget(SocialPlatforms.Bluesky, 300, header, null);
        Assert.Equal(300 - header.Length - 2, budget);

        // Too long the first time: asked again with the count; the second answer fits.
        provider.Replies.Enqueue(new string('a', budget + 20));
        provider.Replies.Enqueue("Patience paid on the first trade. Chasing the second cost me.");
        var summary = await summaries.SummarizeDayAsync(data.Journal.Id, date, SocialPlatforms.Bluesky, header, false, null, default);
        Assert.Equal("Patience paid on the first trade. Chasing the second cost me.", summary.Text);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("open drive", string.Join(" ", provider.Requests[0].Messages.SelectMany(m => m.Content).OfType<AiTextContent>().Select(c => c.Text)));
        Assert.Contains($"at most {budget} characters", provider.Requests[0].Instructions);
        Assert.Equal(3, provider.Requests[1].Messages.Count);
        Assert.Single(provider.Requests[0].Messages);

        // Still too long after the retry: whole sentences are kept.
        var sentence = new string('b', budget / 2) + ".";
        provider.Replies.Enqueue($"{sentence} {sentence} {sentence}");
        provider.Replies.Enqueue($"{sentence} {sentence} {sentence}");
        var fitted = await summaries.SummarizeDayAsync(data.Journal.Id, date, SocialPlatforms.Bluesky, header, false, null, default);
        Assert.Equal(sentence, fitted.Text);
        Assert.True(fitted.Length <= fitted.Budget);

        // AI turned off: refused.
        var off = new SocialSummaryService(data.Database, new TradeReviewService(data.Database), sharing, provider, Options.Create(new AiOptions { Enabled = false }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => off.SummarizeDayAsync(data.Journal.Id, date, SocialPlatforms.Bluesky, header, false, null, default));
    }

    [Fact]
    public async Task PlatformCommentaryReplacesTheSharedCommentaryOnThatPlatformOnly()
    {
        using var data = new LocalData();
        ImportTwoTrades(data);
        var bluesky = new FakeClient(SocialPlatforms.Bluesky);
        var mastodon = new FakeClient(SocialPlatforms.Mastodon);
        var sharing = Sharing(data, Workflow(data), bluesky, mastodon);
        await sharing.SaveAccountAsync(SocialPlatforms.Bluesky, true, "me.bsky.social", "", "app-password", false, SocialLinkPolicies.Always, default);
        await sharing.SaveAccountAsync(SocialPlatforms.Mastodon, true, "@me", "https://mastodon.example", "token", false, SocialLinkPolicies.Always, default);
        var day = new ShareSubject(data.Journal.Id, new DateOnly(2026, 9, 10), null);
        var draft = sharing.Draft(day, SocialUnits.Currency);
        var keys = draft.DayTrades.Select(t => t.ReviewKey).ToArray();

        var outcomes = await sharing.ShareDayThreadAsync(new ShareRequest(day, SocialUnits.Currency, draft.Header, "Shared words.", "none",
            [new SharePlatformChoice(SocialPlatforms.Bluesky, false, true, "Short Bluesky summary."), new SharePlatformChoice(SocialPlatforms.Mastodon, false, true)]), keys, default);
        Assert.Equal(6, outcomes.Count);
        Assert.Contains("Short Bluesky summary.", bluesky.Requests[0].Text);
        Assert.DoesNotContain("Shared words.", bluesky.Requests[0].Text);
        Assert.Contains("Shared words.", mastodon.Requests[0].Text);
        // The trade replies keep their own text.
        Assert.All(bluesky.Requests.Skip(1), request => Assert.DoesNotContain("Short Bluesky summary.", request.Text));
    }

    [Fact]
    public async Task FailedPostsAreKeptAndCanBeRetried()
    {
        using var data = new LocalData();
        ImportTwoTrades(data);
        var mastodon = new FakeClient(SocialPlatforms.Mastodon) { FailNext = true };
        var sharing = Sharing(data, Workflow(data), mastodon);
        await sharing.SaveAccountAsync(SocialPlatforms.Mastodon, true, "", "https://mastodon.example", "token", false, SocialLinkPolicies.Always, default);
        var day = new ShareSubject(data.Journal.Id, new(2026, 9, 10), null);
        var draft = sharing.Draft(day);
        var failed = Assert.Single(await sharing.ShareAsync(new ShareRequest(day, draft.Units, draft.Header, "", "chart",
            [new SharePlatformChoice(SocialPlatforms.Mastodon, true, true)]), default));
        Assert.Equal(SocialPostStatuses.Failed, failed.Post.Status);
        Assert.Equal("Mastodon is down", failed.Error);
        var retried = await sharing.RetryAsync(data.Journal.Id, failed.Post.Id, default);
        Assert.True(retried.Post.IsLive);
        Assert.Equal(failed.Post.Id, mastodon.Requests.Last().IdempotencyKey);
        Assert.Equal("public", mastodon.Requests.Last().Visibility);
        Assert.NotNull(mastodon.Requests.Last().Image);
    }

    [Fact]
    public async Task RetriesAreClaimedOnceAndLeaveInFlightPostsAlone()
    {
        using var data = new LocalData();
        ImportTwoTrades(data);
        var mastodon = new FakeClient(SocialPlatforms.Mastodon) { FailNext = true };
        var sharing = Sharing(data, Workflow(data), mastodon);
        await sharing.SaveAccountAsync(SocialPlatforms.Mastodon, true, "", "https://mastodon.example", "token", false, SocialLinkPolicies.Never, default);
        var day = new ShareSubject(data.Journal.Id, new(2026, 9, 10), null);
        var failed = Assert.Single(await sharing.ShareAsync(new ShareRequest(day, SocialUnits.Currency, "Recap", "", "none",
            [new SharePlatformChoice(SocialPlatforms.Mastodon, false, false)]), default)).Post;

        // Two clicks: only the first claims the post.
        Assert.True(data.Database.ClaimSocialPost(data.Journal.Id, failed.Id, SocialPostStatuses.Failed));
        Assert.False(data.Database.ClaimSocialPost(data.Journal.Id, failed.Id, SocialPostStatuses.Failed));

        // A post that is still being sent can't be retried until it's clearly interrupted.
        var sending = data.Database.GetSocialPost(data.Journal.Id, failed.Id)!;
        Assert.Equal(SocialPostStatuses.Posting, sending.Status);
        Assert.False(sharing.CanRetry(sending));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sharing.RetryAsync(data.Journal.Id, failed.Id, default));
        Assert.Contains("still being sent", error.Message);
        Assert.Single(mastodon.Requests);
        Assert.True(sharing.CanRetry(sending with { CreatedUtc = DateTimeOffset.UtcNow - SocialShareService.InterruptedAfter - TimeSpan.FromMinutes(1) }));
    }

    // ------------------------------------------------------------ platform clients

    [Fact]
    public async Task MastodonWaitsForMediaAndPostsIdempotently()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v2/media" => Json(HttpStatusCode.Accepted, """{"id":"m1","url":null}"""),
            "/api/v1/media/m1" => Json(HttpStatusCode.OK, """{"id":"m1","url":"https://files/m1.png"}"""),
            "/api/v1/statuses" => Json(HttpStatusCode.OK, """{"id":"s1","url":"https://mastodon.example/@me/s1"}"""),
            _ => Json(HttpStatusCode.NotFound, """{"error":"nope"}""")
        });
        var client = new MastodonClient(new Factory(handler), (_, _) => Task.CompletedTask);
        var key = Guid.NewGuid();
        var result = await client.PublishAsync(SocialAccount.Empty(SocialPlatforms.Mastodon) with { Server = "https://mastodon.example" }, "token",
            new SocialPublishRequest("Hello", null, Png(), "image/png", "A chart", null, new("root", "", "parent", ""), "unlisted", key), default);
        Assert.Equal("https://mastodon.example/@me/s1", result.Url);
        var status = handler.Requests.Single(r => r.Path == "/api/v1/statuses");
        Assert.Equal(key.ToString("N"), status.Headers["Idempotency-Key"]);
        var body = JsonNode.Parse(status.Body!)!;
        Assert.Equal("parent", body["in_reply_to_id"]!.GetValue<string>());
        Assert.Equal("unlisted", body["visibility"]!.GetValue<string>());
        Assert.Equal("m1", body["media_ids"]![0]!.GetValue<string>());
        Assert.Contains("A chart", handler.Requests.Single(r => r.Path == "/api/v2/media").Body);
    }

    [Fact]
    public async Task ThreadsPostsAContainerOnceItIsReady()
    {
        var polls = 0;
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1.0/42/threads" => Json(HttpStatusCode.OK, """{"id":"c1"}"""),
            "/v1.0/c1" => Json(HttpStatusCode.OK, ++polls < 2 ? """{"status":"IN_PROGRESS"}""" : """{"status":"FINISHED"}"""),
            "/v1.0/42/threads_publish" => Json(HttpStatusCode.OK, """{"id":"p1"}"""),
            "/v1.0/p1" => Json(HttpStatusCode.OK, """{"permalink":"https://www.threads.com/@me/post/abc"}"""),
            _ => Json(HttpStatusCode.BadRequest, """{"error":{"message":"bad"}}""")
        });
        var client = new ThreadsClient(new Factory(handler), delay: (_, _) => Task.CompletedTask);
        var result = await client.PublishAsync(SocialAccount.Empty(SocialPlatforms.Threads) with { RemoteUserId = "42" }, "token",
            new SocialPublishRequest("Hello", "https://site/trade/x", Png(), "image/png", "A chart", "https://site/media/a.png", new("r", "", "parent", ""), "public", Guid.NewGuid()), default);
        Assert.Equal("p1", result.RemoteId);
        Assert.Equal("https://www.threads.com/@me/post/abc", result.Url);
        var container = handler.Requests.First(r => r.Path == "/v1.0/42/threads").Body!;
        Assert.Contains("media_type=IMAGE", container);
        Assert.Contains("image_url=https%3A%2F%2Fsite%2Fmedia%2Fa.png", container);
        Assert.Contains("reply_to_id=parent", container);
        Assert.DoesNotContain("link_attachment", container);
        Assert.Equal(2, polls);

        var failing = new ThreadsClient(new Factory(new RecordingHandler(_ => Json(HttpStatusCode.BadRequest, """{"error":{"message":"Invalid token"}}"""))));
        var error = await Assert.ThrowsAsync<SocialPlatformException>(() => failing.PublishAsync(SocialAccount.Empty(SocialPlatforms.Threads) with { RemoteUserId = "42" }, "t",
            new SocialPublishRequest("Hi", null, null, null, "", null, null, "public", Guid.NewGuid()), default));
        Assert.Contains("Invalid token", error.Message);
    }

    [Fact]
    public async Task BlueskyPostsWithImageLinkAndReply()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/xrpc/com.atproto.server.createSession" => Json(HttpStatusCode.OK, """{"accessJwt":"jwt","did":"did:plc:me","handle":"me.bsky.social"}"""),
            "/xrpc/com.atproto.repo.uploadBlob" => Json(HttpStatusCode.OK, """{"blob":{"$type":"blob","ref":{"$link":"bafy"},"mimeType":"image/png","size":10}}"""),
            "/xrpc/com.atproto.repo.createRecord" => Json(HttpStatusCode.OK, """{"uri":"at://did:plc:me/app.bsky.feed.post/3kxyz","cid":"bafycid"}"""),
            _ => Json(HttpStatusCode.NotFound, """{"error":"NotFound","message":"nope"}""")
        });
        var client = new BlueskyClient(new Factory(handler));
        var account = SocialAccount.Empty(SocialPlatforms.Bluesky) with { Handle = "me.bsky.social" };
        const string link = "https://site/trade/abc";
        var result = await client.PublishAsync(account, "app-password", new SocialPublishRequest($"Win\n\n{link}", link, Png(), "image/png", "A chart", null,
            new("at://root", "rootcid", "at://parent", "parentcid"), "public", Guid.NewGuid(), 1280, 720), default);
        Assert.Equal("https://bsky.app/profile/me.bsky.social/post/3kxyz", result.Url);
        Assert.Equal("bafycid", result.RemoteCid);
        var record = JsonNode.Parse(handler.Requests.Single(r => r.Path == "/xrpc/com.atproto.repo.createRecord").Body!)!["record"]!;
        Assert.Equal("app.bsky.embed.images", record["embed"]!["$type"]!.GetValue<string>());
        Assert.Equal("bafy", record["embed"]!["images"]![0]!["image"]!["ref"]!["$link"]!.GetValue<string>());
        Assert.Equal("at://parent", record["reply"]!["parent"]!["uri"]!.GetValue<string>());
        Assert.Equal(link, record["facets"]![0]!["features"]![0]!["uri"]!.GetValue<string>());
        Assert.Equal("Bearer jwt", handler.Requests.Single(r => r.Path == "/xrpc/com.atproto.repo.createRecord").Headers["Authorization"]);
        Assert.Matches("^[234567a-z]{13}$", JsonNode.Parse(handler.Requests.Single(r => r.Path == "/xrpc/com.atproto.repo.createRecord").Body!)!["rkey"]!.GetValue<string>());
        Assert.DoesNotContain(handler.Requests, r => r.Path == "/xrpc/com.atproto.repo.getRecord");
    }

    [Fact]
    public async Task ThreadsRetriesFinishOrFindTheEarlierPost()
    {
        // The permalink lookup failing after publish still reports the post as live.
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1.0/42/threads" => Json(HttpStatusCode.OK, """{"id":"c1"}"""),
            "/v1.0/c1" => Json(HttpStatusCode.OK, """{"status":"FINISHED"}"""),
            "/v1.0/42/threads_publish" => Json(HttpStatusCode.OK, """{"id":"p1"}"""),
            "/v1.0/p1" => throw new HttpRequestException("connection reset"),
            _ => Json(HttpStatusCode.BadRequest, """{"error":{"message":"bad"}}""")
        });
        var account = SocialAccount.Empty(SocialPlatforms.Threads) with { RemoteUserId = "42" };
        string? noted = null;
        var result = await new ThreadsClient(new Factory(handler), delay: (_, _) => Task.CompletedTask).PublishAsync(account, "token",
            new SocialPublishRequest("Hello", null, null, null, "", null, null, "public", Guid.NewGuid(), OnPending: id => noted = id), default);
        Assert.Equal("p1", result.RemoteId);
        Assert.Equal("c1", noted);

        // A retry with a ready container publishes it instead of making another.
        var ready = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1.0/c1" => Json(HttpStatusCode.OK, """{"status":"FINISHED"}"""),
            "/v1.0/42/threads_publish" => Json(HttpStatusCode.OK, """{"id":"p2"}"""),
            "/v1.0/p2" => Json(HttpStatusCode.OK, """{"permalink":"https://www.threads.com/@me/post/p2"}"""),
            _ => Json(HttpStatusCode.BadRequest, """{"error":{"message":"bad"}}""")
        });
        var resumed = await new ThreadsClient(new Factory(ready)).PublishAsync(account, "token",
            new SocialPublishRequest("Hello", null, null, null, "", null, null, "public", Guid.NewGuid(), IsRetry: true, PendingRemoteId: "c1"), default);
        Assert.Equal("p2", resumed.RemoteId);
        Assert.DoesNotContain(ready.Requests, r => r.Path == "/v1.0/42/threads");

        // A retry whose container already went out finds the post by its text.
        var published = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1.0/c1" => Json(HttpStatusCode.OK, """{"status":"PUBLISHED"}"""),
            "/v1.0/42/threads" when request.Method == HttpMethod.Get => Json(HttpStatusCode.OK,
                """{"data":[{"id":"other","text":"Different"},{"id":"p3","text":"Hello","permalink":"https://www.threads.com/@me/post/p3"}]}"""),
            _ => Json(HttpStatusCode.BadRequest, """{"error":{"message":"bad"}}""")
        });
        var found = await new ThreadsClient(new Factory(published)).PublishAsync(account, "token",
            new SocialPublishRequest("Hello", null, null, null, "", null, null, "public", Guid.NewGuid(), IsRetry: true, PendingRemoteId: "c1"), default);
        Assert.Equal("p3", found.RemoteId);
        Assert.DoesNotContain(published.Requests, r => r.Path.EndsWith("threads_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BlueskyUsesOneRecordKeyPerPostAndFindsItOnRetry()
    {
        var postId = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);
        var key = BlueskyClient.RecordKey(postId, created);
        Assert.Matches("^[234567abcdefghij][234567a-z]{12}$", key);
        Assert.Equal(key, BlueskyClient.RecordKey(postId, created));
        Assert.NotEqual(key, BlueskyClient.RecordKey(Guid.NewGuid(), created.AddMilliseconds(1)));

        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/xrpc/com.atproto.server.createSession" => Json(HttpStatusCode.OK, """{"accessJwt":"jwt","did":"did:plc:me","handle":"me.bsky.social"}"""),
            "/xrpc/com.atproto.repo.getRecord" => Json(HttpStatusCode.OK, $$"""{"uri":"at://did:plc:me/app.bsky.feed.post/{{key}}","cid":"bafyfound"}"""),
            _ => Json(HttpStatusCode.BadRequest, """{"error":"InvalidRequest","message":"should not post"}""")
        });
        var account = SocialAccount.Empty(SocialPlatforms.Bluesky) with { Handle = "me.bsky.social" };
        var result = await new BlueskyClient(new Factory(handler)).PublishAsync(account, "app-password",
            new SocialPublishRequest("Win", null, Png(), "image/png", "", null, null, "public", postId, CreatedUtc: created, IsRetry: true), default);
        Assert.Equal("bafyfound", result.RemoteCid);
        Assert.EndsWith($"/post/{key}", result.Url);
        Assert.DoesNotContain(handler.Requests, r => r.Path is "/xrpc/com.atproto.repo.createRecord" or "/xrpc/com.atproto.repo.uploadBlob");
    }

    // ------------------------------------------------------------ helpers

    private static void ImportTwoTrades(LocalData data)
    {
        var csv = string.Join('\n', "Activity Type,DateTime,Symbol,Account,BuySell,Quantity,Fill Price,Order Action Source",
            "Fills,2026-09-10 12:00:00,MESZ26,ACC,Buy,1,5000,SRC",
            "Fills,2026-09-10 12:10:00,MESZ26,ACC,Sell,1,5002,SRC",
            "Fills,2026-09-10 13:00:00,MESZ26,ACC,Sell,1,5000,SRC",
            "Fills,2026-09-10 13:15:00,MESZ26,ACC,Buy,1,5001,SRC");
        new ImportService(data.Database).ImportText(data.Journal.Id, "fixture.csv", csv, "sierra", "flat_to_flat", "source");
    }

    private static PublicationWorkflow Workflow(LocalData data) =>
        new(data.Database, new PublicationExportService(data.Database, new(data.Database)), new EphemeralDataProtectionProvider(), new Factory(new HttpClientHandler()));

    private static SocialShareService Sharing(LocalData data, PublicationWorkflow workflow, params ISocialPlatformClient[] clients) =>
        new(data.Database, new TradeReviewService(data.Database), workflow, new EphemeralDataProtectionProvider(), clients);

    private static PublicationSnapshot Snapshot(Journal journal, IEnumerable<Trade> trades) =>
        PublicationExportService.BuildSnapshot(journal, trades, new() { CurrentBalance = 1050 }, new Dictionary<DateOnly, List<PublicationNode>>(), [],
            new(Title: "Public journal"), new(2026, 7, 2, 12, 0, 0, TimeSpan.Zero));

    private static Trade Trade(Guid journalId, decimal pnl, DateTimeOffset exit, string reviewKey) => new()
    {
        Id = Guid.NewGuid(), JournalId = journalId, Symbol = "MES", Direction = "Long", Quantity = 1, ClosedQuantity = 1, EntryPrice = 5000m, ExitPrice = 5002m,
        EntryUtc = exit.AddMinutes(-20), ExitUtc = exit, Status = "closed", NetPnl = pnl, GrossPnl = pnl + 5, Fees = 5, ReviewKey = reviewKey
    };

    private static readonly byte[] PngBytes = Encode(ImageMagick.MagickColors.Transparent);
    private static readonly byte[] OtherPngBytes = Encode(ImageMagick.MagickColors.Red);
    private static byte[] Encode(ImageMagick.MagickColor color)
    {
        using var image = new ImageMagick.MagickImage(color, 2, 2);
        return image.ToByteArray(ImageMagick.MagickFormat.Png);
    }
    private static byte[] Png() => PngBytes.ToArray();
    private static byte[] OtherPng() => OtherPngBytes.ToArray();

    private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body) =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    private sealed class FakeClient(string platform) : ISocialPlatformClient
    {
        public List<SocialPublishRequest> Requests { get; } = [];
        public bool FailNext { get; set; }
        public string Platform => platform;

        public Task<SocialCredentialCheck> VerifyAsync(SocialAccount account, string credential, CancellationToken cancellationToken) =>
            Task.FromResult(new SocialCredentialCheck("@me", "user-1", 500, null));

        public Task<SocialPublishResult> PublishAsync(SocialAccount account, string credential, SocialPublishRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (FailNext)
            {
                FailNext = false;
                throw new SocialPlatformException($"{SocialPlatforms.Label(platform)} is down");
            }
            return Task.FromResult(new SocialPublishResult($"remote-{Requests.Count}", $"cid-{Requests.Count}", $"https://example.social/p/{Requests.Count}"));
        }
    }

    private sealed class ScriptedProvider : IAiReviewProvider
    {
        public Queue<string> Replies { get; } = new();
        public List<AiRequest> Requests { get; } = [];
        public string Id => "scripted";
        public string DisplayName => "Scripted";
        public AiConnectionStatus GetStatus() => new() { Connected = true, CanRun = true, Model = "m" };
        public Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel("m", "M", false, ["low", "high"], "low", 1000, null)]);
        public Task<AiResult> StreamAsync(AiRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var text = new JsonObject { ["summary"] = Replies.Dequeue() }.ToJsonString();
            return Task.FromResult(new AiResult(text, request.Model, new AiUsage(null, null, null), TimeSpan.Zero));
        }
        public void SavePreferences(string? model, string? reasoningEffort, string? imageDetail) { }
        public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record RecordedRequest(string Path, string? Body, Dictionary<string, string> Headers);

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(request.RequestUri!.AbsolutePath, body, request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value))));
            return await respond(request);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(Environment.GetEnvironmentVariable("TRADEFOUNDRY_VERIFY_ROOT") ?? System.IO.Path.GetTempPath(), "social-test-" + Guid.NewGuid().ToString("N"));
        public TestDirectory() => System.IO.Directory.CreateDirectory(Path);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (System.IO.Directory.Exists(Path)) System.IO.Directory.Delete(Path, true);
        }
    }

    private sealed class LocalData : IDisposable
    {
        public TestDirectory Directory { get; } = new();
        public TradeFoundryDb Database { get; }
        public Journal Journal { get; }
        public LocalData()
        {
            Database = new(Options.Create(new StorageOptions { DataDirectory = Directory.Path }));
            Database.CreateOwner("Owner", "test-hash");
            Journal = Database.CreateJournal("Private name", "live", "", "UTC", "USD", "flat_to_flat");
        }
        public void Dispose() => Directory.Dispose();
    }

    private sealed class PublicHost : IAsyncDisposable
    {
        private readonly TestDirectory _directory = new();
        private Microsoft.AspNetCore.Builder.WebApplication _app = null!;
        public string Token { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        public HttpClient Client { get; private set; } = null!;
        public static async Task<PublicHost> Start()
        {
            var host = new PublicHost();
            host._app = PublicJournalApplication.Build(["--urls", "http://127.0.0.1:0", "--Publishing:Token", host.Token,
                "--Storage:DataDirectory", host._directory.Path, "--Logging:LogLevel:Default", "Warning"]);
            await host._app.StartAsync();
            var address = host._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            host.Client = new HttpClient { BaseAddress = new(address.TrimEnd('/') + "/") };
            host.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.Token);
            return host;
        }
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            _directory.Dispose();
        }
    }
}
