using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradeFoundry.Core;

namespace TradeFoundry.Data;

public sealed partial class TradeFoundryDb
{
    private const string SocialOptionsKey = "social.options";
    private static readonly JsonSerializerOptions SocialJson = new(JsonSerializerDefaults.Web);

    private const string EmptyJson = "{}";
    private const string SocialPlatformList = "'x','bluesky','mastodon','threads','telegram'";

    private static string SocialAccountsTable(string name) => $"""
        CREATE TABLE IF NOT EXISTS {name} (
            platform TEXT PRIMARY KEY CHECK(platform IN ({SocialPlatformList})),
            enabled INTEGER NOT NULL DEFAULT 0 CHECK(enabled IN (0,1)),
            handle TEXT NOT NULL DEFAULT '',
            server TEXT NOT NULL DEFAULT '',
            protected_credential TEXT NOT NULL DEFAULT '',
            credential_expires_utc TEXT NULL,
            credential_refreshed_utc TEXT NULL,
            remote_user_id TEXT NOT NULL DEFAULT '',
            max_characters INTEGER NULL,
            link_policy TEXT NOT NULL DEFAULT '',
            updated_utc TEXT NOT NULL);
        """;

    private static string SocialPostsTable(string name) => $"""
        CREATE TABLE IF NOT EXISTS {name} (
            id TEXT PRIMARY KEY,
            journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE,
            platform TEXT NOT NULL CHECK(platform IN ('',{SocialPlatformList})),
            kind TEXT NOT NULL CHECK(kind IN ('trade','day')),
            review_key TEXT NULL,
            trading_date TEXT NOT NULL,
            method TEXT NOT NULL CHECK(method IN ('api','manual','none')),
            status TEXT NOT NULL CHECK(status IN ('pending','posting','posted','failed','skipped','removed')),
            text TEXT NOT NULL DEFAULT '',
            link_url TEXT NULL,
            image_content_type TEXT NULL,
            image BLOB NULL,
            image_alt TEXT NOT NULL DEFAULT '',
            units TEXT NOT NULL DEFAULT 'currency',
            values_json TEXT NOT NULL DEFAULT '{EmptyJson}',
            thread_root_id TEXT NULL,
            parent_id TEXT NULL,
            remote_id TEXT NOT NULL DEFAULT '',
            remote_cid TEXT NOT NULL DEFAULT '',
            remote_url TEXT NOT NULL DEFAULT '',
            error TEXT NOT NULL DEFAULT '',
            created_utc TEXT NOT NULL,
            posted_utc TEXT NULL,
            CHECK((kind = 'trade') = (review_key IS NOT NULL)));
        """;

    private const string SocialIndexes = """
        CREATE INDEX IF NOT EXISTS ix_social_posts_day ON social_posts(journal_id, trading_date, created_utc);
        CREATE INDEX IF NOT EXISTS ix_social_posts_trade ON social_posts(journal_id, review_key);
        """;

    private static void InitializeSocial(SqliteConnection connection)
    {
        using (var command = connection.CreateCommand())
        {
            command.CommandText = SocialAccountsTable("social_accounts") + SocialPostsTable("social_posts") + SocialIndexes;
            command.ExecuteNonQuery();
        }
        AllowNewSocialPlatforms(connection);
    }

    /// <summary>
    /// Social tables from before Telegram carry a platform CHECK without it. SQLite can't alter a CHECK in place, so the
    /// tables are rebuilt with every row kept. Nothing references them, so foreign keys stay on.
    /// </summary>
    private static void AllowNewSocialPlatforms(SqliteConnection connection)
    {
        string? accounts;
        string? posts;
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'social_accounts'";
            accounts = query.ExecuteScalar() as string;
            query.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'social_posts'";
            posts = query.ExecuteScalar() as string;
        }
        var rebuildAccounts = accounts is not null && !accounts.Contains("'telegram'", StringComparison.Ordinal);
        var rebuildPosts = posts is not null && !posts.Contains("'telegram'", StringComparison.Ordinal);
        if (!rebuildAccounts && !rebuildPosts) return;

