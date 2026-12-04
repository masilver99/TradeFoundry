using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class CustomPagesTests
{
    private const string NewYork = "America/New_York";
    private const string Equity = "tf-command-overview-charts-equity-curve-all-time";
    private const string Drawdown = "tf-command-risk-drawdown-underwater-net-p-l";
    private const string Sharpe = "tf-command-indicators-core-sharpe";

    [Fact]
    public void Pages_are_created_renamed_listed_and_deleted_with_clean_unique_names()
    {
        WithDatabase((database, journal) =>
        {
            var morning = database.CreateCustomPage(journal.Id, "  Morning    review ");
            Assert.Equal("Morning review", morning.Name);
            Assert.Equal(1, morning.Revision);
            Assert.Equal($"/journal/{journal.Id:D}/pages/{morning.Id:D}", morning.Url);
            var risk = database.CreateCustomPage(journal.Id, "Risk");

            Assert.Equal(new[] { "Morning review", "Risk" }, database.GetCustomPages(journal.Id).Select(page => page.Name));
            Assert.True(database.GetCustomPages(journal.Id)[1].Position > database.GetCustomPages(journal.Id)[0].Position);

            Assert.Throws<InvalidOperationException>(() => database.CreateCustomPage(journal.Id, "   "));
            Assert.Throws<InvalidOperationException>(() => database.CreateCustomPage(journal.Id, new string('x', TradeFoundryDb.CustomPageNameMaxLength + 1)));
            Assert.Throws<InvalidOperationException>(() => database.CreateCustomPage(journal.Id, "MORNING REVIEW"));
            Assert.Throws<InvalidOperationException>(() => database.RenameCustomPage(journal.Id, risk.Id, "morning review"));

            var renamed = database.RenameCustomPage(journal.Id, risk.Id, "Risk desk");
            Assert.Equal("Risk desk", renamed.Name);
            Assert.Equal(2, renamed.Revision);
            Assert.Equal("RISK DESK", database.RenameCustomPage(journal.Id, risk.Id, "RISK DESK").Name);

            Assert.True(database.DeleteCustomPage(journal.Id, morning.Id));
            Assert.False(database.DeleteCustomPage(journal.Id, morning.Id));
            Assert.Null(database.GetCustomPage(journal.Id, morning.Id));
            Assert.Single(database.GetCustomPages(journal.Id));
        });
    }

    [Fact]
    public void A_journal_has_a_page_limit()
    {
        WithDatabase((database, journal) =>
        {
            for (var index = 0; index < TradeFoundryDb.CustomPageLimit; index++) database.CreateCustomPage(journal.Id, $"Page {index}");
            Assert.Throws<InvalidOperationException>(() => database.CreateCustomPage(journal.Id, "One more"));
        });
    }

    [Fact]
    public void Pages_stay_in_their_journal()
    {
        WithDatabase((database, journal) =>
        {
            var other = database.CreateJournal("Sim", "sim", string.Empty, NewYork, "USD", "flat_to_flat");
            var page = database.CreateCustomPage(journal.Id, "Mine");

            Assert.Empty(database.GetCustomPages(other.Id));
            Assert.Null(database.GetCustomPage(other.Id, page.Id));
            Assert.False(database.DeleteCustomPage(other.Id, page.Id));
            Assert.Throws<KeyNotFoundException>(() => database.RenameCustomPage(other.Id, page.Id, "Theirs"));
            Assert.Throws<KeyNotFoundException>(() => database.PinCustomPageTile(other.Id, page.Id, "overview", Equity, "Equity"));
            Assert.Throws<KeyNotFoundException>(() => database.UnpinCustomPageTile(other.Id, page.Id, "overview", Equity));
            Assert.Throws<KeyNotFoundException>(() => database.ReorderCustomPageTiles(other.Id, page.Id, Array.Empty<Guid>(), page.Revision));

            // The same name is fine in another journal.
            Assert.Equal("Mine", database.CreateCustomPage(other.Id, "Mine").Name);
        });
    }

    [Fact]
    public void Pinning_appends_is_idempotent_and_validates_the_tile()
    {
        WithDatabase((database, journal) =>
        {
            var page = database.CreateCustomPage(journal.Id, "Morning");
            var second = database.CreateCustomPage(journal.Id, "Risk");

            page = database.PinCustomPageTile(journal.Id, page.Id, "overview", Equity, "  Equity curve   (All time) ");
            page = database.PinCustomPageTile(journal.Id, page.Id, "analytics", Drawdown, "Underwater net P&L");
            page = database.PinCustomPageTile(journal.Id, page.Id, "indicators", Sharpe, null);
            Assert.Equal(new[] { Equity, Drawdown, Sharpe }, page.Tiles.Select(tile => tile.TileKey));
            Assert.Equal("Equity curve (All time)", page.Tiles[0].Title);
            Assert.Equal(Sharpe, page.Tiles[2].Title);
            Assert.Equal(4, page.Revision);

            var again = database.PinCustomPageTile(journal.Id, page.Id, "overview", Equity, "Equity");
            Assert.Equal(3, again.Tiles.Count);
            Assert.Equal(page.Revision, again.Revision);

            // The same tile can sit on two pages.
            Assert.Single(database.PinCustomPageTile(journal.Id, second.Id, "overview", Equity, "Equity").Tiles);

            Assert.Throws<InvalidOperationException>(() => database.PinCustomPageTile(journal.Id, page.Id, "review", Equity, "Equity"));
            Assert.Throws<InvalidOperationException>(() => database.PinCustomPageTile(journal.Id, page.Id, "overview", "equity-curve", "Equity"));
            Assert.Throws<InvalidOperationException>(() => database.PinCustomPageTile(journal.Id, page.Id, "overview", "tf-command-<script>", "Equity"));
            var longTitle = database.PinCustomPageTile(journal.Id, second.Id, "analytics", Drawdown, new string('t', 500));
            Assert.Equal(TradeFoundryDb.CustomPageTileTitleMaxLength, longTitle.Tiles[1].Title.Length);
        });
    }

    [Fact]
    public void A_page_has_a_tile_limit()
    {
        WithDatabase((database, journal) =>
        {
            var page = database.CreateCustomPage(journal.Id, "Full");
            for (var index = 0; index < TradeFoundryDb.CustomPageTileLimit; index++)
                database.PinCustomPageTile(journal.Id, page.Id, "analytics", $"tf-command-tile-{index}", $"Tile {index}");
            Assert.Throws<InvalidOperationException>(() => database.PinCustomPageTile(journal.Id, page.Id, "analytics", "tf-command-tile-extra", "Extra"));
            // Re-pinning one that is already there still succeeds.
            Assert.Equal(TradeFoundryDb.CustomPageTileLimit, database.PinCustomPageTile(journal.Id, page.Id, "analytics", "tf-command-tile-0", "Tile 0").Tiles.Count);
        });
    }

    [Fact]
    public void Unpinning_removes_the_tile_and_ignores_missing_ones()
    {
        WithDatabase((database, journal) =>
        {
            var page = database.CreateCustomPage(journal.Id, "Morning");
            database.PinCustomPageTile(journal.Id, page.Id, "overview", Equity, "Equity");
            page = database.PinCustomPageTile(journal.Id, page.Id, "analytics", Drawdown, "Drawdown");

            var after = database.UnpinCustomPageTile(journal.Id, page.Id, "overview", Equity);
            Assert.Equal(new[] { Drawdown }, after.Tiles.Select(tile => tile.TileKey));
            Assert.Equal(page.Revision + 1, after.Revision);

            var unchanged = database.UnpinCustomPageTile(journal.Id, page.Id, "overview", Equity);
            Assert.Equal(after.Revision, unchanged.Revision);
            // The same key from a different source is a different tile.
            Assert.Single(database.UnpinCustomPageTile(journal.Id, page.Id, "indicators", Drawdown).Tiles);
        });
    }

    [Fact]
    public void Reordering_saves_a_full_permutation_and_rejects_stale_or_mismatched_orders()
    {
        WithDatabase((database, journal) =>
        {
            var page = database.CreateCustomPage(journal.Id, "Morning");
            database.PinCustomPageTile(journal.Id, page.Id, "overview", Equity, "Equity");
            database.PinCustomPageTile(journal.Id, page.Id, "analytics", Drawdown, "Drawdown");
            page = database.PinCustomPageTile(journal.Id, page.Id, "indicators", Sharpe, "Sharpe");
            var ids = page.Tiles.Select(tile => tile.Id).ToArray();

            var reordered = database.ReorderCustomPageTiles(journal.Id, page.Id, new[] { ids[2], ids[0], ids[1] }, page.Revision);
            Assert.Equal(new[] { Sharpe, Equity, Drawdown }, reordered.Tiles.Select(tile => tile.TileKey));
            Assert.Equal(page.Revision + 1, reordered.Revision);
            Assert.Equal(new[] { Sharpe, Equity, Drawdown }, database.GetCustomPage(journal.Id, page.Id)!.Tiles.Select(tile => tile.TileKey));

            var stale = Assert.Throws<CustomPageConflictException>(() => database.ReorderCustomPageTiles(journal.Id, page.Id, ids, page.Revision));
            Assert.Equal(reordered.Revision, stale.CurrentRevision);
            Assert.Throws<CustomPageConflictException>(() => database.ReorderCustomPageTiles(journal.Id, page.Id, ids[..2], reordered.Revision));
            Assert.Throws<CustomPageConflictException>(() => database.ReorderCustomPageTiles(journal.Id, page.Id, new[] { ids[0], ids[0], ids[1] }, reordered.Revision));
            Assert.Throws<CustomPageConflictException>(() => database.ReorderCustomPageTiles(journal.Id, page.Id, new[] { ids[0], ids[1], Guid.NewGuid() }, reordered.Revision));

            var other = database.CreateCustomPage(journal.Id, "Other");
            var foreign = database.PinCustomPageTile(journal.Id, other.Id, "overview", Equity, "Equity").Tiles.Single().Id;
            Assert.Throws<CustomPageConflictException>(() => database.ReorderCustomPageTiles(journal.Id, page.Id, new[] { ids[0], ids[1], foreign }, reordered.Revision));
        });
    }

    [Fact]
    public void Deleting_a_page_removes_its_tiles()
    {
        WithDatabase((database, journal) =>
        {
            var page = database.CreateCustomPage(journal.Id, "Morning");
            database.PinCustomPageTile(journal.Id, page.Id, "overview", Equity, "Equity");
            Assert.True(database.DeleteCustomPage(journal.Id, page.Id));

            using var connection = new SqliteConnection($"Data Source={database.DatabasePath}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM custom_page_tiles";
            Assert.Equal(0L, (long)command.ExecuteScalar()!);
        });
    }

    private static void WithDatabase(Action<TradeFoundryDb, Journal> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TradeFoundry.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var database = new TradeFoundryDb(Options.Create(new StorageOptions { DataDirectory = directory, DatabaseFileName = "journal.db" }));
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, NewYork, "USD", "flat_to_flat");
            test(database, journal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
