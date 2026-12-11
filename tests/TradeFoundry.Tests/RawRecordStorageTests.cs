using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class RawRecordStorageTests
{
    private const string BarPayloadsRemovedMarker = "raw_bar_payloads_removed_v1";
    private const string PayloadsCompressedMarker = "raw_payloads_compressed_v1";
    private const string PriceRepairMarker = "sierra_price_repair_completed_v1";

    [Fact]
    public void Bar_imports_store_no_raw_payloads_and_still_deduplicate()
    {
        var directory = NewDirectory();
        try
        {
            var database = NewDatabase(directory, out var journal);
            var start = new DateTimeOffset(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);

            var first = database.CommitImport(journal.Id, "bars.csv", Bars(start, 3), "flat_to_flat", "UTC");
            Assert.Equal(3, first.Batch.NewRows);
            Assert.Equal(0, RawCount(database, TradeFoundryConstants.OhlcvBars));
            Assert.Equal(3, ScalarLong(database, "SELECT COUNT(*) FROM bars"));

            var again = database.CommitImport(journal.Id, "bars.csv", Bars(start, 3), "flat_to_flat", "UTC");
            Assert.Equal(0, again.Batch.NewRows);
            Assert.Equal(3, again.Batch.DuplicateRows);
            Assert.Equal(3, ScalarLong(database, "SELECT COUNT(*) FROM bars"));

            var other = database.CreateJournal("Other", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var shared = database.CommitImport(other.Id, "bars.csv", Bars(start, 3), "flat_to_flat", "UTC");
            Assert.Equal(3, shared.Batch.NewRows);
            Assert.Equal(3, ScalarLong(database, "SELECT COUNT(*) FROM bars"));
            Assert.Equal(3, database.GetBarWindow(other.Id, "MES", start, start.AddMinutes(3), "1m").Bars.Count);
            Assert.Equal(0, RawCount(database, TradeFoundryConstants.OhlcvBars));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Streaming_bar_imports_store_no_raw_payloads_and_still_deduplicate()
    {
        var directory = NewDirectory();
        try
        {
            var database = NewDatabase(directory, out var journal);
            var start = new DateTimeOffset(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);

            var first = StreamBars(database, journal.Id, start, 2);
            Assert.Equal(2, first.Batch.NewRows);
            Assert.Equal(0, RawCount(database, TradeFoundryConstants.SierraOhlcBars));

            var again = StreamBars(database, journal.Id, start, 3);
            Assert.Equal(1, again.Batch.NewRows);
            Assert.Equal(2, again.Batch.DuplicateRows);
            Assert.Equal(3, ScalarLong(database, "SELECT COUNT(*) FROM bars"));
            Assert.Equal(0, RawCount(database, TradeFoundryConstants.SierraOhlcBars));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Compressed_payload_repairs_prices_once_then_the_gate_blocks_reruns()
    {
        var directory = NewDirectory();
        try
        {
            var database = NewDatabase(directory, out var journal);
            ImportFixedPointFill(database, journal.Id);

            var stored = Text(database, "SELECT payload_json FROM raw_records WHERE source_type = 'Sierra Chart fills'");
            Assert.StartsWith("gz1:", stored);
            Assert.Equal("764725", Text(database, "SELECT price FROM fills"));

            // An older database has no repair marker, so the next start repairs from the compressed payload.
            Execute(database, $"DELETE FROM app_settings WHERE settings_key = '{PriceRepairMarker}'");
            database = NewDatabase(directory, journal.Id, out _);
            Assert.Equal("7647.25", Text(database, "SELECT price FROM fills"));
            Assert.Equal(1, ScalarLong(database, $"SELECT COUNT(*) FROM app_settings WHERE settings_key = '{PriceRepairMarker}'"));

            // With the marker stamped, later starts no longer rescan and repair.
            Execute(database, "UPDATE fills SET price = '764725'");
            database = NewDatabase(directory, journal.Id, out _);
            Assert.Equal("764725", Text(database, "SELECT price FROM fills"));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Startup_migration_removes_bar_payloads_and_compresses_existing_payloads()
    {
        var directory = NewDirectory();
        try
        {
            var database = NewDatabase(directory, out var journal);
            ImportFixedPointFill(database, journal.Id);
            var batchId = Text(database, "SELECT import_batch_id FROM raw_records LIMIT 1");
            Execute(database,
                "INSERT INTO raw_records (id, journal_id, import_batch_id, source_type, source_key, row_number, payload_json, status) VALUES " +
                $"('legacy-bar', '{journal.Id:D}', '{batchId}', 'Sierra Chart OHLC bars', 'legacy-bar', 99, '{new string('x', 500)}', 'new')");
            var legacyPayload = string.Concat(Enumerable.Repeat(FixedPointPayload, 40));
            Execute(database,
                "INSERT INTO raw_records (id, journal_id, import_batch_id, source_type, source_key, row_number, payload_json, status) VALUES " +
                $"('legacy-fill', '{journal.Id:D}', '{batchId}', 'Sierra Chart fills', 'legacy-fill', 100, '{legacyPayload}', 'new')");
            Execute(database,
                $"DELETE FROM app_settings WHERE settings_key IN ('{BarPayloadsRemovedMarker}', '{PayloadsCompressedMarker}')");

            database = NewDatabase(directory, journal.Id, out _);

            Assert.Equal(0, ScalarLong(database, "SELECT COUNT(*) FROM raw_records WHERE source_type = 'Sierra Chart OHLC bars'"));
            var compressed = Text(database, "SELECT payload_json FROM raw_records WHERE id = 'legacy-fill'");
            Assert.StartsWith("gz1:", compressed);
            Assert.True(compressed.Length < legacyPayload.Length);
            Assert.Equal(1, ScalarLong(database, $"SELECT COUNT(*) FROM app_settings WHERE settings_key = '{BarPayloadsRemovedMarker}'"));
            Assert.Equal(1, ScalarLong(database, $"SELECT COUNT(*) FROM app_settings WHERE settings_key = '{PayloadsCompressedMarker}'"));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public async Task Queued_vacuum_reclaims_pages_freed_by_large_deletes()
    {
        var directory = NewDirectory();
        try
        {
            var database = NewDatabase(directory, out var journal);
            var batchId = Guid.NewGuid().ToString("D");
            var payload = new string('x', 4000);
            Execute(database,
                $"INSERT INTO import_batches (id, journal_id, file_name, source_type, imported_utc, total_rows, new_rows, duplicate_rows, status) VALUES ('{batchId}', '{journal.Id:D}', 'big.csv', 'Sierra Chart OHLC bars', '2026-11-02T00:00:00Z', 2000, 2000, 0, 'completed')");
            using (var connection = Open(database))
            using (var transaction = connection.BeginTransaction())
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO raw_records (id, journal_id, import_batch_id, source_type, source_key, row_number, payload_json, status) VALUES ($id, $journal, $batch, 'Sierra Chart OHLC bars', $key, 1, $payload, 'new')";
                insert.Parameters.Add("$id", SqliteType.Text);
                insert.Parameters.Add("$journal", SqliteType.Text);
                insert.Parameters.Add("$batch", SqliteType.Text);
                insert.Parameters.Add("$key", SqliteType.Text);
                insert.Parameters.Add("$payload", SqliteType.Text);
                for (var index = 0; index < 2000; index++)
                {
                    insert.Parameters["$id"].Value = Guid.NewGuid().ToString("D");
                    insert.Parameters["$journal"].Value = journal.Id.ToString("D");
                    insert.Parameters["$batch"].Value = batchId;
                    insert.Parameters["$key"].Value = $"big-{index}";
                    insert.Parameters["$payload"].Value = payload;
                    insert.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            Execute(database, "DELETE FROM raw_records");
            var freelistBefore = ScalarLong(database, "PRAGMA freelist_count");
            Assert.True(freelistBefore >= 256, $"Freelist was {freelistBefore} pages.");

            database = NewDatabase(directory, journal.Id, out _);
            database.QueueVacuumIfNeeded();

            var freelistAfter = freelistBefore;
            for (var attempt = 0; attempt < 300 && freelistAfter >= freelistBefore / 10; attempt++)
            {
                await Task.Delay(100);
                freelistAfter = ScalarLong(database, "PRAGMA freelist_count");
            }
            Assert.True(freelistAfter < freelistBefore / 10, $"Freelist went from {freelistBefore} to {freelistAfter} pages.");
        }
        finally { DeleteDirectory(directory); }
    }

    private const string FixedPointPayload = """{"fillprice":"764725","symbol":"MESZ26","orderactionsource":"MESZ26 [C][M] 5 Min #1 | User order entry | Last: 7647.25"}""";

    private static ParsedImport Bars(DateTimeOffset start, int count)
    {
        var parsed = new ParsedImport { SourceType = TradeFoundryConstants.OhlcvBars, SourceApplication = TradeFoundryConstants.Ohlcv };
        for (var index = 0; index < count; index++)
        {
            var eventUtc = start.AddMinutes(index);
            parsed.Records.Add(new ParsedRecord
            {
                SourceType = TradeFoundryConstants.OhlcvBars,
                SourceKey = $"MES\u001f1m\u001f{eventUtc:O}",
                RowNumber = index + 1,
                PayloadJson = "{}",
                Bar = new BarDraft
                {
                    Symbol = "MES", Interval = "1m", EventUtc = eventUtc,
                    Open = 100m + index, High = 102m + index, Low = 99m + index, Close = 101m + index, Volume = 100 + index
                }
            });
        }
        return parsed;
    }

    private static ImportResult StreamBars(TradeFoundryDb database, Guid journalId, DateTimeOffset start, int count)
    {
        var records = new List<ParsedRecord>();
        for (var index = 0; index < count; index++)
        {
            var eventUtc = start.AddMinutes(index);
            records.Add(new ParsedRecord
            {
                SourceType = TradeFoundryConstants.SierraOhlcBars,
                SourceKey = $"MES\u001f1m\u001f{eventUtc:O}",
                RowNumber = index + 1,
                PayloadJson = "{}",
                Bar = new BarDraft
                {
                    Symbol = "MES", Interval = "1m", EventUtc = eventUtc,
                    Open = 100m + index, High = 102m + index, Low = 99m + index, Close = 101m + index, Volume = 100 + index
                }
            });
        }
        return database.CommitStreamingBarImport(journalId, "bars.csv", records, "1m", "UTC", () => new List<string>());
    }

    private static void ImportFixedPointFill(TradeFoundryDb database, Guid journalId)
    {
        var at = new DateTimeOffset(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
        var parsed = new ParsedImport { SourceType = TradeFoundryConstants.SierraFills, SourceApplication = TradeFoundryConstants.SierraChart };
        parsed.Records.Add(new ParsedRecord
        {
            SourceType = TradeFoundryConstants.SierraFills,
            SourceKey = "fill-fixed-point",
            RowNumber = 1,
            PayloadJson = FixedPointPayload,
            Fill = new FillDraft
            {
                SourceType = TradeFoundryConstants.SierraFills, SourceKey = "fill-fixed-point", EventUtc = at, TransactionUtc = at,
                SourceTimeText = at.ToString("O"), Symbol = "MESZ26", Instrument = "MES", Account = "SIM",
                Side = "Buy", Quantity = 1, Price = 764725m, Fees = 0m, RowNumber = 1, PointValue = 5m, TickSize = .25m
            }
        });
        database.CommitImport(journalId, "fills.txt", parsed, "flat_to_flat", "UTC");
    }

    private static TradeFoundryDb NewDatabase(string directory, out Journal journal) => NewDatabase(directory, null, out journal);

    private static TradeFoundryDb NewDatabase(string directory, Guid? existingJournalId, out Journal journal)
    {
        var database = new TradeFoundryDb(Options.Create(new StorageOptions { DataDirectory = directory, DatabaseFileName = "journal.db" }));
        if (existingJournalId.HasValue)
        {
            journal = database.GetJournal(existingJournalId.Value)!;
        }
        else
        {
            database.CreateOwner("Owner", "test-hash");
            journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
        }
        return database;
    }

    private static SqliteConnection Open(TradeFoundryDb database)
    {
        var connection = new SqliteConnection($"Data Source={database.DatabasePath};Pooling=False");
        connection.Open();
        return connection;
    }

    private static long ScalarLong(TradeFoundryDb database, string sql)
    {
        using var connection = Open(database);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static string Text(TradeFoundryDb database, string sql)
    {
        using var connection = Open(database);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar()) ?? string.Empty;
    }

    private static void Execute(TradeFoundryDb database, string sql)
    {
        using var connection = Open(database);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long RawCount(TradeFoundryDb database, string sourceType) =>
        ScalarLong(database, $"SELECT COUNT(*) FROM raw_records WHERE source_type = '{sourceType}'");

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
