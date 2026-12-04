using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class TradeReviewTests
{
    [Fact]
    public void RichReviewNotesPreserveFormattingRemainSearchableAndClearCleanly()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", "", "UTC", "USD", "flat_to_flat");
            ImportRoundTrip(database, journal.Id);
            var trade = Assert.Single(database.GetAllTrades(journal.Id));
            var content = new string('x', 4500);
            var richNote = """{"root":{"type":"root","children":[{"type":"paragraph","children":[{"type":"text","text":"EMA ","format":1},{"type":"text","text":"pullback 100% "},{"type":"text","text":"CONTENT"}]}]}}""".Replace("CONTENT", content);
            var saved = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch { ReviewNote = richNote });
            Assert.Equal(richNote, saved.Annotation.ReviewNote);
            Assert.True(saved.Annotation.HasContent);
            var hit = Assert.Single(database.SearchTradeReviewNotes(journal.Id, "EMA pullback"));
            Assert.Contains("EMA pullback 100%", hit.SearchText);
            Assert.DoesNotContain("children", hit.SearchText);
            Assert.Empty(database.SearchTradeReviewNotes(journal.Id, "paragraph"));
            var cleared = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch { ExpectedRevision = saved.Annotation.Revision, ReviewNote = """{"root":{"children":[{"type":"paragraph","children":[]}]}}""" });
            Assert.Empty(cleared.Annotation.ReviewNote);
            Assert.False(cleared.Annotation.HasContent);
            Assert.Throws<ArgumentException>(() => database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch { ExpectedRevision = cleared.Annotation.Revision, ReviewNote = new string('x', 64001) }));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void AutosaveReturnsRefreshedSummaryForFeeOverridesAndClearing()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", "", "UTC", "USD", "flat_to_flat");
            ImportRoundTrip(database, journal.Id);
            var trade = Assert.Single(database.GetAllTrades(journal.Id));
            var model = new TradeFoundry.Pages.ReviewModel(new TradeReviewService(database), database)
            {
                JournalId = journal.Id,
                PageContext = new Microsoft.AspNetCore.Mvc.RazorPages.PageContext
                {
                    HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
                },
                Edit = new TradeReviewPatch { AllInCommission = 10m }
            };
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            var result = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(model.OnPostAutosave(trade.ReviewKey, 0, new DateOnly(2026, 9, 10)));
            var payload = System.Text.Json.JsonSerializer.SerializeToElement(result.Value, options);
            Assert.Equal(1, payload.GetProperty("day").GetProperty("reviewedCount").GetInt32());
            Assert.Equal(-5m, payload.GetProperty("day").GetProperty("realizedNetPnl").GetDecimal());
            Assert.Equal(5m, payload.GetProperty("day").GetProperty("realizedDrawdown").GetDecimal());
            var revision = payload.GetProperty("revision").GetInt32();
            model.Edit = new TradeReviewPatch();
            result = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(model.OnPostAutosave(trade.ReviewKey, revision, new DateOnly(2026, 9, 10)));
            payload = System.Text.Json.JsonSerializer.SerializeToElement(result.Value, options);
            Assert.Equal(0, payload.GetProperty("day").GetProperty("reviewedCount").GetInt32());
            Assert.Equal(5m, payload.GetProperty("day").GetProperty("realizedNetPnl").GetDecimal());
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void ReviewDomIdsPreserveTradeKeysAndKeepTradePanelsDistinct()
    {
        var model = new TradeFoundry.Pages.ReviewModel(null!, null!);

        Assert.Equal("review-tfrk_first-trade", model.DomId("tfrk_first-trade"));
        Assert.Equal("review-tfrk_second-trade", model.DomId("tfrk_second-trade"));
        Assert.NotEqual(model.DomId("tfrk_first-trade"), model.DomId("tfrk_second-trade"));
        Assert.Equal("review-tfrk_ab", model.DomId("tfrk_a[]<> b"));
    }

    [Fact]
    public void LexicalPlainTextExtractsReadableContentAndKeepsPlainTextEntriesSearchable()
    {
        var state = """{"root":{"children":[{"type":"paragraph","children":[{"type":"text","text":"Overnight ES breakout"}]},{"type":"paragraph","children":[{"type":"text","text":"Risk stays at 100%."}]}]}}""";

        Assert.Equal("Overnight ES breakout Risk stays at 100%.", LexicalPlainText.Extract(state));
        Assert.Equal("Overnight ES breakoutRisk stays at 100%.", LexicalPlainText.ExtractVisibleText(state));
        Assert.Equal("Older plain text stays searchable.", LexicalPlainText.Extract("Older plain text stays searchable."));
    }

    [Fact]
    public void DailyJournalSearchIndexesLexicalTextBackfillsExistingRowsAndStaysJournalScoped()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var live = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var paper = database.CreateJournal("Paper", "paper", string.Empty, "UTC", "USD", "flat_to_flat");
            var date = new DateOnly(2026, 9, 12);
            var state = """{"root":{"children":[{"type":"paragraph","children":[{"type":"text","text":"Overnight ES breakout"}]},{"type":"paragraph","children":[{"type":"text","text":"Risk plan is 100% defined."}]}]}}""";

            Assert.True(database.SaveDailyJournal(live.Id, date, state, 0).Saved);
            Assert.True(database.SaveDailyJournal(paper.Id, date, "Paper-only breakout note.", 0).Saved);
            Assert.Single(database.SearchDailyJournalEntries(live.Id, "breakout"));
            Assert.Single(database.SearchDailyJournalEntries(live.Id, "100%"));
            Assert.Empty(database.SearchDailyJournalEntries(live.Id, "paper-only"));
            Assert.Single(database.SearchDailyJournalEntries(paper.Id, "paper-only"));

            using (var connection = new SqliteConnection($"Data Source={database.DatabasePath}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE daily_review_journals SET search_text = NULL WHERE journal_id = $journal";
                command.Parameters.AddWithValue("$journal", live.Id.ToString("D"));
                command.ExecuteNonQuery();
            }

            var reopened = CreateDatabase(directory);
            Assert.Single(reopened.SearchDailyJournalEntries(live.Id, "breakout"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void TradeReviewNoteSearchMatchesLiteralWildcardsAndDoesNotCrossJournals()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var live = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var paper = database.CreateJournal("Paper", "paper", string.Empty, "UTC", "USD", "flat_to_flat");
            ImportRoundTrip(database, live.Id);
            var trade = Assert.Single(database.GetAllTrades(live.Id));
            database.SaveTradeReview(live.Id, trade.ReviewKey, new TradeReviewPatch
            {
                ReviewNote = "EMA pullback confirmed; target was 100% planned.",
                Setup = "Opening range",
                TagIds = TestTags.Ids(database, live.Id, "trend", "pullback"),
                ExpectedRevision = 0
            });

            var matches = Assert.Single(database.SearchTradeReviewNotes(live.Id, "ema pullback"));
            Assert.Equal(trade.ReviewKey, matches.ReviewKey);
            Assert.Contains("EMA pullback", matches.SearchText);
            Assert.Single(database.SearchTradeReviewNotes(live.Id, "100%"));
            Assert.Empty(database.SearchTradeReviewNotes(paper.Id, "ema"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void PaletteNoteSearchAppliesRequestedAndHardResultLimits()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var firstDate = new DateOnly(2026, 1, 1);
            for (var index = 0; index < 12; index++)
                Assert.True(database.SaveDailyJournal(journal.Id, firstDate.AddDays(index), $"limit marker day {index}", 0).Saved);

            var parsed = new ParsedImport
            {
                SourceType = TradeFoundryConstants.SierraFills,
                SourceApplication = TradeFoundryConstants.SierraChart
            };
            var row = 1;
            for (var index = 0; index < 12; index++)
            {
                var entry = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero).AddDays(index);
                parsed.Records.Add(FillRecord($"entry-{index}", "Buy", 5000m, entry, row++));
                parsed.Records.Add(FillRecord($"exit-{index}", "Sell", 5001m, entry.AddHours(1), row++));
            }
            database.CommitImport(journal.Id, "many-trades.csv", parsed, "flat_to_flat", "source");
            foreach (var trade in database.GetAllTrades(journal.Id))
            {
                database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch
                {
                    ReviewNote = "limit marker trade",
                    ExpectedRevision = 0
                });
            }

            Assert.Equal(3, database.SearchDailyJournalEntries(journal.Id, "limit marker", 3).Count);
            Assert.Equal(10, database.SearchDailyJournalEntries(journal.Id, "limit marker", 100).Count);
            Assert.Equal(3, database.SearchTradeReviewNotes(journal.Id, "limit marker", 3).Count);
            Assert.Equal(10, database.SearchTradeReviewNotes(journal.Id, "limit marker", 100).Count);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void MaeTargetsPersistPerJournalAndCanBeClearedWithoutTouchingAnotherJournal()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var live = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var paper = database.CreateJournal("Paper", "paper", string.Empty, "UTC", "USD", "flat_to_flat");

            database.SaveMaeTargetSettings(live.Id, 50m, new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["MESZ26_FUT_CME"] = 35m });

            var liveTargets = database.GetMaeTargetSettings(live.Id);
            Assert.Equal(50m, liveTargets.DefaultPerContract);
            Assert.Equal(35m, liveTargets.Resolve("MES"));
            Assert.Null(database.GetMaeTargetSettings(paper.Id).DefaultPerContract);
            Assert.Empty(database.GetMaeTargetSettings(paper.Id).InstrumentTargets);

            database.SaveMaeTargetSettings(live.Id, null, new Dictionary<string, decimal>());

            Assert.Null(database.GetMaeTargetSettings(live.Id).DefaultPerContract);
            Assert.Empty(database.GetMaeTargetSettings(live.Id).InstrumentTargets);
            Assert.Null(database.GetMaeTargetSettings(paper.Id).DefaultPerContract);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void DailyAggregationUsesExitDateForCompletedAndEntryDateForOpen()
    {
        var trades = new[]
        {
            new Trade
            {
                Id = Guid.NewGuid(), EntryUtc = new DateTimeOffset(2026, 9, 10, 3, 30, 0, TimeSpan.Zero),
                ExitUtc = new DateTimeOffset(2026, 9, 10, 4, 30, 0, TimeSpan.Zero), Status = "closed", NetPnl = 12m, Sequence = 1
            },
            new Trade
            {
                Id = Guid.NewGuid(), EntryUtc = new DateTimeOffset(2026, 9, 11, 5, 30, 0, TimeSpan.Zero),
                Status = "open", NetPnl = 0m, Sequence = 2
            }
        };

        var days = DailyTradeAggregation.Build(trades, "America/New_York");

        Assert.Equal(2, days.Count);
        Assert.Equal(new DateOnly(2026, 9, 10), days[0].Date);
        Assert.Single(days[0].CompletedTrades);
        Assert.Equal(new DateOnly(2026, 9, 11), days[1].Date);
        Assert.Single(days[1].OpenTrades);
        Assert.Equal(12m, days[0].RealizedNetPnl);
    }

    [Fact]
    public void DailyJournalFeedMergesTradingDaysWithJournalOnlyDaysAndPagesInDateOrder()
    {
        var journalId = Guid.NewGuid();
        var today = new DateOnly(2026, 10, 10);
        var tradeDays = new[]
        {
            new DailyTradeSummary
            {
                Date = new DateOnly(2026, 10, 9),
                CompletedTrades = new[] { new Trade { NetPnl = 125.50m, Status = "closed" } }
            },
            new DailyTradeSummary
            {
                Date = new DateOnly(2026, 10, 7),
                OpenTrades = new[] { new Trade { Status = "open" } }
            },
            new DailyTradeSummary
            {
                Date = new DateOnly(2026, 10, 5),
                CompletedTrades = new[] { new Trade { NetPnl = -25m, Status = "closed" } }
            }
        };
        var journalEntries = new[]
        {
            new DailyJournalEntry { JournalId = journalId, Date = new DateOnly(2026, 10, 8), Text = "A journal-only day." },
            new DailyJournalEntry { JournalId = journalId, Date = new DateOnly(2026, 10, 7), Text = "Trade day note." },
            new DailyJournalEntry { JournalId = journalId, Date = new DateOnly(2026, 10, 1), Text = "An older journal-only day." }
        };

        var firstPage = DailyJournalFeedBuilder.Build(journalId, today, null, 2, tradeDays, journalEntries);
        Assert.Collection(firstPage.Days,
            day =>
            {
                Assert.Equal(new DateOnly(2026, 10, 9), day.Entry.Date);
                Assert.Equal(1, day.Trading?.TotalTradeCount);
                Assert.Equal(125.50m, day.Trading?.RealizedNetPnl);
                Assert.Empty(day.Entry.Text);
            },
            day =>
            {
                Assert.Equal(new DateOnly(2026, 10, 8), day.Entry.Date);
                Assert.Null(day.Trading);
                Assert.Equal("A journal-only day.", day.Entry.Text);
            });
        Assert.True(firstPage.HasMore);
        Assert.Equal(new DateOnly(2026, 10, 8), firstPage.NextBefore);

        var secondPage = DailyJournalFeedBuilder.Build(journalId, today, firstPage.NextBefore, 2, tradeDays, journalEntries);
        Assert.Collection(secondPage.Days,
            day =>
            {
                Assert.Equal(new DateOnly(2026, 10, 7), day.Entry.Date);
                Assert.Equal("Trade day note.", day.Entry.Text);
                Assert.Equal(1, day.Trading?.TotalTradeCount);
                Assert.Equal(0m, day.Trading?.RealizedNetPnl);
            },
            day =>
            {
                Assert.Equal(new DateOnly(2026, 10, 5), day.Entry.Date);
                Assert.Equal(-25m, day.Trading?.RealizedNetPnl);
            });
        Assert.True(secondPage.HasMore);

        var lastPage = DailyJournalFeedBuilder.Build(journalId, today, secondPage.NextBefore, 2, tradeDays, journalEntries);
        Assert.Equal(new DateOnly(2026, 10, 1), Assert.Single(lastPage.Days).Entry.Date);
        Assert.False(lastPage.HasMore);
    }

    [Fact]
    public void DailyAggregationSumsGrossPointsAndSelectsHighestPositionMaeCurrencyAcrossMixedPositionSizes()
    {
        var trades = new[]
        {
            new Trade
            {
                Id = Guid.NewGuid(), EntryUtc = new DateTimeOffset(2026, 9, 25, 13, 30, 0, TimeSpan.Zero),
                ExitUtc = new DateTimeOffset(2026, 9, 25, 13, 35, 0, TimeSpan.Zero), Status = "closed",
                GrossPoints = -15m, AveragePoints = -15m, NetPnl = -75.98m, Quantity = 1, ClosedQuantity = 1, PointValue = 5m, MaePoints = 15m, Sequence = 1
            },
            new Trade
            {
                Id = Guid.NewGuid(), EntryUtc = new DateTimeOffset(2026, 9, 25, 13, 40, 0, TimeSpan.Zero),
                ExitUtc = new DateTimeOffset(2026, 9, 25, 14, 0, 0, TimeSpan.Zero), Status = "closed",
                GrossPoints = 29.25m, AveragePoints = 14.625m, NetPnl = 144.29m, Quantity = 2, ClosedQuantity = 2, PointValue = 5m, MaePoints = 16.125m, Sequence = 2
            }
        };

        var day = Assert.Single(DailyTradeAggregation.Build(trades, "America/New_York"));

        Assert.Equal(68.31m, day.RealizedNetPnl);
        Assert.Equal(14.25m, day.RealizedGrossPoints);
        Assert.Equal(161.25m, day.RealizedMaeCurrency);
    }

    [Fact]
    public async Task ReviewAnnotationsAreRevisionCheckedAndAttachmentsStayOutsideEvidence()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var import = ImportRoundTrip(database, journal.Id);
            var trade = Assert.Single(database.GetAllTrades(journal.Id));
            var evidenceBefore = EvidenceCounts(database);

            var first = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch
            {
                ReviewNote = "First pass",
                Setup = "Opening range",
                TagIds = TestTags.Ids(database, journal.Id, "planned", "planned", "clean"),
                ProcessRating = 4,
                ExpectedRevision = 0,
                Reason = "Initial review"
            });

            Assert.True(first.Saved);
            Assert.Equal(1, first.Annotation.Revision);
            Assert.Equal(["planned", "clean"], first.Annotation.Tags);
            Assert.Equal(evidenceBefore, EvidenceCounts(database));

            var conflict = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch
            {
                ReviewNote = "Stale write",
                ExpectedRevision = 0
            });
            Assert.True(conflict.Conflict);
            Assert.Equal("First pass", conflict.Annotation.ReviewNote);

            var second = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch
            {
                ReviewNote = "Second pass",
                ExpectedRevision = 1,
                Reason = "Refined review"
            });
            Assert.True(second.Saved);

            var reverted = database.RevertTradeReview(journal.Id, trade.ReviewKey, 2, 1);
            Assert.True(reverted.Saved);
            Assert.Equal("First pass", reverted.Annotation.ReviewNote);
            Assert.Equal(3, reverted.Annotation.Revision);

            var history = database.GetTradeReviewHistory(journal.Id, trade.ReviewKey);
            Assert.Contains(history, entry => entry.Action == "saved");
            Assert.Contains(history, entry => entry.Action == "conflict");
            Assert.Contains(history, entry => entry.Action == "reverted");

            var reviewService = new TradeReviewService(database);
            await using (var screenshot = new MemoryStream(PngSignature()))
            {
                var attachment = await reviewService.SaveAttachmentAsync(journal.Id, trade.ReviewKey, screenshot, "chart.png", "image/png", screenshot.Length, "Entry and exit context");
                Assert.Equal("Entry and exit context", attachment.Caption);
                Assert.Equal("Entry and exit context", Assert.Single(reviewService.GetAttachments(journal.Id, trade.ReviewKey)).Caption);
                Assert.Single(reviewService.GetAttachments(journal.Id, trade.ReviewKey));
                Assert.NotNull(reviewService.GetAttachmentPath(journal.Id, attachment));
                var updatedAttachment = reviewService.UpdateAttachmentCaption(journal.Id, trade.ReviewKey, attachment.Id, "  Updated context  ");
                Assert.NotNull(updatedAttachment);
                Assert.Equal("Updated context", updatedAttachment!.Caption);
                Assert.Equal("Updated context", Assert.Single(reviewService.GetAttachments(journal.Id, trade.ReviewKey)).Caption);
                Assert.True(reviewService.RemoveAttachment(journal.Id, attachment.Id));
                Assert.Empty(reviewService.GetAttachments(journal.Id, trade.ReviewKey));
            }

            database.RemoveImportBatch(import.Batch.Id);
            var removed = database.GetTradeReview(journal.Id, trade.ReviewKey);
            Assert.NotNull(removed);
            Assert.False(removed!.HasContent);
            Assert.Contains(database.GetTradeReviewHistory(journal.Id, trade.ReviewKey), entry => entry.Action == "source_removed");

            ImportRoundTrip(database, journal.Id);
            var reimported = database.GetTradeReview(journal.Id, trade.ReviewKey);
            Assert.NotNull(reimported);
            Assert.False(reimported!.HasContent);
            Assert.Equal(evidenceBefore, EvidenceCounts(database));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LedgerExposesReviewIndicatorsAndDailyJournalIsRevisionChecked()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            ImportRoundTrip(database, journal.Id);
            var trade = Assert.Single(database.GetAllTrades(journal.Id));

            database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch { ReviewNote = "Reviewed", ExpectedRevision = 0 });
            var noteOnly = Assert.Single(database.GetTrades(new TradeQuery { JournalId = journal.Id }).Items);
            Assert.True(noteOnly.HasReviewNotes);
            Assert.False(noteOnly.HasReviewImages);

            var reviews = new TradeReviewService(database);
            await using (var image = new MemoryStream(PngSignature()))
                await reviews.SaveAttachmentAsync(journal.Id, trade.ReviewKey, image, "chart.png", "image/png", image.Length);

            var withImage = Assert.Single(database.GetTrades(new TradeQuery { JournalId = journal.Id }).Items);
            Assert.True(withImage.HasReviewNotes);
            Assert.True(withImage.HasReviewImages);

            var date = new DateOnly(2026, 9, 12);
            var empty = database.GetDailyJournal(journal.Id, date);
            Assert.Equal(0, empty.Revision);
            var saved = database.SaveDailyJournal(journal.Id, date, "Market was quiet.", empty.Revision);
            Assert.True(saved.Saved);
            Assert.Equal(1, saved.Entry.Revision);
            Assert.Equal("Market was quiet.", reviews.GetDay(journal.Id, date).DailyJournal.Text);

            Assert.Contains(date, database.GetDailyJournalEntryDates(journal.Id, [date, date, date.AddDays(1)]));
            Assert.Empty(database.GetDailyJournalEntryDates(journal.Id, [date.AddDays(1)]));
            var otherJournal = database.CreateJournal("Paper", "paper", string.Empty, "UTC", "USD", "flat_to_flat");
            Assert.Empty(database.GetDailyJournalEntryDates(otherJournal.Id, [date]));
            database.SaveDailyJournal(journal.Id, date.AddDays(1), "{\"root\":{\"type\":\"root\",\"children\":[{\"type\":\"paragraph\",\"children\":[]}]}}", 0);
            Assert.Empty(database.GetDailyJournalEntryDates(journal.Id, [date.AddDays(1)]));

            var conflict = database.SaveDailyJournal(journal.Id, date, "Stale", expectedRevision: 0);
            Assert.True(conflict.Conflict);
            Assert.Equal("Market was quiet.", conflict.Entry.Text);
            database.SaveDailyJournal(journal.Id, date, string.Empty, saved.Entry.Revision);
            Assert.Empty(database.GetDailyJournalEntryDates(journal.Id, [date]));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void DailyRatingIsRevisionedClearableAndValidated()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", "", "UTC", "USD", "flat_to_flat");
            var other = database.CreateJournal("Paper", "paper", "", "UTC", "USD", "flat_to_flat");
            var reviews = new TradeReviewService(database);
            var date = new DateOnly(2026, 11, 6);

            var empty = database.GetDailyRating(journal.Id, date);
            Assert.Equal(0, empty.Revision);
            Assert.False(empty.IsRated);
            Assert.Empty(database.GetDailyRatings(journal.Id));

            var saved = reviews.SaveDailyRating(journal.Id, date, 1, "  Sized up to 5 contracts.\r\nKept adding to losers.  ", empty.Revision);
            Assert.True(saved.Saved);
            Assert.Equal(1, saved.Rating.Revision);
            Assert.Equal(1, saved.Rating.Rating);
            Assert.True(saved.Rating.IsPoor);
            Assert.Equal("Sized up to 5 contracts.\nKept adding to losers.", saved.Rating.Description);
            Assert.Equal(1, reviews.GetDay(journal.Id, date).DailyRating.Rating);
            Assert.Equal(1, Assert.Single(database.GetDailyRatings(journal.Id)).Value.Rating);
            Assert.Empty(database.GetDailyRatings(other.Id));

            var conflict = database.SaveDailyRating(journal.Id, date, 5, "Stale window", expectedRevision: 0);
            Assert.True(conflict.Conflict);
            Assert.Equal(1, conflict.Rating.Rating);
            Assert.Equal(1, database.GetDailyRating(journal.Id, date).Revision);

            Assert.Throws<ArgumentException>(() => database.SaveDailyRating(journal.Id, date, 0, null, 1));
            Assert.Throws<ArgumentException>(() => database.SaveDailyRating(journal.Id, date, 6, null, 1));
            Assert.Throws<ArgumentException>(() => database.SaveDailyRating(journal.Id, date, null, "A reason without a rating", 1));
            Assert.Throws<ArgumentException>(() => database.SaveDailyRating(journal.Id, date, 3, new string('x', DailyRating.DescriptionMaxLength + 1), 1));

            var excellent = database.SaveDailyRating(journal.Id, date.AddDays(3), 5, string.Empty, 0);
            Assert.True(excellent.Rating.IsExcellent);
            Assert.Equal(2, database.GetDailyRatings(journal.Id).Count);

            var cleared = database.SaveDailyRating(journal.Id, date, null, null, saved.Rating.Revision);
            Assert.True(cleared.Saved);
            Assert.Equal(2, cleared.Rating.Revision);
            Assert.False(database.GetDailyRating(journal.Id, date).IsRated);
            Assert.Equal(date.AddDays(3), Assert.Single(database.GetDailyRatings(journal.Id)).Key);

            using var connection = new SqliteConnection($"Data Source={database.DatabasePath}");
            connection.Open();
            using var history = connection.CreateCommand();
            history.CommandText = "SELECT action FROM daily_review_rating_history WHERE journal_id = $journal AND review_date = '2026-11-06' ORDER BY rowid";
            history.Parameters.AddWithValue("$journal", journal.Id.ToString("D"));
            var actions = new List<string>();
            using (var reader = history.ExecuteReader())
                while (reader.Read()) actions.Add(reader.GetString(0));
            Assert.Equal(["saved", "conflict", "cleared"], actions);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void AllInCommissionOverrideReplacesDerivedFeeAcrossTradeReads()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var parsed = new ParsedImport { SourceType = TradeFoundryConstants.SierraFills, SourceApplication = TradeFoundryConstants.SierraChart };
            parsed.Records.Add(FillRecord("entry-key", "Buy", 5000m, new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero), 1, .50m));
            parsed.Records.Add(FillRecord("exit-key", "Sell", 5001m, new DateTimeOffset(2026, 9, 10, 13, 0, 0, TimeSpan.Zero), 2, .50m));
            database.CommitImport(journal.Id, "test.txt", parsed, "flat_to_flat", "source");

            var imported = Assert.Single(database.GetAllTrades(journal.Id));
            Assert.Equal(1.00m, imported.Fees);
            Assert.Equal(4.00m, imported.NetPnl);

            var saved = database.SaveTradeReview(journal.Id, imported.ReviewKey, new TradeReviewPatch
            {
                ExchangeFees = 1.00m,
                NfaFees = .50m,
                ClearingFees = .75m,
                AllInCommission = 2.25m,
                ExpectedRevision = 0,
                Reason = "Corrected all-in round-trip commission"
            });

            Assert.True(saved.Saved);
            Assert.Equal(2.25m, saved.Annotation.AllInCommission);
            Assert.Equal(1.00m, saved.Annotation.ExchangeFees);
            Assert.Equal(.50m, saved.Annotation.NfaFees);
            Assert.Equal(.75m, saved.Annotation.ClearingFees);
            Assert.Equal(2.25m, database.GetTradeReview(journal.Id, imported.ReviewKey)!.AllInCommission);

            var fromLedger = Assert.Single(database.GetTrades(new TradeQuery { JournalId = journal.Id, PageSize = 50 }).Items);
            var fromDetail = database.GetTrade(journal.Id, imported.Id)!;
            var fromOverview = database.GetOverview(journal.Id);
            Assert.Equal(2.25m, fromLedger.Fees);
            Assert.Equal(2.75m, fromLedger.NetPnl);
            Assert.Equal(2.25m, fromDetail.Fees);
            Assert.Equal(2.75m, fromDetail.NetPnl);
            Assert.Equal(2.25m, fromOverview.Fees);
            Assert.Equal(1.00m, fromDetail.ExchangeFees);
            Assert.Equal(.50m, fromDetail.NfaFees);
            Assert.Equal(.75m, fromDetail.ClearingFees);
            Assert.Equal(2.75m, fromOverview.NetPnl);
            Assert.Equal(2.75m, Assert.Single(fromOverview.DailyPnl).NetPnl);
            Assert.Equal(2.75m, Assert.Single(fromOverview.Equity).CumulativePnl);
            Assert.Contains(database.GetTradeReviewHistory(journal.Id, imported.ReviewKey), entry => entry.AfterJson.Contains("AllInCommission", StringComparison.Ordinal));

            database.RebuildFlatTrades(journal.Id, "flat_to_flat");
            var rebuilt = Assert.Single(database.GetAllTrades(journal.Id));
            Assert.Equal(imported.ReviewKey, rebuilt.ReviewKey);
            Assert.Equal(2.25m, rebuilt.Fees);
            Assert.Equal(2.75m, rebuilt.NetPnl);

            var cleared = database.SaveTradeReview(journal.Id, imported.ReviewKey, new TradeReviewPatch
            {
                ExpectedRevision = 1,
                Reason = "Use imported commission again"
            });
            Assert.True(cleared.Saved);
            Assert.Equal(1.00m, Assert.Single(database.GetAllTrades(journal.Id)).Fees);
            Assert.Equal(4.00m, Assert.Single(database.GetAllTrades(journal.Id)).NetPnl);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void InstrumentFeeBreakdownIsAggregatedAcrossFillsAndSnapshottedOnTradeEvidence()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var instrument = Assert.Single(database.GetInstruments(), item => item.Code == "MES");
            Assert.True(database.SaveInstrument(instrument.Id, "MES", null, .35m, .01m, .13m, 5m, .25m));

            var csv = string.Join('\n',
                "Activity Type,DateTime,Symbol,BuySell,Quantity,Fill Price",
                "Fills,2026-09-10 12:00:00,MESZ26,Buy,1,5000",
                "Fills,2026-09-10 13:00:00,MESZ26,Sell,1,5001");
            var parsed = new ImportService(database).Parse(csv, "sierra", "source", "UTC", configuration: database.GetInstrumentConfiguration());
            Assert.Equal(.35m, parsed.Records[0].Fill!.ExchangeFeePerContract);
            database.CommitImport(journal.Id, "mes.txt", parsed, "flat_to_flat", "source");

            var trade = Assert.Single(database.GetAllTrades(journal.Id));
            Assert.Equal(.70m, trade.ExchangeFees);
            Assert.Equal(.02m, trade.NfaFees);
            Assert.Equal(.26m, trade.ClearingFees);
            Assert.Equal(.98m, trade.Fees);
            Assert.Equal(4.02m, trade.NetPnl);
            var overview = database.GetOverview(journal.Id);
            Assert.Equal(.70m, overview.ExchangeFees);
            Assert.Equal(.02m, overview.NfaFees);
            Assert.Equal(.26m, overview.ClearingFees);
            Assert.Equal(.98m, overview.Fees);

            var componentOverride = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch
            {
                ExchangeFees = 1.10m,
                NfaFees = .03m,
                ClearingFees = .40m,
                ExpectedRevision = 0,
                Reason = "Corrected fee components"
            });
            Assert.True(componentOverride.Saved);
            var componentTrade = Assert.Single(database.GetAllTrades(journal.Id));
            Assert.Equal(1.10m, componentTrade.ExchangeFees);
            Assert.Equal(.03m, componentTrade.NfaFees);
            Assert.Equal(.40m, componentTrade.ClearingFees);
            Assert.Equal(1.53m, componentTrade.Fees);
            Assert.Equal(3.47m, componentTrade.NetPnl);

            var allInOverride = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch
            {
                ExchangeFees = 9m,
                NfaFees = 9m,
                ClearingFees = 9m,
                AllInCommission = 2m,
                ExpectedRevision = 1,
                Reason = "Use all-in correction"
            });
            Assert.True(allInOverride.Saved);
            var allInTrade = Assert.Single(database.GetAllTrades(journal.Id));
            Assert.Equal(2m, allInTrade.Fees);
            Assert.Equal(3m, allInTrade.NetPnl);

            Assert.True(database.SaveInstrument(instrument.Id, "MES", null, 1m, 2m, 3m, 5m, .25m));
            database.RebuildFlatTrades(journal.Id, "flat_to_flat");
            var rebuilt = Assert.Single(database.GetAllTrades(journal.Id));
            Assert.Equal(9m, rebuilt.ExchangeFees);
            Assert.Equal(9m, rebuilt.NfaFees);
            Assert.Equal(9m, rebuilt.ClearingFees);
            Assert.Equal(2m, rebuilt.Fees);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void SierraImportUsesEmbeddedMinuteTimeframeForDerivedTrade()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            var csv = string.Join('\n',
                "Activity Type,DateTime,Symbol,BuySell,Quantity,Fill Price,Order Action Source",
                "Fills,2026-09-10 12:00:00,MESZ26,Buy,1,5000,Chart Trade 5 min",
                "Fills,2026-09-10 13:00:00,MESZ26,Sell,1,5001,Chart Trade 5 min");

            var parsed = new ImportService(database).Parse(csv, "sierra", "source", "UTC");

            Assert.All(parsed.Records, record => Assert.Equal("5m", record.Fill?.SourceTimeframe));
            database.CommitImport(journal.Id, "sierra.csv", parsed, "flat_to_flat", "source");

            var trade = Assert.Single(database.GetAllTrades(journal.Id));
            Assert.Equal("5m", trade.SourceTimeframe);

            database.RebuildFlatTrades(journal.Id, "flat_to_flat");
            Assert.Equal("5m", Assert.Single(database.GetAllTrades(journal.Id)).SourceTimeframe);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void LedgerDailyJournalDateUsesJournalTimeZoneAndClosedOrOpenTimestamp()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "America/New_York", "USD", "flat_to_flat");
            var page = new TradeFoundry.Pages.TradesModel(database) { JournalId = journal.Id };
            page.OnGet();
            var entry = new DateTimeOffset(2026, 9, 10, 23, 0, 0, TimeSpan.Zero);
            var exit = new DateTimeOffset(2026, 9, 12, 1, 0, 0, TimeSpan.Zero);
            Assert.Equal(new DateOnly(2026, 9, 11), page.GetReviewDate(new Trade { EntryUtc = entry, ExitUtc = exit, Status = "closed" }));
            Assert.Equal(new DateOnly(2026, 9, 10), page.GetReviewDate(new Trade { EntryUtc = entry, ExitUtc = exit, Status = "open" }));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void EmotionalStateAndGradesAreRevisionedNormalizedAndValidated()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            ImportRoundTrip(database, journal.Id);
            var trade = Assert.Single(database.GetAllTrades(journal.Id));
            var evidenceBefore = EvidenceCounts(database);

            var first = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch
            {
                EmotionalState = " FOMO ",
                EntryGrade = "c",
                ManagementGrade = "B",
                ExitGrade = "a"
            });
            Assert.True(first.Saved);
            Assert.True(first.Annotation.HasContent);
            Assert.Equal("fomo", first.Annotation.EmotionalState);
            Assert.Equal(("C", "B", "A"), (first.Annotation.EntryGrade, first.Annotation.ManagementGrade, first.Annotation.ExitGrade));

            var read = database.GetTradeReview(journal.Id, trade.ReviewKey)!;
            Assert.Equal("fomo", read.EmotionalState);
            Assert.Equal("C", read.EntryGrade);
            Assert.Equal("A", database.GetTradeReviewAnnotations(journal.Id)[trade.ReviewKey].ExitGrade);

            Assert.Throws<ArgumentException>(() => database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch { ExpectedRevision = 1, EmotionalState = "ecstatic" }));
            Assert.Throws<ArgumentException>(() => database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch { ExpectedRevision = 1, ExitGrade = "F" }));

            var cleared = database.SaveTradeReview(journal.Id, trade.ReviewKey, new TradeReviewPatch { ExpectedRevision = 1 });
            Assert.Equal(string.Empty, cleared.Annotation.EmotionalState);
            Assert.False(cleared.Annotation.HasContent);

            var reverted = database.RevertTradeReview(journal.Id, trade.ReviewKey, cleared.Annotation.Revision, 1);
            Assert.Equal("fomo", reverted.Annotation.EmotionalState);
            Assert.Equal("B", reverted.Annotation.ManagementGrade);
            Assert.Equal(evidenceBefore, EvidenceCounts(database));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void StarterMistakeTagsAreValidTradeTagsAndMatchByTagName()
    {
        var directory = NewDirectory();
        try
        {
            var database = CreateDatabase(directory);
            database.CreateOwner("Owner", "test-hash");
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");
            foreach (var (name, description) in StarterMistakeTags.All)
            {
                var tag = database.CreateTag(journal.Id, new TagDraft(name, description, TagKnown.During, TagScope.Trade));
                Assert.False(tag.NeedsReview);
            }

            Assert.Equal(StarterMistakeTags.All.Count, database.GetTagCatalog(journal.Id).Current.Count);
            Assert.True(StarterMistakeTags.IsStarterName("chased  ENTRY"));
            Assert.False(StarterMistakeTags.IsStarterName("Opening range"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static TradeFoundryDb CreateDatabase(string directory) => new(Options.Create(new StorageOptions { DataDirectory = directory, DatabaseFileName = "journal.db" }));

    private static ImportResult ImportRoundTrip(TradeFoundryDb database, Guid journalId)
    {
        var entry = new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);
        var exit = entry.AddHours(1);
        var parsed = new ParsedImport { SourceType = TradeFoundryConstants.SierraFills, SourceApplication = TradeFoundryConstants.SierraChart };
        parsed.Records.Add(FillRecord("entry-key", "Buy", 5000m, entry, 1));
        parsed.Records.Add(FillRecord("exit-key", "Sell", 5001m, exit, 2));
        return database.CommitImport(journalId, "test.txt", parsed, "flat_to_flat", "source");
    }

    private static ParsedRecord FillRecord(string sourceKey, string side, decimal price, DateTimeOffset timestamp, int row, decimal fees = 0m) => new()
    {
        SourceType = TradeFoundryConstants.SierraFills,
        SourceKey = sourceKey,
        RowNumber = row,
        PayloadJson = "{}",
        Fill = new FillDraft
        {
            SourceType = TradeFoundryConstants.SierraFills, SourceKey = sourceKey, EventUtc = timestamp,
            SourceTimeText = timestamp.ToString("O"), Symbol = "MESZ26", Instrument = "MES", Account = "SIM",
            Side = side, Quantity = 1, Price = price, Fees = fees, RowNumber = row, PointValue = 5m, TickSize = .25m
        }
    };

    private static IReadOnlyDictionary<string, long> EvidenceCounts(TradeFoundryDb database)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        using var connection = new SqliteConnection($"Data Source={database.DatabasePath}");
        connection.Open();
        foreach (var table in new[] { "journals", "import_batches", "raw_records", "fills", "order_events", "trades" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            counts[table] = Convert.ToInt64(command.ExecuteScalar());
        }
        return counts;
    }

    private static byte[] TestImageBytes()
    {
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Transparent, 2, 2);
        return image.ToByteArray(ImageMagick.MagickFormat.Png);
    }

    private static byte[] PngSignature() => TestImageBytes();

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
