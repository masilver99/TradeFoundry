using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TradeFoundry.Core;

namespace TradeFoundry.Data;

public sealed partial class TradeFoundryDb
{
    public const int CustomPageNameMaxLength = 40;
    public const int CustomPageLimit = 30;
    public const int CustomPageTileLimit = 60;
    public const int CustomPageTileTitleMaxLength = 120;

    private static readonly Regex CustomPageTileKeyPattern = new("^tf-command-[a-z0-9-]{1,150}$", RegexOptions.CultureInvariant);

    private static void InitializeCustomPages(SqliteConnection connection)
    {
        var statements = new[]
        {
            "CREATE TABLE IF NOT EXISTS custom_pages (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, name TEXT NOT NULL, normalized_name TEXT NOT NULL, position INTEGER NOT NULL, revision INTEGER NOT NULL DEFAULT 1, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, UNIQUE(journal_id, normalized_name))",
            "CREATE TABLE IF NOT EXISTS custom_page_tiles (id TEXT PRIMARY KEY, page_id TEXT NOT NULL REFERENCES custom_pages(id) ON DELETE CASCADE, source TEXT NOT NULL, tile_key TEXT NOT NULL, title TEXT NOT NULL, position INTEGER NOT NULL, created_utc TEXT NOT NULL, UNIQUE(page_id, source, tile_key))",
            "CREATE INDEX IF NOT EXISTS ix_custom_page_tiles_page ON custom_page_tiles(page_id, position)"
        };
        foreach (var statement in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<CustomPage> GetCustomPages(Guid journalId)
    {
        using var connection = OpenConnection();
        return ReadCustomPages(connection, null, journalId, null);
    }

    public CustomPage? GetCustomPage(Guid journalId, Guid pageId)
    {
        using var connection = OpenConnection();
        return ReadCustomPages(connection, null, journalId, pageId).FirstOrDefault();
    }

    public CustomPage CreateCustomPage(Guid journalId, string? name)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var clean = CleanCustomPageName(name);
        var now = UtcNowText();
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        EnsureCustomPageNameFree(connection, transaction, journalId, clean, null);

        var count = Convert.ToInt32(Scalar(connection, transaction, "SELECT COUNT(*) FROM custom_pages WHERE journal_id = $journal", ("$journal", journalId.ToString("D"))), CultureInfo.InvariantCulture);
        if (count >= CustomPageLimit) throw new InvalidOperationException($"A journal can keep up to {CustomPageLimit} pages. Delete one first.");
        var position = Convert.ToInt32(Scalar(connection, transaction, "SELECT COALESCE(MAX(position) + 1, 0) FROM custom_pages WHERE journal_id = $journal", ("$journal", journalId.ToString("D"))), CultureInfo.InvariantCulture);

        var id = Guid.NewGuid();
        Exec(connection, transaction,
            "INSERT INTO custom_pages (id, journal_id, name, normalized_name, position, revision, created_utc, updated_utc) VALUES ($id, $journal, $name, $normalized, $position, 1, $now, $now)",
            ("$id", id.ToString("D")), ("$journal", journalId.ToString("D")), ("$name", clean), ("$normalized", clean.ToUpperInvariant()), ("$position", position), ("$now", now));
        transaction.Commit();
        return new CustomPage(id, journalId, clean, position, 1, Array.Empty<CustomPageTile>());
    }

    public CustomPage RenameCustomPage(Guid journalId, Guid pageId, string? name)
    {
        var clean = CleanCustomPageName(name);
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        RequireCustomPage(connection, transaction, journalId, pageId);
        EnsureCustomPageNameFree(connection, transaction, journalId, clean, pageId);
        Exec(connection, transaction,
            "UPDATE custom_pages SET name = $name, normalized_name = $normalized, revision = revision + 1, updated_utc = $now WHERE id = $id",
            ("$name", clean), ("$normalized", clean.ToUpperInvariant()), ("$now", UtcNowText()), ("$id", pageId.ToString("D")));
        var page = ReadCustomPages(connection, transaction, journalId, pageId).Single();
        transaction.Commit();
        return page;
    }

    public bool DeleteCustomPage(Guid journalId, Guid pageId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM custom_pages WHERE journal_id = $journal AND id = $id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$id", pageId.ToString("D"));
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>Pins a tile to the end of a page. Pinning a tile that is already on the page changes nothing.</summary>
    public CustomPage PinCustomPageTile(Guid journalId, Guid pageId, string? source, string? tileKey, string? title)
    {
        var (cleanSource, cleanKey) = ValidateTileReference(source, tileKey);
        var cleanTitle = string.Join(' ', (title ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (cleanTitle.Length == 0) cleanTitle = cleanKey;
        if (cleanTitle.Length > CustomPageTileTitleMaxLength) cleanTitle = cleanTitle[..CustomPageTileTitleMaxLength].TrimEnd();

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        RequireCustomPage(connection, transaction, journalId, pageId);
        var page = pageId.ToString("D");
        var existing = Scalar(connection, transaction, "SELECT id FROM custom_page_tiles WHERE page_id = $page AND source = $source AND tile_key = $key",
            ("$page", page), ("$source", cleanSource), ("$key", cleanKey));
        if (existing is null)
        {
            var count = Convert.ToInt32(Scalar(connection, transaction, "SELECT COUNT(*) FROM custom_page_tiles WHERE page_id = $page", ("$page", page)), CultureInfo.InvariantCulture);
            if (count >= CustomPageTileLimit) throw new InvalidOperationException($"A page can hold up to {CustomPageTileLimit} tiles. Remove one first.");
            var position = Convert.ToInt32(Scalar(connection, transaction, "SELECT COALESCE(MAX(position) + 1, 0) FROM custom_page_tiles WHERE page_id = $page", ("$page", page)), CultureInfo.InvariantCulture);
            var now = UtcNowText();
            Exec(connection, transaction,
                "INSERT INTO custom_page_tiles (id, page_id, source, tile_key, title, position, created_utc) VALUES ($id, $page, $source, $key, $title, $position, $now)",
                ("$id", Guid.NewGuid().ToString("D")), ("$page", page), ("$source", cleanSource), ("$key", cleanKey), ("$title", cleanTitle), ("$position", position), ("$now", now));
            TouchCustomPage(connection, transaction, pageId, now);
        }
        var result = ReadCustomPages(connection, transaction, journalId, pageId).Single();
        transaction.Commit();
        return result;
    }

    /// <summary>Removes a tile from a page. Removing a tile that is not on the page changes nothing.</summary>
    public CustomPage UnpinCustomPageTile(Guid journalId, Guid pageId, string? source, string? tileKey)
    {
        var (cleanSource, cleanKey) = ValidateTileReference(source, tileKey);
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        RequireCustomPage(connection, transaction, journalId, pageId);
        var removed = Exec(connection, transaction, "DELETE FROM custom_page_tiles WHERE page_id = $page AND source = $source AND tile_key = $key",
            ("$page", pageId.ToString("D")), ("$source", cleanSource), ("$key", cleanKey));
        if (removed > 0) TouchCustomPage(connection, transaction, pageId, UtcNowText());
        var result = ReadCustomPages(connection, transaction, journalId, pageId).Single();
        transaction.Commit();
        return result;
    }

    /// <summary>
    /// Saves a new tile order. The caller sends every tile id on the page in the order it shows them,
    /// with the revision it last saw; anything else means the page changed underneath it.
    /// </summary>
    public CustomPage ReorderCustomPageTiles(Guid journalId, Guid pageId, IReadOnlyList<Guid> orderedTileIds, int expectedRevision)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        RequireCustomPage(connection, transaction, journalId, pageId);
        var current = ReadCustomPages(connection, transaction, journalId, pageId).Single();
        if (current.Revision != expectedRevision)
            throw new CustomPageConflictException("This page changed in another tab.", current.Revision);
        var currentIds = current.Tiles.Select(tile => tile.Id).ToHashSet();
        if (orderedTileIds.Count != currentIds.Count || orderedTileIds.Distinct().Count() != orderedTileIds.Count || !orderedTileIds.All(currentIds.Contains))
            throw new CustomPageConflictException("This page changed in another tab.", current.Revision);

        for (var index = 0; index < orderedTileIds.Count; index++)
        {
            Exec(connection, transaction, "UPDATE custom_page_tiles SET position = $position WHERE id = $id AND page_id = $page",
                ("$position", index), ("$id", orderedTileIds[index].ToString("D")), ("$page", pageId.ToString("D")));
        }
        TouchCustomPage(connection, transaction, pageId, UtcNowText());
        var result = ReadCustomPages(connection, transaction, journalId, pageId).Single();
        transaction.Commit();
        return result;
    }

    private static string CleanCustomPageName(string? name)
    {
        var clean = string.Join(' ', (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0) throw new InvalidOperationException("Enter a name for the page.");
        if (clean.Length > CustomPageNameMaxLength) throw new InvalidOperationException($"Keep the page name to {CustomPageNameMaxLength} characters or fewer.");
        return clean;
    }

    private static (string Source, string TileKey) ValidateTileReference(string? source, string? tileKey)
    {
        if (!CustomPageSources.IsKnown(source)) throw new InvalidOperationException("Tiles can only be pinned from Overview, Analytics, or Indicators.");
        var key = (tileKey ?? string.Empty).Trim();
        if (!CustomPageTileKeyPattern.IsMatch(key)) throw new InvalidOperationException("That tile cannot be pinned.");
        return (source!, key);
    }

    private static void EnsureCustomPageNameFree(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string name, Guid? exceptId)
    {
        var owner = Scalar(connection, transaction, "SELECT id FROM custom_pages WHERE journal_id = $journal AND normalized_name = $normalized",
            ("$journal", journalId.ToString("D")), ("$normalized", name.ToUpperInvariant())) as string;
        if (owner is not null && (exceptId is null || !string.Equals(owner, exceptId.Value.ToString("D"), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A page named “{name}” already exists.");
    }

    private static void RequireCustomPage(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid pageId)
    {
        if (Scalar(connection, transaction, "SELECT 1 FROM custom_pages WHERE journal_id = $journal AND id = $id",
                ("$journal", journalId.ToString("D")), ("$id", pageId.ToString("D"))) is null)
            throw new KeyNotFoundException("Page was not found.");
    }

    private static void TouchCustomPage(SqliteConnection connection, SqliteTransaction transaction, Guid pageId, string now) =>
        Exec(connection, transaction, "UPDATE custom_pages SET revision = revision + 1, updated_utc = $now WHERE id = $id", ("$now", now), ("$id", pageId.ToString("D")));

    private static List<CustomPage> ReadCustomPages(SqliteConnection connection, SqliteTransaction? transaction, Guid journalId, Guid? pageId)
    {
        var pages = new List<(Guid Id, string Name, int Position, int Revision)>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id, name, position, revision FROM custom_pages WHERE journal_id = $journal" + (pageId is null ? string.Empty : " AND id = $id") + " ORDER BY position, created_utc, id";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            if (pageId is not null) command.Parameters.AddWithValue("$id", pageId.Value.ToString("D"));
            using var reader = command.ExecuteReader();
            while (reader.Read()) pages.Add((Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)));
        }
        if (pages.Count == 0) return new List<CustomPage>();

        var tiles = new Dictionary<Guid, List<CustomPageTile>>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT t.page_id, t.id, t.source, t.tile_key, t.title, t.position FROM custom_page_tiles t JOIN custom_pages p ON p.id = t.page_id WHERE p.journal_id = $journal" + (pageId is null ? string.Empty : " AND p.id = $id") + " ORDER BY t.position, t.created_utc, t.id";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            if (pageId is not null) command.Parameters.AddWithValue("$id", pageId.Value.ToString("D"));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var page = Guid.Parse(reader.GetString(0));
                if (!tiles.TryGetValue(page, out var list)) tiles[page] = list = new List<CustomPageTile>();
                list.Add(new CustomPageTile(Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5)));
            }
        }
        return pages.Select(page => new CustomPage(page.Id, journalId, page.Name, page.Position, page.Revision,
            tiles.TryGetValue(page.Id, out var list) ? list : Array.Empty<CustomPageTile>())).ToList();
    }

    private static string UtcNowText() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    private static object? Scalar(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command.ExecuteScalar();
    }

    private static int Exec(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command.ExecuteNonQuery();
    }
}