        using var transaction = connection.BeginTransaction();
        void Execute(string text)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = text;
            command.ExecuteNonQuery();
        }
        if (rebuildAccounts)
        {
            Execute(SocialAccountsTable("social_accounts_rebuild"));
            Execute("INSERT INTO social_accounts_rebuild SELECT platform, enabled, handle, server, protected_credential, credential_expires_utc, credential_refreshed_utc, remote_user_id, max_characters, link_policy, updated_utc FROM social_accounts");
            Execute("DROP TABLE social_accounts");
            Execute("ALTER TABLE social_accounts_rebuild RENAME TO social_accounts");
        }
        if (rebuildPosts)
        {
            const string columns = "id, journal_id, platform, kind, review_key, trading_date, method, status, text, link_url, image_content_type, image, image_alt, units, values_json, thread_root_id, parent_id, remote_id, remote_cid, remote_url, error, created_utc, posted_utc";
            Execute(SocialPostsTable("social_posts_rebuild"));
            Execute($"INSERT INTO social_posts_rebuild ({columns}) SELECT {columns} FROM social_posts");
            Execute("DROP TABLE social_posts");
            Execute("ALTER TABLE social_posts_rebuild RENAME TO social_posts");
            Execute(SocialIndexes);
        }
        transaction.Commit();
    }

    public SocialOptions GetSocialOptions()
    {
        var json = GetAppSetting(SocialOptionsKey);
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<SocialOptions>(json, SocialJson) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public void SaveSocialOptions(SocialOptions options) => SetAppSetting(SocialOptionsKey, JsonSerializer.Serialize(options, SocialJson));

    /// <summary>Every platform, configured or not, in display order.</summary>
    public IReadOnlyList<SocialAccount> GetSocialAccounts()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT platform, enabled, handle, server, protected_credential, credential_expires_utc, credential_refreshed_utc,
                   remote_user_id, max_characters, link_policy, updated_utc FROM social_accounts
            """;
        using var reader = command.ExecuteReader();
        var stored = new Dictionary<string, SocialAccount>(StringComparer.Ordinal);
        while (reader.Read())
        {
            stored[reader.GetString(0)] = new SocialAccount(reader.GetString(0), reader.GetInt64(1) == 1, reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.IsDBNull(5) ? null : ParseDate(reader.GetString(5)), reader.IsDBNull(6) ? null : ParseDate(reader.GetString(6)),
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt32(8), reader.GetString(9), ParseDate(reader.GetString(10)));
        }
        return SocialPlatforms.All.Select(platform => stored.GetValueOrDefault(platform) ?? SocialAccount.Empty(platform)).ToArray();
    }

    public SocialAccount GetSocialAccount(string platform) =>
        GetSocialAccounts().FirstOrDefault(account => account.Platform == platform) ?? throw new InvalidOperationException("Unknown social platform.");

    public void SaveSocialAccount(SocialAccount account)
    {
        if (!SocialPlatforms.IsValid(account.Platform)) throw new InvalidOperationException("Unknown social platform.");
        if (!SocialLinkPolicies.IsValid(account.LinkPolicy)) throw new InvalidOperationException("Choose when to include the public journal link.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO social_accounts (platform, enabled, handle, server, protected_credential, credential_expires_utc, credential_refreshed_utc,
                remote_user_id, max_characters, link_policy, updated_utc)
            VALUES ($platform, $enabled, $handle, $server, $credential, $expires, $refreshed, $remote, $max, $link, $now)
            ON CONFLICT(platform) DO UPDATE SET enabled = $enabled, handle = $handle, server = $server, protected_credential = $credential,
                credential_expires_utc = $expires, credential_refreshed_utc = $refreshed, remote_user_id = $remote, max_characters = $max,
                link_policy = $link, updated_utc = $now
            """;
        command.Parameters.AddWithValue("$platform", account.Platform);
        command.Parameters.AddWithValue("$enabled", account.Enabled ? 1 : 0);
        command.Parameters.AddWithValue("$handle", account.Handle.Trim());
        command.Parameters.AddWithValue("$server", account.Server.Trim());
        command.Parameters.AddWithValue("$credential", account.ProtectedCredential);
        command.Parameters.AddWithValue("$expires", account.CredentialExpiresUtc is { } expires ? expires.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$refreshed", account.CredentialRefreshedUtc is { } refreshed ? refreshed.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$remote", account.RemoteUserId);
        command.Parameters.AddWithValue("$max", account.MaxCharacters is { } max ? max : DBNull.Value);
        command.Parameters.AddWithValue("$link", account.LinkPolicy);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    /// <summary>Records a new post or skip. The image bytes are kept so the exact posted image can be shown again.</summary>
    public SocialPost AddSocialPost(SocialPost post, byte[]? image = null)
    {
        if (post.JournalId == Guid.Empty) throw new InvalidOperationException("Choose a journal.");
        if (post.Kind == SocialPostKinds.Trade != (post.ReviewKey is not null)) throw new InvalidOperationException("Trade posts need their trade.");
        if (post.Status == SocialPostStatuses.Skipped ? post.Platform.Length > 0 || post.Method != SocialPostMethods.None : !SocialPlatforms.IsValid(post.Platform))
            throw new InvalidOperationException("Choose a social platform.");
        var created = post with { CreatedUtc = post.CreatedUtc == default ? DateTimeOffset.UtcNow : post.CreatedUtc };
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO social_posts (id, journal_id, platform, kind, review_key, trading_date, method, status, text, link_url, image_content_type, image,
                image_alt, units, values_json, thread_root_id, parent_id, remote_id, remote_cid, remote_url, error, created_utc, posted_utc)
            VALUES ($id, $journal, $platform, $kind, $review, $date, $method, $status, $text, $link, $type, $image,
                $alt, $units, $values, $root, $parent, $remote, $cid, $url, $error, $created, $posted)
            """;
        command.Parameters.AddWithValue("$id", created.Id.ToString("D"));
        command.Parameters.AddWithValue("$journal", created.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$platform", created.Platform);
        command.Parameters.AddWithValue("$kind", created.Kind);
        command.Parameters.AddWithValue("$review", (object?)created.ReviewKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$date", created.TradingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$method", created.Method);
        command.Parameters.AddWithValue("$status", created.Status);
        command.Parameters.AddWithValue("$text", created.Text);
        command.Parameters.AddWithValue("$link", (object?)created.LinkUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$type", image is null ? DBNull.Value : (object?)created.ImageContentType ?? "image/png");
        command.Parameters.AddWithValue("$image", (object?)image ?? DBNull.Value);
        command.Parameters.AddWithValue("$alt", created.ImageAlt);
        command.Parameters.AddWithValue("$units", created.Units);
        command.Parameters.AddWithValue("$values", JsonSerializer.Serialize(created.Values, SocialJson));
        command.Parameters.AddWithValue("$root", created.ThreadRootId is { } root ? root.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$parent", created.ParentId is { } parent ? parent.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$remote", created.RemoteId);
        command.Parameters.AddWithValue("$cid", created.RemoteCid);
        command.Parameters.AddWithValue("$url", created.RemoteUrl);
        command.Parameters.AddWithValue("$error", created.Error);
        command.Parameters.AddWithValue("$created", created.CreatedUtc.ToString("O"));
        command.Parameters.AddWithValue("$posted", created.PostedUtc is { } posted ? posted.ToString("O") : DBNull.Value);
        command.ExecuteNonQuery();
        return created with { ImageContentType = image is null ? null : created.ImageContentType ?? "image/png" };
    }

    /// <summary>
    /// Moves a post to posted, failed or removed. A posted entry can only become removed; pending, posting and failed
    /// entries can become posted or failed. Returns the updated post, or null when the change isn't allowed.
    /// </summary>
    public SocialPost? CompleteSocialPost(Guid journalId, Guid postId, string status, string? remoteId = null, string? remoteCid = null, string? remoteUrl = null,
        string? error = null, DateTimeOffset? postedUtc = null)
    {
        var allowedFrom = status switch
        {
            SocialPostStatuses.Posted or SocialPostStatuses.Failed => "('pending','posting','failed')",
            SocialPostStatuses.Removed => "('posted')",
            SocialPostStatuses.Posting => "('pending','failed')",
            _ => throw new InvalidOperationException("Unsupported post status change.")
        };
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE social_posts SET status = $status,
                remote_id = COALESCE($remote, remote_id), remote_cid = COALESCE($cid, remote_cid), remote_url = COALESCE($url, remote_url),
                error = COALESCE($error, CASE WHEN $status = 'posted' THEN '' ELSE error END),
                posted_utc = COALESCE($posted, posted_utc)
            WHERE id = $id AND journal_id = $journal AND status IN {allowedFrom}
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$remote", (object?)remoteId ?? DBNull.Value);
        command.Parameters.AddWithValue("$cid", (object?)remoteCid ?? DBNull.Value);
        command.Parameters.AddWithValue("$url", (object?)remoteUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", error is null ? DBNull.Value : error.Length > 2000 ? error[..2000] : error);
        command.Parameters.AddWithValue("$posted", postedUtc is { } posted ? posted.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$id", postId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return command.ExecuteNonQuery() == 1 ? GetSocialPost(journalId, postId) : null;
    }

    /// <summary>
    /// Claims a post for another API attempt by moving it from <paramref name="expectedStatus"/> to posting. Only one caller
    /// wins: a second click, or a retry racing a slow first attempt, gets false and sends nothing.
    /// </summary>
    public bool ClaimSocialPost(Guid journalId, Guid postId, string expectedStatus)
    {
        if (expectedStatus is not (SocialPostStatuses.Failed or SocialPostStatuses.Posting)) throw new InvalidOperationException("Unsupported post status change.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE social_posts SET status = 'posting', error = ''
            WHERE id = $id AND journal_id = $journal AND status = $expected AND method = 'api'
            """;
        command.Parameters.AddWithValue("$expected", expectedStatus);
        command.Parameters.AddWithValue("$id", postId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Keeps the platform's id for a post that is still being sent (a Threads container), so a retry after a failure can
    /// finish or find that post instead of creating another.
    /// </summary>
    public void NoteSocialPostRemoteId(Guid journalId, Guid postId, string remoteId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE social_posts SET remote_id = $remote WHERE id = $id AND journal_id = $journal AND status = 'posting'";
        command.Parameters.AddWithValue("$remote", remoteId);
        command.Parameters.AddWithValue("$id", postId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.ExecuteNonQuery();
    }

    /// <summary>Discards an entry that never went out (pending or failed), or undoes a skip. Posted entries are kept.</summary>
    public bool DiscardSocialPost(Guid journalId, Guid postId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM social_posts WHERE id = $id AND journal_id = $journal AND status IN ('pending','failed','skipped')";
        command.Parameters.AddWithValue("$id", postId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return command.ExecuteNonQuery() == 1;
    }

    public SocialPost? GetSocialPost(Guid journalId, Guid postId) =>
        ReadSocialPosts("id = $id AND journal_id = $journal", ("$id", postId.ToString("D")), ("$journal", journalId.ToString("D"))).FirstOrDefault();

    /// <summary>Every post and skip for a trading day: the day's summary and its trades, oldest first.</summary>
    public IReadOnlyList<SocialPost> GetSocialPostsForDay(Guid journalId, DateOnly date) =>
        ReadSocialPosts("journal_id = $journal AND trading_date = $date", ("$journal", journalId.ToString("D")), ("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    public IReadOnlyList<SocialPost> GetSocialPostsForTrade(Guid journalId, string reviewKey) =>
        ReadSocialPosts("journal_id = $journal AND review_key = $review", ("$journal", journalId.ToString("D")), ("$review", reviewKey));

    /// <summary>Trade posts and skips across a range of trading days, for sharing badges and the share queue.</summary>
    public IReadOnlyList<SocialPost> GetSocialTradePosts(Guid journalId, DateOnly from, DateOnly to) =>
        ReadSocialPosts("journal_id = $journal AND kind = 'trade' AND trading_date BETWEEN $from AND $to",
            ("$journal", journalId.ToString("D")), ("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

    public (string ContentType, byte[] Content)? GetSocialPostImage(Guid journalId, Guid postId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT image_content_type, image FROM social_posts WHERE id = $id AND journal_id = $journal AND image IS NOT NULL";
        command.Parameters.AddWithValue("$id", postId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), (byte[])reader[1]) : null;
    }

    private IReadOnlyList<SocialPost> ReadSocialPosts(string where, params (string Name, object Value)[] parameters)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, journal_id, platform, kind, review_key, trading_date, method, status, text, link_url, image_content_type, image_alt, units,
                   values_json, thread_root_id, parent_id, remote_id, remote_cid, remote_url, error, created_utc, posted_utc
            FROM social_posts WHERE {where} ORDER BY created_utc, id
            """;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var posts = new List<SocialPost>();
        while (reader.Read())
        {
            SocialPostedValues values;
            try { values = JsonSerializer.Deserialize<SocialPostedValues>(reader.GetString(13), SocialJson) ?? new(); }
            catch (JsonException) { values = new(); }
            posts.Add(new SocialPost
            {
                Id = Guid.Parse(reader.GetString(0)), JournalId = Guid.Parse(reader.GetString(1)), Platform = reader.GetString(2), Kind = reader.GetString(3),
                ReviewKey = reader.IsDBNull(4) ? null : reader.GetString(4),
                TradingDate = DateOnly.ParseExact(reader.GetString(5), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Method = reader.GetString(6), Status = reader.GetString(7), Text = reader.GetString(8), LinkUrl = reader.IsDBNull(9) ? null : reader.GetString(9),
                ImageContentType = reader.IsDBNull(10) ? null : reader.GetString(10), ImageAlt = reader.GetString(11), Units = reader.GetString(12), Values = values,
                ThreadRootId = reader.IsDBNull(14) ? null : Guid.Parse(reader.GetString(14)), ParentId = reader.IsDBNull(15) ? null : Guid.Parse(reader.GetString(15)),
                RemoteId = reader.GetString(16), RemoteCid = reader.GetString(17), RemoteUrl = reader.GetString(18), Error = reader.GetString(19),
                CreatedUtc = ParseDate(reader.GetString(20)), PostedUtc = reader.IsDBNull(21) ? null : ParseDate(reader.GetString(21))
            });
        }
        return posts;
    }
}
