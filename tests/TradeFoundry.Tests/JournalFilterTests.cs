using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class JournalFilterTests
{
    private const string NewYork = "America/New_York";

    [Fact]
    public void Parse_falls_back_to_all_and_repairs_inputs()
    {
        Assert.Equal(JournalFilter.None, JournalFilter.Parse("someday", "not-a-date", null, "sideways"));

        var reversed = JournalFilter.Parse("custom", "2026-03-31", "2026-01-01", "LONG");
        Assert.Equal(new DateOnly(2026, 1, 1), reversed.CustomFrom);
        Assert.Equal(new DateOnly(2026, 3, 31), reversed.CustomTo);
        Assert.Equal("long", reversed.Side);

        var datesOnly = JournalFilter.Parse(null, "2026-02-01", null, null);
        Assert.Equal("custom", datesOnly.Period);
        Assert.Null(datesOnly.CustomTo);

        var presetIgnoresDates = JournalFilter.Parse("this-year", "2026-02-01", "2026-02-02", null);
        Assert.Null(presetIgnoresDates.CustomFrom);
        Assert.Equal("period=this-year", presetIgnoresDates.ToQueryString());

        Assert.False(JournalFilter.Parse("custom", null, null, "all").IsActive);
    }

    [Theory]
    [InlineData("this-month", "2026-12-03", "2026-12-01", "2026-12-31")]
    [InlineData("this-month", "2027-01-02", "2027-01-01", "2027-01-31")]
    [InlineData("last-month", "2026-01-15", "2025-12-01", "2025-12-31")]
    [InlineData("last-month", "2026-03-31", "2026-02-01", "2026-02-28")]
    [InlineData("this-quarter", "2026-11-11", "2026-10-01", "2026-12-31")]
    [InlineData("this-quarter", "2026-01-01", "2026-01-01", "2026-03-31")]
    [InlineData("this-year", "2026-07-04", "2026-01-01", "2026-12-31")]
    public void Presets_resolve_against_the_current_day(string period, string today, string from, string to)
    {
        var (start, end) = JournalFilter.Parse(period, null, null, null).DateRange(DateOnly.Parse(today));
        Assert.Equal(DateOnly.Parse(from), start);
        Assert.Equal(DateOnly.Parse(to), end);
    }

    [Fact]
    public void Scope_uses_local_midnights_across_a_daylight_saving_change()
    {
        var scope = JournalFilter.Parse("custom", "2026-11-01", "2026-11-01", null).Scope(NewYork);

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero), scope.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 5, 0, 0, TimeSpan.Zero), scope.EndUtcExclusive);
        Assert.Equal("Nov 1, 2026", scope.PeriodLabel);
        Assert.Equal("Oct 1–31, 2026", JournalFilterScope.RangeText(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31)));
        Assert.Equal("From Jan 5, 2026", JournalFilterScope.RangeText(new DateOnly(2026, 1, 5), null));
    }

    [Fact]
    public void Database_and_in_memory_filters_agree_on_dates_direction_and_open_trades()
    {
        var directory = NewDirectory();
        try
        {
            var (database, journal) = CreateFixture(directory);
            var all = database.GetAllTrades(journal.Id);
            Assert.Equal(5, all.Count);

            // Nov 1–3 local: the overnight short (exits Nov 1), the losing long, and the late long that exits Nov 4 UTC but Nov 3 locally.
            AssertFilter(database, journal, JournalFilter.Parse("custom", "2026-11-01", "2026-11-03", null), expectedCount: 3, expectedNet: 10m);
            AssertFilter(database, journal, JournalFilter.Parse("custom", "2026-11-01", "2026-11-03", "long"), expectedCount: 2, expectedNet: 0m);
            // The overnight short entered Oct 31 but belongs to its exit day.
            AssertFilter(database, journal, JournalFilter.Parse("custom", "2026-10-31", "2026-10-31", null), expectedCount: 0, expectedNet: 0m);
            // An open trade is dated by its entry.
            AssertFilter(database, journal, JournalFilter.Parse("custom", "2026-11-05", null, null), expectedCount: 1, expectedNet: 0m, expectedOpen: 1);
            AssertFilter(database, journal, JournalFilter.Parse(null, null, null, "short"), expectedCount: 2, expectedNet: 10m, expectedOpen: 1);
            AssertFilter(database, journal, JournalFilter.None, expectedCount: 5, expectedNet: 20m, expectedOpen: 1);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Instrument_filter_normalizes_round_trips_and_describes_itself()
    {
        var filter = JournalFilter.Parse(null, null, null, null, " mnq, MES,,mnq ");
        Assert.Equal("MES,MNQ", filter.Instrument);
        Assert.Equal(new[] { "MES", "MNQ" }, filter.Instruments);
        Assert.True(filter.IsActive);
        Assert.Equal(1, filter.ActiveCount);
        Assert.Equal("All dates · All directions · MES, MNQ", filter.Describe());
        Assert.Equal("MES, MNQ", filter.TradeCriteriaLabel);
        Assert.Equal(filter, JournalFilter.FromQueryString(filter.ToQueryString()));
        Assert.Equal(JournalFilter.Parse("this-month", null, null, "short", "MNQ,MES"), JournalFilter.Parse("this-month", null, null, "short", "mes,mnq"));
        Assert.Equal("Short only · ES, MES +2", JournalFilter.Parse(null, null, null, "short", "NQ,ES,MNQ,MES").TradeCriteriaLabel);
        Assert.False(JournalFilter.Parse(null, null, null, null, " , ").IsActive);
        Assert.Equal(JournalFilter.MaxInstruments, JournalFilter.Parse(null, null, null, null, string.Join(",", Enumerable.Range(0, 80).Select(i => $"X{i}"))).Instruments.Count);
    }

    [Fact]
    public void Database_and_in_memory_filters_agree_on_instruments()
    {
        var directory = NewDirectory();
        try
        {
            var (database, journal) = CreateFixture(directory);
            Assert.Equal(new[] { "MES", "MNQ" }, database.GetTradeInstruments(journal.Id));

            AssertFilter(database, journal, JournalFilter.Parse(null, null, null, null, "MNQ"), expectedCount: 1, expectedNet: -5m);
            AssertFilter(database, journal, JournalFilter.Parse(null, null, null, null, "mes"), expectedCount: 4, expectedNet: 25m, expectedOpen: 1);
            AssertFilter(database, journal, JournalFilter.Parse(null, null, null, null, "MES,MNQ"), expectedCount: 5, expectedNet: 20m, expectedOpen: 1);
            AssertFilter(database, journal, JournalFilter.Parse(null, null, null, "short", "MNQ"), expectedCount: 0, expectedNet: 0m);
            AssertFilter(database, journal, JournalFilter.Parse("custom", "2026-11-01", "2026-11-03", "long", "MES"), expectedCount: 1, expectedNet: 5m);
            AssertFilter(database, journal, JournalFilter.Parse(null, null, null, null, "CL"), expectedCount: 0, expectedNet: 0m);

            // Review hides the day's other instruments the same way it hides the other direction.
            var reviews = new TradeReviewService(database);
            var mesOnly = JournalFilter.Parse(null, null, null, null, "MES").Scope(NewYork);
            var nov2 = reviews.GetDay(journal.Id, new DateOnly(2026, 11, 2), mesOnly);
            Assert.Empty(nov2.CompletedTrades);
            Assert.Equal(1, nov2.HiddenTradeCount);
            Assert.Equal(new DateOnly(2026, 11, 3), reviews.GetDay(journal.Id, new DateOnly(2026, 11, 1), mesOnly).NextDate);

            var saved = database.SaveFilter(journal.Id, "Micros NQ", JournalFilter.Parse(null, null, null, null, "MNQ"));
            Assert.Equal("MNQ", database.GetSavedFilters(journal.Id).Single(item => item.Id == saved.Id).Filter.Instrument);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Url_instruments_from_repeated_or_comma_values_are_read_and_written()
    {
        var journal = new Journal { Id = Guid.NewGuid(), TimeZone = NewYork };
        var repeated = new DefaultHttpContext();
        repeated.Request.QueryString = new QueryString("?period=all&side=all&instrument=mnq&instrument=MES");
        Assert.Equal("MES,MNQ", JournalFilterRequest.Resolve(repeated, journal).Filter.Instrument);

        var alone = new DefaultHttpContext();
        alone.Request.QueryString = new QueryString("?instrument=MES");
        Assert.Equal("MES", JournalFilterRequest.Resolve(alone, journal).Filter.Instrument);

        var context = new DefaultHttpContext();
        context.Request.Path = "/journal/x/trades";
        context.Request.QueryString = new QueryString("?instrument=MES&side=long");
        Assert.Equal("/journal/x/trades?period=all&side=long&instrument=MES,MNQ", JournalFilterRequest.ApplyUrl(context.Request, JournalFilter.Parse(null, null, null, "long", "MNQ,MES")));
        Assert.Equal("/journal/x/trades?period=all&side=all", JournalFilterRequest.ClearUrl(context.Request));
        Assert.Equal("/journal/x/trades?period=all&side=long&instrument=MES", JournalFilterRequest.ClearDatesUrl(context.Request, JournalFilter.Parse("this-year", null, null, "long", "MES")));
    }

    [Fact]
    public void Review_navigation_stays_inside_the_filter_and_collapses_the_other_direction()
    {
        var directory = NewDirectory();
        try
        {
            var (database, journal) = CreateFixture(directory);
            var reviews = new TradeReviewService(database);
            var longOnly = JournalFilter.Parse(null, null, null, "long").Scope(NewYork);

            var nov1 = reviews.GetDay(journal.Id, new DateOnly(2026, 11, 1), longOnly);
            Assert.Empty(nov1.CompletedTrades);
            Assert.Equal(1, nov1.HiddenTradeCount);
            Assert.False(nov1.ShowingHiddenTrades);
            Assert.Equal(new DateOnly(2026, 10, 30), nov1.PreviousDate);
            Assert.Equal(new DateOnly(2026, 11, 2), nov1.NextDate);

            // Nov 2 steps back to Oct 30, skipping the short-only Nov 1.
            Assert.Equal(new DateOnly(2026, 10, 30), reviews.GetDay(journal.Id, new DateOnly(2026, 11, 2), longOnly).PreviousDate);

            var shortKey = database.GetAllTrades(journal.Id).Single(trade => trade.Direction == "Short" && trade.Status == "closed").ReviewKey;
            var linked = reviews.GetDay(journal.Id, new DateOnly(2026, 11, 1), longOnly, focusReviewKey: shortKey);
            Assert.True(linked.ShowingHiddenTrades);
            Assert.Single(linked.CompletedTrades);

            var november = JournalFilter.Parse("custom", "2026-11-01", "2026-11-03", null).Scope(NewYork);
            var outside = reviews.GetDay(journal.Id, new DateOnly(2026, 10, 30), november);
            Assert.True(outside.OutsideFilterDates);
            Assert.Null(outside.PreviousDate);
            Assert.Equal(new DateOnly(2026, 11, 1), outside.NextDate);
            Assert.Equal(new DateOnly(2026, 11, 3), reviews.GetDefaultDate(journal.Id, november));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void Url_filter_is_remembered_and_cookie_is_used_without_one()
    {
        var journal = new Journal { Id = Guid.NewGuid(), TimeZone = NewYork };
        var withQuery = new DefaultHttpContext();
        withQuery.Request.QueryString = new QueryString("?period=last-month&side=short");
        var scope = JournalFilterRequest.Resolve(withQuery, journal);
        Assert.Equal("last-month", scope.Filter.Period);
        var setCookie = withQuery.Response.Headers.SetCookie.ToString();
        Assert.Contains(JournalFilterRequest.CookieName(journal.Id), setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);

        var fromCookie = new DefaultHttpContext();
        fromCookie.Request.Headers.Cookie = $"{JournalFilterRequest.CookieName(journal.Id)}={Uri.EscapeDataString("period=last-month&side=short")}";
        var remembered = JournalFilterRequest.Resolve(fromCookie, journal);
        Assert.Equal("short", remembered.Filter.Side);
        Assert.False(JournalFilterRequest.Current(fromCookie, journal)!.FromUrl);
        Assert.Empty(fromCookie.Response.Headers.SetCookie.ToString());

        // An explicit "all" in the URL wins over the cookie and forgets it.
        var cleared = new DefaultHttpContext();
        cleared.Request.Headers.Cookie = fromCookie.Request.Headers.Cookie;
        cleared.Request.QueryString = new QueryString("?period=all&side=all");
        Assert.False(JournalFilterRequest.Resolve(cleared, journal).IsActive);
        Assert.Contains("expires=Thu, 01 Jan 1970", cleared.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);

        // Another journal's cookie doesn't leak.
        var other = new Journal { Id = Guid.NewGuid(), TimeZone = NewYork };
        Assert.False(JournalFilterRequest.Resolve(fromCookie, other).IsActive);
    }

    [Fact]
    public void Saved_filters_round_trip_replace_by_name_and_stay_in_their_journal()
    {
        var directory = NewDirectory();
        try
        {
            var (database, journal) = CreateFixture(directory);
            var other = database.CreateJournal("Sim", "sim", string.Empty, NewYork, "USD", "flat_to_flat");

            var shorts = database.SaveFilter(journal.Id, "  Q4   shorts ", JournalFilter.Parse("custom", "2026-10-01", "2026-12-31", "short"));
            Assert.Equal("Q4 shorts", shorts.Name);
            database.SaveFilter(journal.Id, "month", JournalFilter.Parse("this-month", null, null, null));

            var saved = database.GetSavedFilters(journal.Id);
            Assert.Equal(new[] { "month", "Q4 shorts" }, saved.Select(item => item.Name));
            Assert.Equal(JournalFilter.Parse("custom", "2026-10-01", "2026-12-31", "short"), saved[1].Filter);
            // A preset is kept by name, not as the dates it meant when saved.
            Assert.Equal("this-month", saved[0].Filter.Period);
            Assert.Null(saved[0].Filter.CustomFrom);
            Assert.Equal("This month · All directions", saved[0].Filter.Describe());
            Assert.Equal("Oct 1 – Dec 31, 2026 · Short only", saved[1].Filter.Describe());

            // Saving under an existing name (any case) replaces it.
            var replaced = database.SaveFilter(journal.Id, "q4 SHORTS", JournalFilter.Parse("this-quarter", null, null, "short"));
            Assert.Equal(shorts.Id, replaced.Id);
            saved = database.GetSavedFilters(journal.Id);
            Assert.Equal(2, saved.Count);
            Assert.Equal("this-quarter", saved.Single(item => item.Id == shorts.Id).Filter.Period);

            Assert.Empty(database.GetSavedFilters(other.Id));
            Assert.False(database.DeleteSavedFilter(other.Id, shorts.Id));
            Assert.True(database.DeleteSavedFilter(journal.Id, shorts.Id));
            Assert.Single(database.GetSavedFilters(journal.Id));

            Assert.Throws<InvalidOperationException>(() => database.SaveFilter(journal.Id, "Everything", JournalFilter.None));
            Assert.Throws<InvalidOperationException>(() => database.SaveFilter(journal.Id, "   ", JournalFilter.Parse("this-year", null, null, null)));
            Assert.Throws<InvalidOperationException>(() => database.SaveFilter(journal.Id, new string('x', TradeFoundryDb.SavedFilterNameMaxLength + 1), JournalFilter.Parse("this-year", null, null, null)));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void Apply_url_writes_period_and_direction_and_keeps_page_values()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/journal/x/trades";
        context.Request.QueryString = new QueryString("?symbol=MES&period=this-year&side=long&pageNumber=3");
        Assert.Equal("/journal/x/trades?symbol=MES&period=last-month&side=all", JournalFilterRequest.ApplyUrl(context.Request, JournalFilter.Parse("last-month", null, null, null)));
        Assert.Equal("/journal/x/trades?symbol=MES&period=custom&from=2026-10-01&to=2026-10-31&side=short",
            JournalFilterRequest.ApplyUrl(context.Request, JournalFilter.Parse("custom", "2026-10-01", "2026-10-31", "short")));
        Assert.Equal("/journal/x/trades?symbol=MES&period=all&side=long", JournalFilterRequest.ClearDatesUrl(context.Request, JournalFilter.Parse("this-month", null, null, "long")));
    }

    [Fact]
    public void ApplyToOrders_keeps_only_events_inside_a_same_symbol_trade_window()
    {
        var scope = JournalFilter.Parse("custom", "2026-11-01", "2026-11-30", null).Scope(NewYork);
        Assert.True(scope.IsActive);
        static DateTimeOffset At(int hour, int minute) => new(2026, 11, 2, hour, minute, 0, TimeSpan.Zero);
        static Trade Trade(string symbol, DateTimeOffset entry, DateTimeOffset exit) => new() { Symbol = symbol, EntryUtc = entry, ExitUtc = exit };
        var trades = new[]
        {
            Trade("MES", At(15, 0), At(16, 0)),
            Trade("MES", At(15, 30), At(16, 45)), // overlaps the first window and bridges to the next
            Trade("MES", At(16, 30), At(17, 0)),
            Trade("MNQ", At(18, 0), At(19, 0))
        };
        static OrderLifecycleEvent Order(string key, string symbol, DateTimeOffset at) => new("SIM", symbol, key, key, at, 0, "Filled", string.Empty);
        var orders = new[]
        {
            Order("window-start", "MES", At(14, 59)),
            Order("window-end", "MES", At(17, 1)),
            Order("merged-gap", "mes", At(16, 15)),
            Order("after-window", "MES", At(17, 15)),
            Order("wrong-symbol", "MNQ", At(16, 35)),
            Order("blank-in-window", string.Empty, At(18, 30)),
            Order("blank-outside", string.Empty, At(17, 15))
        };

        var kept = scope.ApplyToOrders(orders, trades).Select(order => order.SourceKey).ToArray();

        Assert.Equal(["window-start", "window-end", "merged-gap", "blank-in-window"], kept);
    }

    private static void AssertFilter(TradeFoundryDb database, Journal journal, JournalFilter filter, int expectedCount, decimal expectedNet, int expectedOpen = 0)
    {
        var scope = filter.Scope(journal.TimeZone, new DateOnly(2026, 11, 11));
        var inMemory = scope.Apply(database.GetAllTrades(journal.Id));
        Assert.Equal(expectedCount, inMemory.Count);
        Assert.Equal(expectedNet, inMemory.Where(trade => trade.Status == "closed").Sum(trade => trade.NetPnl));

        var overview = database.GetOverview(journal.Id, filter);
        Assert.Equal(expectedCount - expectedOpen, overview.ClosedTradeCount);
        Assert.Equal(expectedOpen, overview.OpenTradeCount);
        Assert.Equal(expectedNet, overview.Equity.LastOrDefault()?.CumulativePnl ?? 0m);

        var ledger = database.GetTrades(new TradeQuery { JournalId = journal.Id, Scope = scope.IsActive ? scope : null });
        Assert.Equal(expectedCount, ledger.TotalCount);
    }

    private static (TradeFoundryDb Database, Journal Journal) CreateFixture(string directory)
    {
        var database = new TradeFoundryDb(Options.Create(new StorageOptions { DataDirectory = directory, DatabaseFileName = "journal.db" }));
        database.CreateOwner("Owner", "test-hash");
        var journal = database.CreateJournal("Live", "live", string.Empty, NewYork, "USD", "flat_to_flat");
        var parsed = new ParsedImport { SourceType = TradeFoundryConstants.SierraFills, SourceApplication = TradeFoundryConstants.SierraChart };
        var row = 0;
        void Fill(string side, decimal price, DateTimeOffset at, string instrument = "MES") => parsed.Records.Add(FillRecord($"fill-{++row}", side, price, at, row, instrument));
        static DateTimeOffset Utc(int month, int day, int hour, int minute = 0, int second = 0) => new(2026, month, day, hour, minute, second, TimeSpan.Zero);

        Fill("Buy", 5000m, Utc(10, 30, 14)); Fill("Sell", 5002m, Utc(10, 30, 15));               // Long +10, Oct 30
        Fill("Sell", 5005m, Utc(10, 31, 19)); Fill("Buy", 5003m, Utc(11, 1, 15));                // Short +10, overnight, exits Nov 1 (after the DST change)
        Fill("Buy", 5000m, Utc(11, 2, 15), "MNQ"); Fill("Sell", 4999m, Utc(11, 2, 16), "MNQ");   // Long -5, Nov 2, the only MNQ trade
        Fill("Buy", 5000m, Utc(11, 4, 4)); Fill("Sell", 5001m, Utc(11, 4, 4, 59, 30));           // Long +5, Nov 3 23:59 local
        Fill("Sell", 5000m, Utc(11, 5, 15));                                                      // Open short, Nov 5
        database.CommitImport(journal.Id, "fixture.txt", parsed, "flat_to_flat", "source");
        return (database, database.GetJournal(journal.Id)!);
    }

    private static ParsedRecord FillRecord(string sourceKey, string side, decimal price, DateTimeOffset timestamp, int row, string instrument) => new()
    {
        SourceType = TradeFoundryConstants.SierraFills,
        SourceKey = sourceKey,
        RowNumber = row,
        PayloadJson = "{}",
        Fill = new FillDraft
        {
            SourceType = TradeFoundryConstants.SierraFills, SourceKey = sourceKey, EventUtc = timestamp,
            SourceTimeText = timestamp.ToString("O"), Symbol = $"{instrument}Z26", Instrument = instrument, Account = "SIM",
            Side = side, Quantity = 1, Price = price, Fees = 0m, RowNumber = row, PointValue = 5m, TickSize = .25m
        }
    };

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
