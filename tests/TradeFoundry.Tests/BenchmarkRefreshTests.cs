using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class BenchmarkRefreshTests
{
    [Fact]
    public async Task Queued_refresh_runs_in_the_background_once_per_journal_and_symbol()
    {
        var directory = NewDirectory();
        try
        {
            var database = new TradeFoundryDb(Options.Create(new StorageOptions { DataDirectory = directory, DatabaseFileName = "journal.db" }));
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "America/New_York", "USD", "flat_to_flat");
            var provider = new FakeProvider();
            var service = new BenchmarkRefreshService(database, provider, Options.Create(new BenchmarkOptions()), NullLogger<BenchmarkRefreshService>.Instance);
            var trades = new[]
            {
                new Trade
                {
                    JournalId = journal.Id, Symbol = "MESZ26", Status = "closed",
                    EntryUtc = new DateTimeOffset(2026, 1, 10, 15, 0, 0, TimeSpan.Zero),
                    ExitUtc = new DateTimeOffset(2026, 1, 10, 16, 0, 0, TimeSpan.Zero)
                }
            };

            service.QueueRefresh(journal.Id, trades, "^GSPC");
            service.QueueRefresh(journal.Id, trades, "^GSPC");

            for (var attempt = 0; attempt < 100 && !database.HasBenchmarkPoints(journal.Id); attempt++)
                await Task.Delay(100);

            Assert.True(database.HasBenchmarkPoints(journal.Id));
            await Task.Delay(400);
            Assert.Equal(1, provider.Calls);
        }
        finally { DeleteDirectory(directory); }
    }

    private sealed class FakeProvider : IBenchmarkDataProvider
    {
        public int Calls;

        public async Task<BenchmarkDownload> DownloadAsync(string symbol, DateOnly startInclusive, DateOnly endInclusive, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(300, cancellationToken);
            BenchmarkDownloadPoint Point(DateOnly date) => new()
            {
                EventUtc = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                Value = 100m,
                SourceTimeText = date.ToString("O")
            };
            return new BenchmarkDownload
            {
                Symbol = symbol,
                SourceUri = new Uri("https://example.invalid/chart"),
                FetchedUtc = DateTimeOffset.UtcNow,
                Points = [Point(startInclusive), Point(endInclusive)]
            };
        }
    }

    private static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "TradeFoundry.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string directory)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
