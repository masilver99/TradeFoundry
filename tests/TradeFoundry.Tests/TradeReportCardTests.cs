using TradeFoundry.Core;
using TradeFoundry.Services;
using Xunit;

namespace TradeFoundry.Tests;

public sealed class TradeReportCardTests
{
    private static readonly DateOnly Date = new(2026, 9, 10);
    private static readonly DateTimeOffset Open = new(2026, 9, 10, 13, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Report_card_reads_entry_management_and_exit_from_the_trade_facts()
    {
        var loss = Make(Open, 5, grossPoints: -2m, key: "loss");
        // Long from 100 to 101 on a 2-point stop and a 4-point target: best 4 points, worst half a point, entry filled 2 ticks above the order.
        var trade = Make(Open.AddMinutes(7), 10, grossPoints: 1m, fees: 2m, key: "trade", mae: .5m, mfe: 4m, riskPoints: 2m, target: 104m, entryChase: .5m);

        var card = Build(new[] { loss, trade })["trade"];

        var context = Item(card, "context");
        Assert.Equal("Trade 2 of 2", context.Value);
        Assert.StartsWith("2 min after a ", context.Detail);
        Assert.Contains(" loss · day at ", context.Detail);
        Assert.Equal("warn", context.Tone);

        var path = Item(card, "r-path");
        Assert.Equal("+0.5R", path.Value);
        Assert.Contains("best +2.0R → exit +0.5R · target 2.0R (reached)", path.Detail);

        var exit = Item(card, "exit-efficiency");
        Assert.StartsWith("25", exit.Value);
        Assert.Equal("warn", exit.Tone);
        Assert.Equal("good", Item(card, "entry-timing").Tone);

        var fills = Item(card, "fills");
        Assert.Equal("Entry 2 ticks worse", fills.Value);
        Assert.Equal("warn", fills.Tone);

        var fees = Item(card, "fees");
        Assert.StartsWith("40", fees.Value);
        Assert.Equal("warn", fees.Tone);

        Assert.Contains(card.Flags, flag => flag.Key == "revenge");
        Assert.Contains(card.Flags, flag => flag.Key == "chased");
        Assert.DoesNotContain(card.Items, item => item.Key is "similar" or "hold" or "after-exit");
    }

    [Fact]
    public void A_loser_that_was_well_up_first_is_called_green_to_red()
    {
        var trade = Make(Open, 10, grossPoints: -2m, key: "trade", mae: 2m, mfe: 3m, riskPoints: 2m);

        var card = Build(new[] { trade })["trade"];

        var item = Item(card, "green-to-red");
        Assert.Equal("Was +1.5R", item.Value);
        Assert.Equal("bad", item.Tone);
        Assert.Contains(card.Flags, flag => flag.Key == "green-to-red");
        Assert.DoesNotContain(card.Flags, flag => flag.Key == "beyond-stop");
        Assert.Equal("first trade of the day", Item(card, "context").Detail);
    }

    [Fact]
    public void Similar_trades_and_hold_time_use_earlier_trades_of_the_same_kind()
    {
        var history = Enumerable.Range(1, 12).Select(day => Make(Open.AddDays(-day), 10, grossPoints: 2m, key: $"h{day}")).ToArray();
        var trade = Make(Open, 30, grossPoints: 10m, key: "trade");

        var card = Build(new[] { trade }, history)["trade"];

        var similar = Item(card, "similar");
        Assert.Equal("Best yet", similar.Value);
        Assert.StartsWith("of your 12 earlier MES long trades", similar.Detail);
        var hold = Item(card, "hold");
        Assert.Equal("3.0× your median winner", hold.Value);
        Assert.Equal("held 30m 00s · median winner 10m 00s", hold.Detail);
    }

    [Fact]
    public void Similar_trades_prefer_the_attached_setup()
    {
        var orb = Enumerable.Range(1, 10).Select(day => Make(Open.AddDays(-day), 10, grossPoints: 2m, key: $"orb{day}")).ToArray();
        var other = Enumerable.Range(11, 10).Select(day => Make(Open.AddDays(-day), 10, grossPoints: -2m, key: $"other{day}")).ToArray();
        var trade = Make(Open, 10, grossPoints: 1m, key: "trade");
        var setups = orb.Append(trade).ToDictionary(item => item.Id, _ => "ORB");

        var card = TradeReportCards.Build(new TradeReportCardSources
        {
            Date = Date,
            DayTrades = new[] { trade },
            History = orb.Concat(other).Append(trade).ToArray(),
            SetupNames = setups,
            TimeZoneId = "UTC"
        })["trade"];

        var similar = Item(card, "similar");
        Assert.Equal("Worst yet", similar.Value);
        Assert.StartsWith("of your 10 earlier ORB trades", similar.Detail);
    }

    [Fact]
    public void After_the_exit_shows_whether_price_kept_going()
    {
        var trade = Make(Open, 10, grossPoints: 1m, key: "trade", exitPrice: 101m);
        var exit = trade.ExitUtc!.Value;
        var bars = new[]
        {
            Bar(exit.AddMinutes(-1), high: 110m, low: 90m),
            Bar(exit, high: 102m, low: 100.5m),
            Bar(exit.AddMinutes(10), high: 105m, low: 101m),
            Bar(exit.AddMinutes(40), high: 120m, low: 80m)
        };

        var card = Build(new[] { trade }, bars: bars)["trade"];

        var after = Item(card, "after-exit");
        Assert.Equal("Ran 4 pts more", after.Value);
        Assert.StartsWith("next 30 min (1m bars): up to 4 pts your way", after.Detail);
        Assert.EndsWith("0.5 pts against", after.Detail);
        Assert.Equal("warn", after.Tone);

        var shortTrade = Make(Open, 10, grossPoints: 1m, key: "short", exitPrice: 101m, direction: "Short");
        var saved = Item(Build(new[] { shortTrade }, bars: bars)["short"], "after-exit");
        Assert.Equal("Exit saved 4 pts", saved.Value);
        Assert.Equal("good", saved.Tone);
    }

    [Fact]
    public void Flags_mark_limits_weak_hours_and_reactive_emotions()
    {
        var history = Enumerable.Range(1, EntrySlots.MinimumTrades).Select(day => Make(Open.AddDays(-day), 5, grossPoints: -1m, key: $"h{day}")).ToArray();
        var first = Make(Open, 5, grossPoints: -10m, key: "first");
        var second = Make(Open.AddMinutes(30), 5, grossPoints: 1m, key: "second");
        var annotations = new Dictionary<string, TradeReviewAnnotation> { ["second"] = new() { ReviewKey = "second", EmotionalState = "revenge" } };

        var cards = TradeReportCards.Build(new TradeReportCardSources
        {
            Date = Date,
            DayTrades = new[] { first, second },
            History = history.Append(first).Append(second).ToArray(),
            Annotations = annotations,
            Limits = new DailyLimitSettings { MaxDailyLoss = 40m },
            TimeZoneId = "UTC"
        });

        Assert.Contains(cards["first"].Flags, flag => flag.Key == "weak-window");
        Assert.DoesNotContain(cards["first"].Flags, flag => flag.Key == "loss-limit");
        var secondCard = cards["second"];
        Assert.Contains(secondCard.Flags, flag => flag.Key == "loss-limit");
        Assert.Contains(secondCard.Flags, flag => flag.Key == "emotion" && flag.Label == "Felt Revenge");
        Assert.Contains("after the max daily loss", Item(secondCard, "context").Detail);
    }

    [Fact]
    public void Order_fills_read_moved_orders_by_exit_type()
    {
        // A 1-tick chase on an 8-point stop is not a chase; the stop filled 6 ticks past where it was first placed.
        var stopped = Make(Open, 5, grossPoints: -9.5m, key: "stopped", riskPoints: 8m, entryChase: .25m, exitChase: 1.5m, exitType: "stop");
        var card = Build(new[] { stopped })["stopped"];

        var fills = Item(card, "fills");
        Assert.Equal("Entry 1 tick worse", fills.Value);
        Assert.Contains("stop filled 6 ticks past its first price", fills.Detail);
        Assert.Equal("warn", fills.Tone);
        Assert.DoesNotContain(card.Flags, flag => flag.Key == "chased");
        Assert.Contains(card.Flags, flag => flag.Key == "stop-moved");

        var trailed = Make(Open, 5, grossPoints: 2m, key: "trailed", exitChase: -3m, exitType: "stop");
        var trailedFills = Item(Build(new[] { trailed })["trailed"], "fills");
        Assert.Equal("Stop moved 12 ticks your way", trailedFills.Value);
        Assert.Equal("neutral", trailedFills.Tone);

        var target = Make(Open, 5, grossPoints: 2m, key: "target", entryChase: -.5m, exitChase: 1m, exitType: "target");
        var targetFills = Item(Build(new[] { target })["target"], "fills");
        Assert.Equal("Entry 2 ticks better", targetFills.Value);
        Assert.Contains("target pulled in 4 ticks", targetFills.Detail);
        Assert.Equal("good", targetFills.Tone);

        // Without a planned risk, a chase needs 8 ticks.
        Assert.DoesNotContain(Build(new[] { Make(Open, 5, grossPoints: 1m, key: "small", entryChase: 1.75m) })["small"].Flags, flag => flag.Key == "chased");
        Assert.Contains(Build(new[] { Make(Open, 5, grossPoints: 1m, key: "large", entryChase: 2m) })["large"].Flags, flag => flag.Key == "chased");
    }

    [Fact]
    public void Similar_trades_never_round_a_non_best_result_to_top_zero_percent()
    {
        var history = Enumerable.Range(1, 400).Select(day => Make(Open.AddDays(-day), 10, grossPoints: day == 1 ? 50m : 1m, key: $"h{day}")).ToArray();
        var trade = Make(Open, 10, grossPoints: 20m, key: "trade");

        var similar = Item(Build(new[] { trade }, history)["trade"], "similar");

        Assert.Equal("Top 1%", similar.Value);
    }

    [Fact]
    public void Planned_risk_from_the_review_overrides_the_imported_stop()
    {
        var trade = Make(Open, 10, grossPoints: -3m, key: "trade", riskPoints: 10m);
        var review = new TradeReviewAnnotation { ReviewKey = "trade", PlannedRiskPoints = 2m, PlannedTargetPrice = 104m };

        var risk = TradeRisk.Resolve(trade, review)!;

        Assert.Equal(2m, risk.RiskPoints);
        Assert.Equal(10m, risk.RiskCurrency);
        Assert.Equal(-1.5m, risk.ResultR(trade));
        Assert.Equal(2m, risk.TargetR);
        Assert.Null(TradeRisk.Resolve(Make(Open, 10, grossPoints: 1m, key: "none"), null));
    }

    private static IReadOnlyDictionary<string, TradeReportCard> Build(Trade[] day, Trade[]? history = null, Bar[]? bars = null) => TradeReportCards.Build(new TradeReportCardSources
    {
        Date = Date,
        DayTrades = day,
        History = (history ?? Array.Empty<Trade>()).Concat(day).ToArray(),
        TimeZoneId = "UTC",
        BarsAfterExits = bars is null
            ? new Dictionary<string, ExitBars>()
            : new Dictionary<string, ExitBars>(StringComparer.OrdinalIgnoreCase) { ["MESZ26"] = new ExitBars(bars, "1m") }
    });

    private static ReportCardItem Item(TradeReportCard card, string key) => Assert.Single(card.Items, item => item.Key == key);

    private static Bar Bar(DateTimeOffset at, decimal high, decimal low) => new() { EventUtc = at, Open = low, High = high, Low = low, Close = high, Symbol = "MESZ26" };

    /// <summary>A one-contract MES trade worth $5 a point, entered at 100.</summary>
    private static Trade Make(DateTimeOffset entry, int minutes, decimal grossPoints, string key, decimal fees = 0m, decimal? mae = null, decimal? mfe = null,
        decimal? riskPoints = null, decimal? target = null, decimal? entryChase = null, decimal? exitPrice = null, string direction = "Long",
        decimal? exitChase = null, string exitType = "") => new()
    {
        Id = Guid.NewGuid(),
        Sequence = (int)(entry - Open).TotalMinutes,
        Symbol = "MESZ26",
        Instrument = "MES",
        Direction = direction,
        EntryUtc = entry,
        ExitUtc = entry.AddMinutes(minutes),
        EntryPrice = 100m,
        ExitPrice = exitPrice ?? 100m + grossPoints,
        Quantity = 1,
        ClosedQuantity = 1,
        GrossPoints = grossPoints,
        AveragePoints = grossPoints,
        GrossPnl = grossPoints * 5m,
        Fees = fees,
        NetPnl = grossPoints * 5m - fees,
        MaePoints = mae,
        MfePoints = mfe,
        InitialRiskPoints = riskPoints,
        InitialRiskCurrency = riskPoints * 5m,
        InitialTargetPrice = target,
        EntryChasePoints = entryChase,
        ExitChasePoints = exitChase,
        ExitType = exitType,
        PointValue = 5m,
        TickSize = .25m,
        ReviewKey = key,
        Status = "closed"
    };
}
