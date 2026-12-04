using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;
using TradeFoundry.Services;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class DayStatisticsTests
{
    private static readonly DateOnly Date = new(2026, 9, 10);
    private static readonly DateTimeOffset Open = new(2026, 9, 10, 13, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Scorecard_sums_the_days_completed_trades()
    {
        var trades = new[]
        {
            Trade(Open, 10, 100m, fees: 4m, r: 2m),
            Trade(Open.AddMinutes(20), 10, -40m, fees: 4m, r: -1m),
            Trade(Open.AddMinutes(40), 10, 60m, fees: 4m)
        };

        var card = Build(trades).Scorecard;

        Assert.Equal(3, card.TradeCount);
        Assert.Equal(2, card.Wins);
        Assert.Equal(1, card.Losses);
        Assert.Equal(120m, card.NetPnl);
        Assert.Equal(132m, card.GrossPnl);
        Assert.Equal(12m, card.Fees);
        Assert.Equal(4m, card.ProfitFactor);
        Assert.Equal(80m, card.AverageWin);
        Assert.Equal(-40m, card.AverageLoss);
        Assert.Equal(100m, card.LargestWin);
        Assert.Equal(-40m, card.LargestLoss);
        Assert.Equal(1m, card.TotalR);
        Assert.Equal(2, card.RCoverage);
        Assert.Equal(TimeSpan.FromMinutes(30), card.TimeInMarket);
    }

    [Fact]
    public void Time_in_market_counts_overlapping_positions_once()
    {
        var card = Build(new[] { Trade(Open, 30, 10m), Trade(Open.AddMinutes(10), 30, 10m) }).Scorecard;

        Assert.Equal(TimeSpan.FromMinutes(40), card.TimeInMarket);
    }

    [Fact]
    public void Give_back_is_the_drop_from_the_days_high_to_the_close()
    {
        var report = Build(new[]
        {
            Trade(Open, 5, 300m),
            Trade(Open.AddMinutes(10), 5, -120m),
            Trade(Open.AddMinutes(20), 5, -60m)
        });

        Assert.Equal(300m, report.Peak);
        Assert.Equal(180m, report.GiveBack);
        Assert.Equal(new DateTime(2026, 9, 10, 13, 35, 0), report.PeakLocalTime);
        Assert.Equal(new[] { 0m, 300m, 180m, 120m }, report.Equity.Select(point => point.Cumulative));
        var afterPeak = Assert.Single(report.Flags, flag => flag.Key == "after-peak");
        Assert.Equal("warn", afterPeak.Tone);
    }

    [Fact]
    public void A_day_that_never_went_green_has_no_peak_or_give_back()
    {
        var report = Build(new[] { Trade(Open, 5, -50m), Trade(Open.AddMinutes(10), 5, 20m) });

        Assert.Equal(0m, report.Peak);
        Assert.Equal(0m, report.GiveBack);
        Assert.Null(report.PeakLocalTime);
        Assert.DoesNotContain(report.Flags, flag => flag.Key == "after-peak");
    }

    [Fact]
    public void Give_back_is_capped_at_the_high_when_the_day_closes_red()
    {
        var report = Build(new[] { Trade(Open, 5, 40m), Trade(Open.AddMinutes(10), 5, -400m) });

        Assert.Equal(40m, report.Peak);
        Assert.Equal(40m, report.GiveBack);
    }

    [Fact]
    public void Quick_re_entry_after_a_losing_exit_is_flagged()
    {
        var trades = new[]
        {
            Trade(Open, 5, -50m),
            Trade(Open.AddMinutes(7), 5, -30m),   // 2 minutes after a loss
            Trade(Open.AddMinutes(30), 5, 40m)    // 18 minutes after a loss
        };

        var flag = Assert.Single(Build(trades).Flags, flag => flag.Key == "revenge");

        Assert.Equal("warn", flag.Tone);
        Assert.StartsWith("1 quick re-entry", flag.Title);
    }

    [Fact]
    public void Re_entry_after_a_winner_is_not_flagged()
    {
        var flag = Assert.Single(Build(new[] { Trade(Open, 5, 50m), Trade(Open.AddMinutes(6), 5, -30m) }).Flags, flag => flag.Key == "revenge");

        Assert.Equal("ok", flag.Tone);
    }

    [Fact]
    public void Loss_limit_reports_trades_taken_after_it_was_hit()
    {
        var trades = new[]
        {
            Trade(Open, 5, -300m),
            Trade(Open.AddMinutes(10), 5, -250m),  // running −550, limit −500 hit at 13:45
            Trade(Open.AddMinutes(30), 5, 100m)
        };

        var report = Build(trades, limits: new DailyLimitSettings { MaxDailyLoss = 500m });
        var flag = Assert.Single(report.Flags, flag => flag.Key == "loss-limit");

        Assert.Equal("Max daily loss reached", flag.Title);
        Assert.Equal("warn", flag.Tone);
        Assert.Contains("13:45", flag.Detail);
        Assert.Contains("1 more trade", flag.Detail);
    }

    [Fact]
    public void Daily_goal_reports_whether_trading_continued()
    {
        var report = Build(new[] { Trade(Open, 5, 250m), Trade(Open.AddMinutes(10), 5, -80m) }, limits: new DailyLimitSettings { DailyProfitGoal = 200m });
        var flag = Assert.Single(report.Flags, flag => flag.Key == "goal");

        Assert.Equal("warn", flag.Tone);
        Assert.Contains("kept trading", flag.Detail);
    }

    [Fact]
    public void Limits_are_not_checked_until_they_are_set()
    {
        var report = Build(new[] { Trade(Open, 5, -900m) });

        Assert.DoesNotContain(report.Flags, flag => flag.Key is "loss-limit" or "goal");
    }

    [Fact]
    public void Comparisons_wait_for_enough_other_days()
    {
        var history = HistoryDays(3, day => new[] { Trade(DayOpen(day), 5, 10m) });

        var report = Build(new[] { Trade(Open, 5, 50m) }, history);

        Assert.Empty(report.Comparisons);
        Assert.Equal(3, report.ComparisonDayCount);
    }

    [Fact]
    public void Comparisons_rank_the_day_against_the_other_days()
    {
        // Ten other days, each with one trade worth 10, 20, … 100.
        var history = HistoryDays(10, day => new[] { Trade(DayOpen(day), 5, 10m * (day + 1)) });
        var trades = Enumerable.Range(0, 3).Select(index => Trade(Open.AddMinutes(10 * index), 5, 30m)).ToArray();

        var report = Build(trades, history);

        var net = Assert.Single(report.Comparisons, item => item.Key == "net");
        Assert.Equal("85th percentile", net.Value);
        Assert.Equal("good", net.Tone);
        var count = Assert.Single(report.Comparisons, item => item.Key == "trades");
        Assert.Equal("3.0× your median", count.Value);
        Assert.Equal("warn", count.Tone);
        var size = Assert.Single(report.Comparisons, item => item.Key == "size");
        Assert.Equal("Larger than 85%", size.Value);
    }

    [Fact]
    public void Comparisons_ignore_days_after_the_selected_day()
    {
        var earlier = HistoryDays(5, day => new[] { Trade(DayOpen(day), 5, 10m) });
        var later = Enumerable.Range(1, 5).Select(day => Summary(Date.AddDays(day), Trade(Open, 5, 1000m))).ToArray();

        var report = Build(new[] { Trade(Open, 5, 50m) }, earlier.Concat(later).ToArray());

        Assert.Equal(5, report.ComparisonDayCount);
        var net = Assert.Single(report.Comparisons, item => item.Key == "net");
        Assert.Equal("Best yet", net.Value);
        Assert.Equal("above all 5 earlier trading days", net.Detail);
    }

    [Fact]
    public void Percentile_counts_ties_as_half()
    {
        Assert.Equal(50m, DayStatistics.Percentile(5m, new[] { 1m, 5m, 5m, 9m }));
        // Tied with the lowest or highest of a large sample rounds to 1 or 99, never to none or all of it.
        var sample = Enumerable.Range(1, 300).Select(value => (decimal)value).ToArray();
        Assert.Equal(1m, DayStatistics.Percentile(1m, sample));
        Assert.Equal(99m, DayStatistics.Percentile(300m, sample));
        Assert.Equal(0m, DayStatistics.Percentile(0m, sample));
        Assert.Equal(100m, DayStatistics.Percentile(301m, sample));
        Assert.Equal("1st", DayStatistics.Ordinal(1m));
        Assert.Equal("12th", DayStatistics.Ordinal(12m));
        Assert.Equal("23rd", DayStatistics.Ordinal(23m));
    }

    [Fact]
    public void Trade_numbers_average_each_position_in_the_day_and_cap_the_tail()
    {
        var history = HistoryDays(2, day => Enumerable.Range(0, 12).Select(index => Trade(DayOpen(day).AddMinutes(index * 5), 2, index == 0 ? 100m : -10m)).ToArray());
        var today = new[] { Trade(Open, 2, 40m), Trade(Open.AddMinutes(5), 2, -20m) };

        var buckets = Build(today, history).TradeNumbers;

        Assert.Equal(10, buckets.Count);
        var first = buckets[0];
        Assert.Equal("1", first.Label);
        Assert.Equal(3, first.TradeCount);
        Assert.Equal(80m, first.AveragePnl);   // (100 + 100 + 40) / 3
        Assert.Equal(100m, first.WinRate);
        Assert.Equal(40m, first.TodayPnl);
        Assert.Equal(-20m, buckets[1].TodayPnl);
        var tail = buckets[^1];
        Assert.Equal("10+", tail.Label);
        Assert.Equal(6, tail.TradeCount);       // trades 10, 11 and 12 on both history days
        Assert.Null(tail.TodayPnl);
    }

    [Fact]
    public void Green_day_stats_summarize_every_trading_day()
    {
        var nets = new[] { 100m, -50m, 200m, -150m, 50m };
        var history = HistoryDays(nets.Length, day => new[] { Trade(DayOpen(day), 5, nets[day]) });

        var green = Build(new[] { Trade(Open, 5, 30m) }, history).GreenDays;

        Assert.Equal(6, green.DayCount);
        Assert.Equal(4, green.GreenDays);
        Assert.Equal(2, green.RedDays);
        Assert.Equal(95m, green.AverageGreen);    // (100 + 200 + 50 + 30) / 4
        Assert.Equal(100m, green.AverageRed);
        Assert.Equal(-150m, green.WorstRed);
        Assert.Equal(2, green.StreakAtDate);      // the 50 day and this day
        Assert.Equal(new[] { 5, 6 }, green.Rolling.Select(point => point.WindowDayCount));
    }

    [Fact]
    public void Session_curve_averages_cumulative_pnl_by_exit_time()
    {
        // Another day: +100 exiting 13:40. This day: −40 exiting 13:35.
        var history = new[] { Summary(Date.AddDays(-1), Trade(new DateTimeOffset(2026, 9, 9, 13, 30, 0, TimeSpan.Zero), 10, 100m)) };

        var session = Build(new[] { Trade(Open, 5, -40m) }, history).Session;

        Assert.Equal(2, session.DayCount);
        Assert.Equal("13:15", session.Labels[0]);
        var at1345 = session.Labels.ToList().IndexOf("13:45");
        Assert.Equal(30m, session.Average[at1345]);     // (100 − 40) / 2
        Assert.Equal(-40m, session.Today[at1345]);
        Assert.Equal(0m, session.Average[0]);
    }

    [Fact]
    public void Trade_heat_holds_only_the_selected_days_trades_in_entry_order()
    {
        var history = HistoryDays(40, day => new[] { Trade(DayOpen(day), 5, 10m, mae: 2m) });
        var report = DayStatistics.Build(new DayStatisticsInput
        {
            Date = Date,
            DayTrades = new[] { Trade(Open.AddMinutes(30), 5, -20m), Trade(Open, 5, 70m, mae: 2m) },
            History = history,
            TimeZoneId = "UTC"
        });

        Assert.Equal(2, report.TradeHeat.Count);
        Assert.Equal(new[] { 1, 2 }, report.TradeHeat.Select(trade => trade.Number));
        Assert.Equal(new[] { 70m, -20m }, report.TradeHeat.Select(trade => trade.NetPnl));
        Assert.NotNull(report.TradeHeat[0].Mae);
        Assert.Null(report.TradeHeat[1].Mae);
    }

    [Fact]
    public void Day_charts_render_and_mark_the_selected_day()
    {
        var history = HistoryDays(8, day => new[] { Trade(DayOpen(day), 5, day % 2 == 0 ? 50m : -20m, mae: 3m), Trade(DayOpen(day).AddMinutes(20), 5, 10m, mae: 1m) });
        var ratings = history.Take(4).Select((day, index) => new DailyRating { Date = day.Date, Rating = index + 1 })
            .Append(new DailyRating { Date = Date, Rating = 5 })
            .ToDictionary(rating => rating.Date);
        var report = DayStatistics.Build(new DayStatisticsInput
        {
            Date = Date,
            DayTrades = new[] { Trade(Open, 5, 70m, mae: 2m), Trade(Open.AddMinutes(10), 5, -20m, mae: 4m) },
            History = history,
            Ratings = ratings,
            Limits = new DailyLimitSettings { MaxDailyLoss = 200m },
            TimeZoneId = "UTC"
        });

        foreach (var chart in new[]
        {
            ChartRenderer.DayEquity(report), ChartRenderer.DayTradeHeat(report), ChartRenderer.DayTradeNumber(report),
            ChartRenderer.DaySessionCurve(report), ChartRenderer.DayGreenRate(report), ChartRenderer.DayTradeCountScatter(report),
            ChartRenderer.DayRatingScatter(report)
        })
        {
            Assert.Contains("data-plotly-chart", chart);
        }

        using var heat = ReadPayload(ChartRenderer.DayTradeHeat(report));
        Assert.Equal(2, heat.RootElement.GetProperty("data")[1].GetProperty("y").GetArrayLength());

        using var scatter = ReadPayload(ChartRenderer.DayTradeCountScatter(report));
        Assert.Equal(2, scatter.RootElement.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public void Day_charts_explain_when_there_is_not_enough_data()
    {
        var report = Build(new[] { Trade(Open, 5, 10m) });

        Assert.Contains("chart-empty", ChartRenderer.DayRatingScatter(report));
        Assert.Contains("chart-empty", ChartRenderer.DayTradeCountScatter(report));
        Assert.Contains("chart-empty", ChartRenderer.DayGreenRate(report));
    }

    [Fact]
    public void Daily_limit_settings_round_trip_and_validate()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-daystats-" + Guid.NewGuid().ToString("N"));
        try
        {
            var database = new TradeFoundryDb(Options.Create(new StorageOptions { DataDirectory = root, DatabaseFileName = "journal.db" }));
            database.CreateOwner("Owner", PasswordService.Hash(""));
            var journal = database.CreateJournal("Live", "live", string.Empty, "UTC", "USD", "flat_to_flat");

            Assert.Null(database.GetDailyLimitSettings(journal.Id).MaxDailyLoss);
            Assert.Equal(DailyLimitSettings.DefaultRevengeWindowMinutes, database.GetDailyLimitSettings(journal.Id).RevengeWindowMinutes);

            database.SaveDailyLimitSettings(journal.Id, new DailyLimitSettings { MaxDailyLoss = 500.5m, DailyProfitGoal = 750m, RevengeWindowMinutes = 3 });
            var saved = database.GetDailyLimitSettings(journal.Id);
            Assert.Equal(500.5m, saved.MaxDailyLoss);
            Assert.Equal(750m, saved.DailyProfitGoal);
            Assert.Equal(3, saved.RevengeWindowMinutes);

            database.SaveDailyLimitSettings(journal.Id, new DailyLimitSettings { RevengeWindowMinutes = 10 });
            Assert.Null(database.GetDailyLimitSettings(journal.Id).MaxDailyLoss);

            Assert.Throws<ArgumentOutOfRangeException>(() => database.SaveDailyLimitSettings(journal.Id, new DailyLimitSettings { MaxDailyLoss = -5m }));
            Assert.Throws<ArgumentOutOfRangeException>(() => database.SaveDailyLimitSettings(journal.Id, new DailyLimitSettings { RevengeWindowMinutes = 0 }));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Comparisons_name_the_extremes_instead_of_percentiles()
    {
        var history = HistoryDays(6, day => new[] { Trade(DayOpen(day), 5, 10m) });

        var worst = Assert.Single(Build(new[] { Trade(Open, 5, -50m) }, history).Comparisons, item => item.Key == "net");
        Assert.Equal("Worst yet", worst.Value);
        Assert.Equal("below all 6 earlier trading days", worst.Detail);

        var best = Build(new[] { Trade(Open, 5, 100m) }, history).Comparisons;
        Assert.Equal("Best yet", Assert.Single(best, item => item.Key == "net").Value);
        Assert.Equal("Largest yet", Assert.Single(best, item => item.Key == "size").Value);
    }

    [Fact]
    public void Hold_time_compares_losers_with_winners_against_earlier_days()
    {
        var history = HistoryDays(6, day => new[] { Trade(DayOpen(day), 10, 20m), Trade(DayOpen(day).AddMinutes(20), 10, -10m) });

        var hold = Assert.Single(Build(new[] { Trade(Open, 5, 20m), Trade(Open.AddMinutes(20), 20, -10m) }, history).Comparisons, item => item.Key == "hold");

        Assert.Equal("Losers 4.0× winners", hold.Value);
        Assert.Equal("usually 1.0× on 6 earlier days", hold.Detail);
        Assert.Equal("warn", hold.Tone);
    }

    [Fact]
    public void Loss_size_concentration_and_fees_compare_with_earlier_days()
    {
        var history = HistoryDays(6, day => new[] { Trade(DayOpen(day), 5, 50m, fees: 4m), Trade(DayOpen(day).AddMinutes(10), 5, -20m, fees: 4m) });
        var today = new[] { Trade(Open, 5, -100m, fees: 4m), Trade(Open.AddMinutes(10), 5, -20m, fees: 4m), Trade(Open.AddMinutes(20), 5, 30m, fees: 4m) };

        var comparisons = Build(today, history).Comparisons;

        Assert.Equal("Largest yet", Assert.Single(comparisons, item => item.Key == "avg-loss").Value);
        var oneLoss = Assert.Single(comparisons, item => item.Key == "one-loss");
        Assert.Equal("83% of all losses", oneLoss.Value);
        Assert.Equal("warn", oneLoss.Tone);
        var fees = Assert.Single(comparisons, item => item.Key == "fees");
        Assert.Equal("15% of gross", fees.Value);
        Assert.StartsWith("usually 21%", fees.Detail);
        Assert.Equal("neutral", fees.Tone);
    }

    [Fact]
    public void Position_size_appears_only_when_it_moves_by_a_quarter()
    {
        var history = HistoryDays(6, day => new[] { Trade(DayOpen(day), 5, 10m) });

        var larger = Assert.Single(Build(new[] { Make(Open, 5, 10m, quantity: 3) }, history).Comparisons, item => item.Key == "contracts");
        Assert.Equal("3.0× your median", larger.Value);
        Assert.Equal("warn", larger.Tone);
        Assert.DoesNotContain(Build(new[] { Trade(Open, 5, 10m) }, history).Comparisons, item => item.Key == "contracts");
    }

    [Fact]
    public void Market_day_compares_with_earlier_days_of_the_same_kind()
    {
        var history = HistoryDays(6, day => new[] { Trade(DayOpen(day), 5, day < 3 ? -20m : 40m) });
        var marketDays = history.Select((day, index) => Market(day.Date, index < 3 ? MarketType.Range : MarketType.StrongTrend))
            .Append(Market(Date, MarketType.Range))
            .ToArray();
        var trades = new[] { Trade(Open, 5, 10m) };

        var report = DayStatistics.Build(new DayStatisticsInput
        {
            Date = Date,
            DayTrades = trades,
            History = history.Append(Summary(Date, trades)).ToArray(),
            MarketDays = marketDays,
            MarketSymbol = "ES/MES",
            TimeZoneId = "UTC"
        });

        var market = Assert.Single(report.Comparisons, item => item.Key == "market");
        Assert.Equal("Market · ES/MES", market.Label);
        Assert.Equal("Range day", market.Value);
        Assert.StartsWith("low volatility · range 0.6× ATR · 11 VWAP crosses · you average", market.Detail);
        Assert.EndsWith("on 3 earlier range days", market.Detail);
        Assert.Equal("warn", market.Tone);
    }

    [Fact]
    public void Sizing_up_and_flipping_after_a_loss_are_flagged()
    {
        var flags = Build(new[] { Make(Open, 5, -20m), Make(Open.AddMinutes(7), 5, 10m, quantity: 2, direction: "Short") }).Flags;

        Assert.Equal("1 trade sized up after a loss", Assert.Single(flags, flag => flag.Key == "size-up").Title);
        Assert.Equal("1 direction flip after a loss", Assert.Single(flags, flag => flag.Key == "flip").Title);
    }

    [Fact]
    public void Losing_streaks_and_rapid_fire_are_flagged()
    {
        var trades = Enumerable.Range(0, 5).Select(index => Trade(Open.AddMinutes(index * 3), 2, -10m)).ToArray();

        var flags = Build(trades).Flags;

        var streak = Assert.Single(flags, flag => flag.Key == "streak");
        Assert.Equal("5 losers in a row", streak.Title);
        Assert.EndsWith("stopped trading", streak.Detail);
        Assert.Equal("info", streak.Tone);
        Assert.Equal("5 trades in 12 minutes", Assert.Single(flags, flag => flag.Key == "rapid").Title);
        Assert.DoesNotContain(Build(trades.Take(4).ToArray()).Flags, flag => flag.Key == "rapid");
    }

    [Fact]
    public void Losses_past_the_stop_and_rescued_winners_use_planned_risk()
    {
        var pastStop = Make(Open, 5, -15m, riskPoints: 10m);
        var rescued = Make(Open.AddMinutes(10), 5, 20m, riskPoints: 10m, mae: 8m);
        var planned = Make(Open.AddMinutes(20), 5, -30m, reviewKey: "planned");
        var annotations = new Dictionary<string, TradeReviewAnnotation> { ["planned"] = new() { ReviewKey = "planned", PlannedRiskCurrency = 20m } };

        var flags = Build(new[] { pastStop, rescued, planned }, annotations: annotations).Flags;

        var beyond = Assert.Single(flags, flag => flag.Key == "beyond-stop");
        Assert.Equal("2 trades lost more than 1R", beyond.Title);
        Assert.StartsWith("Worst -1.5R", beyond.Detail.Replace('−', '-'));
        Assert.Equal("1 rescued winner", Assert.Single(flags, flag => flag.Key == "rescued").Title);
    }

    [Fact]
    public void Weak_hours_come_from_earlier_days()
    {
        var history = HistoryDays(EntrySlots.MinimumTrades, day => new[] { Trade(DayOpen(day), 5, -10m) });

        var flag = Assert.Single(Build(new[] { Trade(Open.AddMinutes(5), 5, -5m) }, history).Flags, flag => flag.Key == "weak-window");

        Assert.Equal("1 trade in your weak hours", flag.Title);
        Assert.StartsWith("13:30–14:00", flag.Detail);
        Assert.Equal("warn", flag.Tone);
        Assert.DoesNotContain(Build(new[] { Trade(Open.AddMinutes(45), 5, -5m) }, history).Flags, item => item.Key == "weak-window");
    }

    [Fact]
    public void Process_flag_sets_the_traders_ratings_against_the_result()
    {
        var trades = new[] { Make(Open, 5, 40m, reviewKey: "a"), Make(Open.AddMinutes(10), 5, -10m, reviewKey: "b") };
        var poor = new Dictionary<string, TradeReviewAnnotation>
        {
            ["a"] = new() { ReviewKey = "a", ProcessRating = 2, PlanAdherence = "broken", EmotionalState = "fomo", ExitGrade = "D" },
            ["b"] = new() { ReviewKey = "b", ProcessRating = 3, PlanAdherence = "adhered", ExitGrade = "C" }
        };

        var flag = Assert.Single(Build(trades, annotations: poor).Flags, item => item.Key == "process");
        Assert.Equal("Poor process, green day", flag.Title);
        Assert.Contains("avg process 2.5/5 on 2 of 2 trades", flag.Detail);
        Assert.Contains("1 broken", flag.Detail);
        Assert.Contains("exits graded C on average", flag.Detail);
        Assert.Contains("1 taken feeling FOMO", flag.Detail);
        Assert.Equal("warn", flag.Tone);

        var good = new Dictionary<string, TradeReviewAnnotation> { ["a"] = new() { ReviewKey = "a", ProcessRating = 5 }, ["b"] = new() { ReviewKey = "b", ProcessRating = 4 } };
        var red = new[] { Make(Open, 5, -40m, reviewKey: "a"), Make(Open.AddMinutes(10), 5, 10m, reviewKey: "b") };
        var goodFlag = Assert.Single(Build(red, annotations: good).Flags, item => item.Key == "process");
        Assert.Equal("Good process, red day", goodFlag.Title);
        Assert.Equal("ok", goodFlag.Tone);
    }

    [Fact]
    public void Mistakes_total_the_marked_trades_and_break_down_by_starter_tag()
    {
        var trades = new[] { Make(Open, 5, -30m, reviewKey: "a"), Make(Open.AddMinutes(10), 5, -20m, reviewKey: "b"), Make(Open.AddMinutes(20), 5, 50m, reviewKey: "c") };
        var annotations = new Dictionary<string, TradeReviewAnnotation>
        {
            ["a"] = new() { ReviewKey = "a", Tags = new[] { "Chased entry", "Opening range" } },
            ["b"] = new() { ReviewKey = "b", Mistakes = "Moved my stop" },
            ["c"] = new() { ReviewKey = "c", Tags = new[] { "Opening range" } }
        };

        var flag = Assert.Single(Build(trades, annotations: annotations).Flags, item => item.Key == "mistakes");

        Assert.StartsWith("Mistakes: 2 trades,", flag.Title);
        Assert.StartsWith("Chased entry ×1", flag.Detail);
        Assert.DoesNotContain("Opening range", flag.Detail);
        Assert.Equal("warn", flag.Tone);
        Assert.DoesNotContain(Build(trades).Flags, item => item.Key is "mistakes" or "process");
    }

    private static DayStatisticsReport Build(Trade[] trades, IReadOnlyList<DailyTradeSummary>? history = null, DailyLimitSettings? limits = null, IReadOnlyDictionary<string, TradeReviewAnnotation>? annotations = null)
        => DayStatistics.Build(new DayStatisticsInput
        {
            Date = Date,
            DayTrades = trades,
            History = (history ?? Array.Empty<DailyTradeSummary>()).Append(Summary(Date, trades)).ToArray(),
            Limits = limits ?? new DailyLimitSettings(),
            Annotations = annotations ?? new Dictionary<string, TradeReviewAnnotation>(),
            TimeZoneId = "UTC"
        });

    private static MarketDayFeature Market(DateOnly date, MarketType type) => new()
    {
        TradeDate = date,
        Symbol = "ES",
        MarketType = type,
        Direction = type == MarketType.Range ? MarketDirection.Neutral : MarketDirection.Up,
        VolatilityRegime = VolatilityRegime.Low,
        NormalizedRange = .6m,
        VwapCrossings = 11,
        PercentSessionAboveVwap = .5m,
        PercentSessionBelowVwap = .5m
    };

    /// <summary>A trade with the fields the behavior flags read; gross equals net and the point value is 1.</summary>
    private static Trade Make(DateTimeOffset entry, int minutes, decimal netPnl, int quantity = 1, string direction = "Long", decimal? riskPoints = null, decimal? mae = null, string? reviewKey = null) => new()
    {
        Id = Guid.NewGuid(),
        Sequence = (int)(entry - Open).TotalMinutes,
        Symbol = "MES",
        Direction = direction,
        EntryUtc = entry,
        ExitUtc = entry.AddMinutes(minutes),
        Quantity = quantity,
        ClosedQuantity = quantity,
        GrossPnl = netPnl,
        NetPnl = netPnl,
        InitialRiskPoints = riskPoints,
        MaePoints = mae,
        PointValue = 1m,
        TickSize = .25m,
        ReviewKey = reviewKey ?? Guid.NewGuid().ToString("N"),
        Status = "closed"
    };

    private static DailyTradeSummary[] HistoryDays(int count, Func<int, Trade[]> trades)
        => Enumerable.Range(0, count).Select(day => Summary(Date.AddDays(day - count), trades(day))).ToArray();

    /// <summary>The session open; <see cref="Summary"/> moves each trade onto its day.</summary>
    private static DateTimeOffset DayOpen(int day) => Open;

    private static DailyTradeSummary Summary(DateOnly date, params Trade[] trades)
    {
        // Rebase each trade onto the summary's date, keeping its time of day.
        var rebased = trades.Select(trade =>
        {
            var offset = date.ToDateTime(TimeOnly.MinValue) - trade.EntryUtc.UtcDateTime.Date;
            return Copy(trade, trade.EntryUtc + offset, trade.ExitUtc!.Value + offset);
        }).ToArray();
        return new DailyTradeSummary { Date = date, CompletedTrades = rebased };
    }

    private static Trade Copy(Trade trade, DateTimeOffset entry, DateTimeOffset exit) => new()
    {
        Id = trade.Id, Sequence = trade.Sequence, Symbol = trade.Symbol, Direction = trade.Direction, EntryUtc = entry, ExitUtc = exit,
        Quantity = trade.Quantity, ClosedQuantity = trade.ClosedQuantity, GrossPnl = trade.GrossPnl, Fees = trade.Fees, NetPnl = trade.NetPnl,
        MaePoints = trade.MaePoints, PointValue = trade.PointValue, TickSize = trade.TickSize, RMultiple = trade.RMultiple, Status = trade.Status
    };

    private static Trade Trade(DateTimeOffset entry, int minutes, decimal netPnl, decimal fees = 0m, decimal? r = null, decimal? mae = null) => new()
    {
        Id = Guid.NewGuid(),
        Sequence = (int)(entry - Open).TotalMinutes,
        Symbol = "MES",
        Direction = "Long",
        EntryUtc = entry,
        ExitUtc = entry.AddMinutes(minutes),
        Quantity = 1,
        ClosedQuantity = 1,
        GrossPnl = netPnl + fees,
        Fees = fees,
        NetPnl = netPnl,
        RMultiple = r,
        MaePoints = mae,
        PointValue = 1m,
        TickSize = .25m,
        Status = "closed"
    };

    private static JsonDocument ReadPayload(string chart)
    {
        const string attribute = "data-plotly-chart=\"";
        var start = chart.IndexOf(attribute, StringComparison.Ordinal) + attribute.Length;
        var end = chart.IndexOf('"', start);
        return JsonDocument.Parse(WebUtility.HtmlDecode(chart[start..end]));
    }
}
