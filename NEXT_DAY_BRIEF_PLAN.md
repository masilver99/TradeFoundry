# Next-Day Brief — implementation plan

Goal: before each session, the trader gets a short AI-written brief that says what worked in the last few
sessions, what to watch out for, what tomorrow's conditions have meant for them historically, which setups to
favor, 1–3 if-then rules, suggested guardrails, and one experiment. The trader can accept the brief as the
session's plan. The day review then grades the session against that plan, and the next brief checks whether the
experiment was followed. That closes the loop.

The brief is about **the trader's behavior**, not the market. It never predicts price or direction.

Read `AGENTS.md` first. It covers isolated builds, a disposable data dir, and smoke hosts on a unique port.

---

## 1. Decisions (already made; don't re-litigate)

| Topic | Decision | Why |
|---|---|---|
| Who computes what | **C# computes every number** (windows, cohorts, signals, sample sizes, intervals). The model only chooses, connects, and words them. The bundle never asks the model to do arithmetic over raw trades. | Models do bad arithmetic and read too much into three days. Deterministic numbers are testable. |
| Storage of runs | Reuse `ai_review_runs` with `scope = 'next_day'`. `review_date` holds **the session the brief prepares for**, not the day it was written. No schema change in Phase 1. | The table already has `scope`, immutability, prompt snapshots, bundle hashes, and token counts. |
| Evidence cutoff | Only trades whose **entry local date is before the target date**, and market days with `AsOfDate = target` (exclusive). | No look-ahead, even when a brief is made on the morning of the session after overnight trades. |
| Journal filter | Ignore the journal filter; use every trade in the journal. Say so on the page. | Filters like "Longs only" distort behavior stats. The trader can keep separate journals for separate contexts. |
| Images | **None in v1.** Text only. | The value is synthesis across days; a chart costs about 3,300 tokens each. |
| Immutability | Runs never change. Caps, guardrail clamping, citation checks, and reliability downgrades happen **when the run is read** (`NextDayBriefOutput.Normalize`), using the manifest stored with the run. | Same rule as day reviews: past runs keep their meaning even if settings change. |
| Guardrails | A brief's guardrails can never be looser than the journal's `DailyLimitSettings`. A looser value is clamped at render time with a visible note. Saved plans reject looser values outright. | AI tightening after a red streak is coaching; AI loosening a trader's own rule is not. |
| Predictions | The existing `AiReviewPrompts.Boundary` applies unchanged, plus brief-specific rules (§4.2). Market Regime numbers are labeled as historical base rates. | The boundary already forbids live signals and price predictions. |
| Default target date | In the journal's time zone: if today is Mon–Fri and local time is before 16:00, the target is **today**; otherwise the **next weekday**. The page has a date input for holidays. | No exchange holiday calendar exists; one input is cheaper than a calendar. |
| UI reuse | The brief panel uses the **same data attributes and handler names** as the AI review panel (`Start`, `Progress`, `Cancel`, `Run`, `Delete`, `Panel`), so `wwwroot/js/ai-review.js` drives it with only label tweaks. | `ai-review.js` is driven entirely by `data-base-path` and data attributes. |
| Navigation | New **Next-day brief** link in the TRADE group, directly after Overview. `ActiveNav = "next-day"`. | It's a daily-use page about the upcoming session. |
| Name in code | `NextDayBrief*` types, scope constant `AiRunScopes.NextDay = "next_day"`, route `/journal/{id}/next-day`. | Matches the feature's name. |
| Dependencies | **None added.** | — |

---

## 2. Refactor: scope-aware runs and prompts (no visible change)

### 2.1 `Services/Ai/AiRunRunner.cs` (new, extracted from `AiReviewService`)
Move the in-memory run bookkeeping out of `AiReviewService` into a singleton both services share:
- `ActiveRun` gains a `Scope`. The duplicate check becomes "one run per **(journal, scope, date)**".
- `MaxConcurrentRuns = 2` stays, shared across scopes, so a scheduled brief and a day review can't exceed it together.
- Public surface: `Start(AiReviewRun run, AiRequest request, Func<string, bool> outputIsValid)`, `GetProgress`, `Cancel`, `IsRunning(journalId, scope, date)`, `ActiveRunId(journalId, scope, date)`, `internal WaitForRunAsync`.
- `ExecuteAsync` moves here unchanged, except that it calls `outputIsValid(result.Text)` for its warning log instead of `DayReviewOutput.TryParse`.
- `FailInterruptedAiReviewRuns()` moves to the runner's constructor, so it runs once.

`AiReviewService` keeps its public API and delegates to the runner, with `outputIsValid = text => DayReviewOutput.TryParse(text) is not null`. **Existing `AiReviewTests` must pass unchanged.** Update their `CreateService` helper only if the constructor change forces it.

Register in `Program.cs` next to `AiReviewService`: `builder.Services.AddSingleton<AiRunRunner>();`.

### 2.2 `Core/AiReviewModels.cs`
```csharp
public static class AiRunScopes
{
    public const string Day = "day";
    public const string NextDay = "next_day";
}
```
Replace the literal `"day"` in `AiReviewService` and in `AiReviewRun.Scope`'s default with `AiRunScopes.Day`.

### 2.3 `Data/TradeFoundryDb.AiReviews.cs`
- `GetAiReviewRuns(Guid journalId, string scope, DateOnly date, int limit = 20)`. `GetAiReviewRunsForDay` becomes a one-line call with `AiRunScopes.Day`.
- `IReadOnlyDictionary<DateOnly, AiReviewRun> GetLatestCompletedAiReviewRuns(Guid journalId, string scope, DateOnly from, DateOnly to)`: the newest `completed` run per date, used to feed day reviews into the brief. One query, ordered by `review_date, created_utc DESC`; keep the first per date.
- The existing index `ix_ai_review_runs_day (journal_id, review_date, created_utc DESC)` covers both. No schema change.

### 2.4 `Services/Ai/AiPromptLibrary.cs`
Add a `scope` parameter (default `AiRunScopes.Day`) to `List`, `GetDefault`, `SetDefault`, and `Create`. The default-prompt setting key becomes `ai_default_{scope}_prompt`, and `day` keeps the existing `ai_default_day_prompt` key so saved defaults survive. Built-ins come from a per-scope list. The Settings UI stays day-only until §8.2.

---

## 3. Deterministic statistics — new `Services/NextDayBriefStatistics.cs`

A pure static class. Nothing here touches the database, so it's fully unit-testable. Inputs:

```csharp
public sealed class NextDayBriefInput
{
    public DateOnly TargetDate { get; init; }
    public string TimeZoneId { get; init; } = "UTC";
    public IReadOnlyList<Trade> Trades { get; init; } = [];            // closed, entry local date < TargetDate
    public DailyLimitSettings Limits { get; init; } = new();
    public IReadOnlyDictionary<string, TradeReviewAnnotation> Annotations { get; init; } = new Dictionary<string, TradeReviewAnnotation>();
    public IReadOnlyDictionary<DateOnly, DailyRating> Ratings { get; init; } = new Dictionary<DateOnly, DailyRating>();
    public IReadOnlyList<MarketDayFeature> MarketDays { get; init; } = [];  // classified, TradeDate < TargetDate
    public int LookbackSessions { get; init; } = 5;     // 3..10
    public int BaselineCalendarDays { get; init; } = 90;
}
```

Build the daily series with `DailyTradeAggregation.Build(trades, timeZoneId)`, as `Pages/Review.cshtml.cs` does.

### 3.1 Windows
- **Recent**: the last `LookbackSessions` dates with completed trades before the target.
- **Baseline**: sessions within `BaselineCalendarDays` before the first recent session, **excluding** the recent window, so the comparison isn't contaminated.
- **All time**: everything before the target.

For each window, `BehaviorWindow`: sessions, trades, median trades per session, win rate, average win, average loss, expectancy per trade, **break-even win rate** = `|avgLoss| / (avgWin + |avgLoss|)`, median winner and median loser (points and currency), average contracts, median first-entry and last-exit local time, sessions with a revenge-window re-entry (`Limits.RevengeWindowMinutes`, same rule as `DayStatistics`), sessions that hit `MaxDailyLoss`, median give-back (peak minus close of cumulative realized P&L), R coverage, and the share of trades with a review note.

### 3.2 Signals (`BehaviorSignal(Key, Text, Recent, Baseline, Severity)`)
Each signal has a stable key such as `signal:trades_per_session_up`, and each fires only past its threshold. Thresholds are constants at the top of the file:

| Key | Fires when |
|---|---|
| `trades_per_session_up` | recent median ≥ 1.5 × baseline median, and recent ≥ baseline + 2 |
| `size_up` | recent average contracts ≥ 1.25 × baseline |
| `revenge_reentries` | revenge re-entries on ≥ 2 recent sessions |
| `max_loss_hit` | `MaxDailyLoss` hit on any recent session |
| `entries_earlier` / `exits_later` | median first entry ≥ 15 min earlier / last exit ≥ 30 min later than baseline |
| `below_break_even` | recent win rate < recent break-even win rate (and ≥ 10 recent trades) |
| `outsized_loser` | largest recent loss ≥ 2 × baseline average loss |
| `give_back_up` | recent median give-back ≥ 1.5 × baseline, and > 0 |
| `reviews_lapsed` | no review note on the last ≥ 3 sessions |
| `red_streak` | current streak is ≥ 2 red sessions (value = streak length) |

### 3.3 Cohorts (`Cohort(Key, Label, Sessions, Trades, GreenRate, GreenInterval, AvgNetPerSession, AvgTradesPerSession, Reliability)`)
All are computed from all-time history before the target:
- `cohort:weekday`: sessions on the target's weekday.
- `cohort:after_red` / `cohort:after_red_streak` / `cohort:after_green`: whichever matches the current streak.
- `cohort:after_max_loss`: only when the last session hit `MaxDailyLoss`.
- `cohort:market_type_{trend|range|…}`: the trader's sessions grouped by that day's `MarketType`, joined on `MarketDay.TradeDate`. The type of tomorrow is unknown, so all groups are listed.
- `cohort:gap_{up|down|none}`: grouped by `GapDirection`. Tomorrow's gap is unknown, so all branches are listed.
- `cohort:hour_{HHmm}`: trades by 30-minute entry bucket in the journal's time zone (trade-level, last 90 days), with n and net.

`GreenInterval` uses `ProbabilityMath.WilsonInterval` (internal, in `Services/MarketRegime.cs`).
Reliability: session cohorts are `usable` at ≥ 15 sessions, `weak` at 8–14, and `too_small` below 8. Trade-level cohorts are `usable` at ≥ 30, `weak` at 15–29, and `too_small` below 15. Constants again.

### 3.4 Output
`NextDayBriefStats { Recent, Baseline, AllTime, Signals, Cohorts, StreakAtTarget }`. Every line the bundle prints and the manifest stores comes from here.

### 3.5 Tests — new `tests/TradeFoundry.Tests/NextDayBriefStatisticsTests.cs`
Build trades in memory, as `DayStatisticsTests` does. Cover:
- the windows exclude the target date and later, and the baseline excludes the recent window;
- the break-even win rate formula;
- each signal fires exactly at its threshold and not one step below;
- reliability boundaries (7/8/14/15 sessions);
- the streak cohort picks the right branch;
- the market-type and gap cohorts with and without market days;
- the Wilson interval is present;
- an empty history produces empty windows without throwing.

---

## 4. Bundle, prompt, schema, and service

### 4.1 `Services/Ai/NextDayBriefBundleBuilder.cs` (new)
Constructor dependencies: `TradeFoundryDb`, `TradeReviewService`, `TradingSetupService`, `MarketProbabilityService`, `JournalAnalysisService`.

`NextDayBriefBundle Describe(Guid journalId, DateOnly target, int lookbackSessions)` gathers:
1. `GetAllTrades(journalId)`, filtered to closed trades with entry local date < target. Annotations come from `GetTradeReviewAnnotations`, ratings from `GetDailyRatings`, limits from `GetDailyLimitSettings`.
2. Market days: move `DayStatsViewModel.LoadMarketDays` into an internal static helper (`Services/MarketDayLookup.cs`, `ForTrades(market, journalId, asOf, trades)`) and call it from both places. Use `AsOfDate = target`.
3. `NextDayBriefStatistics.Build(...)`.
4. For each recent session: `TradeReviewService.GetDay(journalId, date)` for its trades, notes, tags, grades, and daily journal. Then `GetLatestCompletedAiReviewRuns(journalId, AiRunScopes.Day, firstRecent, lastRecent)`, parsed with `DayReviewOutput.TryParse`.
5. Setups: `TradingSetupService.GetPerformance(journalId, t => entry < target)` for all time, and again with `t => in the last 20 sessions` for the recent view. Include only setups with a trade in the last 20 sessions.
6. Tags: `TagPerformanceReport.Load` with an unfiltered `JournalFilterScope` ending the day before the target. Take the top 5 ranked trade tags that are known beforehand, with n.
7. Market base rates: `MarketProbabilityService.GetProbabilities(journalId, new MarketProbabilityQuery { AsOfDate = target, DayOfWeek = target.DayOfWeek })`. Run a second query with `VolatilityRegime = lastClassifiedDay.VolatilityRegime`, labeled "if volatility stays {regime}". Catch the same exceptions `LoadMarketDays` catches. Market context is optional.
8. Data gaps: `JournalAnalysisService.GetDataGaps(journalId, trades)`.
9. The open experiment, in priority order: the last session's **plan** experiment and result (Phase 2), else the last session's brief experiment, else the last AI day review's `next_session_experiment`. Record which source was used.

Evidence text. Wrap it in `<journal_evidence>` and escape inner tags with the same `EvidenceTag()` replacement as `DayReviewBundleBuilder`; reuse it by making that regex and `OneLine`/`Money`/`Local` `internal static`:
```
# Next-day brief for 2026-12-07 (Monday)
Journal … · times are America/New_York · evidence covers sessions before 2026-12-07 only

## Trader's rules (journal settings)
## Open experiment            (source: plan | brief | day review | none; trader's result if recorded)
## Behavior: recent 5 sessions vs 90-day baseline vs all time   (table; break-even win rate shown beside win rate)
## Signals                    (signal:… key · text · recent vs baseline)
## Conditions for Monday       (cohort:… key · label · n · green rate [Wilson] · avg net · reliability)
## Market base rates (historical, ES/MES, not a forecast)
## Setups: recent 20 sessions vs all time
## Tags known before entry (top 5, with n)
## Last 5 sessions, newest first
### 2026-12-04 (Friday) · net · trades W/L · rating · day tags · DayStatistics flags
- Daily journal (plain text, ≤ 1,500 chars)
- Trades, one line each: time · instrument dir qty · net · R · MAE/MFE pts · exit type · setup · tags · emotion · grades
  - mistakes / lessons quoted, ≤ 400 chars each
- AI day review (if any): summary · process issues · experiment
## Data gaps
```
- Soft cap: 60,000 evidence characters. When over, collapse the oldest sessions' trade lines to their one-line session summary and add a manifest warning.
- `NextDayBriefManifest`: `TargetDate`, `LookbackSessions`, `Sessions` (dates), `Trades` (review key → date and label, for links), `Signals` and `Cohorts` (key, text, n, reliability: so the page can show the number behind each claim), `RulesSnapshot` (`DailyLimitSettings` at run time), `ExperimentSource`, `EvidenceCharacters`, `EstimatedInputTokens` (reuse `DayReviewBundleBuilder.EstimateTextTokens`), and `Warnings`. `HasContent => Sessions.Count > 0`. JSON round-trip like `DayReviewManifest`.
- `BuildRequest(bundle, model, effort, instructions)` returns `(AiRequest, hash)`. The hash covers the evidence text and the instructions, as the day review's does. The output schema is `next_day_brief`.

### 4.2 `Services/Ai/NextDayBriefPrompts.cs` (new)
Built-in prompt `builtin:next-day:v1`, **"Balanced next-day brief"**:

> You are an experienced trading coach preparing a trader for their next session on {{date}} ({{weekday}}). Use their recent sessions, their long-run baseline, and the conditions listed to decide what matters most tomorrow. Lead with the single most important focus. Prefer a few specific, well-supported points over many general ones. Write to the trader in the second person, plainly and briefly; they will read this right before trading.

Rules appended after `AiReviewPrompts.Boundary` (always, like the boundary):
- Evidence covers only sessions before the target date.
- Every item must cite at least one evidence id from the bundle: a review key, a session date (`YYYY-MM-DD`), or a `signal:` or `cohort:` id.
- Use the reliability given for each cohort. Never draw a conclusion from a `too_small` cohort. Call a `weak` cohort weak.
- Market base rates are historical frequencies, not a forecast. Don't predict direction, levels, or price.
- Guardrails must be equal to or tighter than the trader's rules. Give the reason for any tightening. Leave a guardrail null when the evidence doesn't call for one and the trader has no rule.
- Give at most three things that worked, three watch-outs, and three if-then rules. Prefer behavior the trader controls over P&L targets.
- If an experiment is open and has run on fewer than three sessions, carry it over unless the evidence shows it hurts.

`BuildInstructions` mirrors `AiReviewPrompts.BuildInstructions` (render placeholders, append rules and extra instruction, end with the JSON-only line).

**Strict schema `next_day_brief`.** Every object closes `additionalProperties` and requires all of its properties. Don't rely on `minItems`/`maxItems`; caps are enforced in `Normalize`.
```json
{
  "headline": "string — one sentence",
  "last_experiment_check": { "status": "none|followed|partly|not_followed|unknown", "note": "string" },
  "worked_recently": [ { "observation": "string", "evidence": ["string"] } ],
  "watch_outs":      [ { "observation": "string", "trigger": "string", "evidence": ["string"] } ],
  "conditions":      [ { "condition": "string", "history": "string", "reliability": "usable|weak|too_small", "evidence": ["string"] } ],
  "setups":          [ { "setup": "string", "stance": "favor|normal|caution", "reason": "string", "evidence": ["string"] } ],
  "if_then_rules":   [ { "if": "string", "then": "string", "why": "string" } ],
  "guardrails": { "max_loss": "number|null", "max_trades": "integer|null", "stop_time": "string (HH:mm or empty)", "reason": "string" },
  "experiment": { "experiment": "string", "rationale": "string", "success_measure": "string", "carried_over": "boolean" },
  "missing_evidence": ["string"]
}
```
Write it as a real JSON schema string like `AiReviewPrompts.DayReviewSchema()`, with `["number","null"]` and `["integer","null"]` for the nullable guardrails. `FakeAiReviewProvider.SchemaInstance` already handles type arrays.

**`NextDayBriefOutput`**: records with `JsonPropertyName`, plus:
- `TryParse(string?)`: null-safe defaults, like `DayReviewOutput.TryParse`.
- `Normalize(NextDayBriefManifest manifest)` returns a view model. It never mutates stored text.
  - Cap `worked_recently`, `watch_outs`, and `if_then_rules` at 3, and `conditions` and `setups` at 5.
  - Mark each evidence id as known (a manifest trade, session, signal, or cohort) or unknown. An item with no known id gets `Uncited = true` and renders with a muted "no evidence cited" note. It is not dropped.
  - A condition citing a cohort the manifest labels `weak` or `too_small` is downgraded to the manifest's label.
  - Guardrails: a `max_loss` ≤ 0 becomes null. A `max_loss` above `RulesSnapshot.MaxDailyLoss` is clamped and gets `Clamped = true`. A `max_trades` ≤ 0 becomes null. A `stop_time` that isn't `HH:mm` becomes empty.
- `ToMarkdown(DateOnly target)` for Copy, mirroring `DayReviewOutput.ToMarkdown`.

### 4.3 `Services/Ai/NextDayBriefService.cs` (new)
Mirrors `AiReviewService`, backed by `AiRunRunner`:
- `PreviewAsync(journalId, target, lookback)` returns a `NextDayBriefPreview`: manifest, connection, model, effort, prompts (built-in only until §8.2), runs (`GetAiReviewRuns(journalId, NextDay, target)`), active run id, problem.
- `StartAsync(journalId, target, NextDayBriefStartRequest(PromptId, ExtraInstruction, Lookback))`. It runs the same checks as `StartDayReviewAsync` (enabled, already running for (journal, `next_day`, target), busy, instruction length, connected, model). If `!HasContent`, it throws `AiProviderException("empty_history", "There are no completed sessions before this date to brief from.")`. The text-only model check isn't needed (no images). It inserts an `AiReviewRun` with `Scope = AiRunScopes.NextDay`, `ReviewDate = target`, and starts it with `outputIsValid = t => NextDayBriefOutput.TryParse(t) is not null`.
- `GetProgress`, `Cancel`, `GetRun`, and `DeleteRun` pass through (scope-checked: a day-review run id must not load as a brief).
- `NextDayBriefDates` (static, same file or `Core/`):
  - `After(DateOnly)`: the next Mon–Fri.
  - `Default(DateTimeOffset nowUtc, string timeZoneId)`: per §1, using `TimeZoneCatalog.Resolve`.

### 4.4 Tests — new `tests/TradeFoundry.Tests/NextDayBriefTests.cs`
Use the `AiReviewTests` fixture style with `FakeAiReviewProvider`. Cover:
- **No look-ahead**: a trade on the target date and one after it never appear in the evidence, the stats, or the manifest.
- The latest **completed** day review for a recent session is included. Failed and cancelled runs are ignored.
- A `</journal_evidence>` written in a trade note is escaped.
- The soft cap collapses the oldest sessions and records a warning.
- The same input gives the same hash, and a new import changes it.
- A run is stored with `scope = 'next_day'` and `review_date = target`. `GetAiReviewRunsForDay` doesn't return it, and the day-review `GetRun` handler can't load it.
- The concurrency limit is shared: two day reviews running means a brief start gets `busy`.
- An empty journal gives `empty_history`.
- Fake output parses. `Normalize` caps lists, clamps a `max_loss` above the rule, nulls a `max_loss` of 0 (the fake returns 0), marks unknown evidence as uncited, and downgrades a reliability.
- `NextDayBriefDates`: Fri → Mon, Sat → Mon, 15:59 vs 16:00 local, and a DST-change date.

---

## 5. Page and UI (Phase 1)

### 5.1 `Pages/NextDayBrief.cshtml` + `.cshtml.cs` (new)
Route `@page "/journal/{journalId:guid}/next-day"`, `[Authorize]`, with `?date=yyyy-MM-dd` (default: `NextDayBriefDates.Default`) and `?lookback=3|5|10` (default 5).
- `ViewData["Title"] = "Next-day brief"`, `ViewData["PageKicker"] = "TRADEFOUNDRY / TRADE / NEXT-DAY BRIEF"`, `ViewData["ActiveNav"] = "next-day"`.
- Handlers, named to match `ai-review.js`:
  - `OnGetPanel`
  - `OnPostStart(promptId, extraInstruction, lookback)` returns `{ runId }`, or `{ error, code, usageLimit }` with 400 (same shape as `AiReviewModel.OnPostStartAsync`).
  - `OnGetProgress(runId)`, `OnPostCancel(runId)`, `OnGetRun(runId)`, `OnPostDelete(runId)`.
- Header: the target date as a heading ("Monday, December 7"), a date input and a lookback select that reload the page with query parameters, and the note "Uses all trades in this journal, not the current filter."

### 5.2 `Pages/Shared/_NextDayBriefPanel.cshtml`
Copy the structure of `_AiReviewPanel.cshtml`, keeping its data attributes:
- the `data-ai-review-panel` root with `data-base-path`, `data-date`, and `data-active-run`;
- `data-ai-review-form`, `data-ai-review-start`, `data-ai-review-error`, `data-ai-review-progress`, `data-ai-review-progress-text`, `data-ai-review-cancel`, and `data-ai-review-runs`.

Show:
- the model line and the extra-instruction textarea;
- the token estimate;
- a summary of what's included ("5 sessions · 23 trades · 90-day baseline · 2 day reviews · market data: ES/MES" or "no market data");
- the manifest warnings.

Add `data-running-label="Writing your brief…"` and `data-reading-label="the model is reading your recent sessions"` on the root.

### 5.3 `Pages/Shared/_NextDayBriefRun.cshtml`
An `<article data-ai-review-run="{id}">` with **Copy** (`data-ai-review-copy`, plus a hidden `data-ai-review-markdown` textarea) and **Delete** (`data-ai-review-delete`). Layout, top to bottom:
1. **Headline**: large text, with the model, created time, and token count muted beside it.
2. **Last experiment** check: a status chip and its note.
3. A two-column row: **Watch out** (amber accent: observation, then "Trigger: …") and **Worked recently** (green accent).
4. **If-then rules**: a checklist look, "If … → then …", with *why* muted.
5. **Guardrails**: three figures (max loss, max trades, stop time). Show "tightened from your rule $600" when it's below the rule, and "capped at your rule" when `Clamped`.
6. **Conditions**: each with a reliability chip (usable, weak, too small).
7. **Setups**: favor, normal, and caution chips with the reason.
8. **Experiment**: with "carried over" when true.
9. **Missing evidence**: collapsed `<details>`.

Evidence chips:
- a review key links to `/journal/{id}/review?date={manifest date}&focus={key}`;
- a date links to the Review page for that date;
- a `signal:` or `cohort:` id shows the stored number from the manifest in a popover (reuse the chart-info `i` pattern).

Uncited items carry the muted note.

### 5.4 Wiring
- `wwwroot/js/ai-review.js`: read `panel.dataset.runningLabel || "Reviewing…"` and `panel.dataset.readingLabel || "the model is reading your day"`, and use a `data-delete-confirm` message when present. No other change.
- `Pages/Shared/_Layout.cshtml`: add the nav link after Overview in the TRADE group (a sunrise or compass icon in the same SVG style), shown only when `AiOptions.Enabled`.
- `Pages/Review.cshtml`: next to the **AI review** button, add a **Next-day brief** link to `/journal/{id}/next-day?date={NextDayBriefDates.After(date)}`.
- `Services/CommandPaletteCatalog.cs`: add a "Next-day brief" navigation entry when AI is enabled.
- CSS goes in `wwwroot/css/site.css` next to the `tf-ai-review` rules, or a new `next-day-brief.css` linked like `tags.css` if it grows past about 80 lines. Use the existing tokens and dark theme.

---

## 6. Phase 2: accept the brief as the session's plan

### 6.1 Schema — new `Data/TradeFoundryDb.SessionPlans.cs`
```sql
CREATE TABLE IF NOT EXISTS session_plans (
  id TEXT PRIMARY KEY,
  journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE,
  session_date TEXT NOT NULL,
  revision INTEGER NOT NULL DEFAULT 0,
  source_run_id TEXT NULL REFERENCES ai_review_runs(id) ON DELETE SET NULL,
  focus TEXT NOT NULL DEFAULT '',
  rules_json TEXT NOT NULL DEFAULT '[]',
  max_loss TEXT NULL,
  max_trades INTEGER NULL,
  stop_time TEXT NULL,
  experiment TEXT NOT NULL DEFAULT '',
  success_measure TEXT NOT NULL DEFAULT '',
  experiment_result TEXT NULL CHECK(experiment_result IS NULL OR experiment_result IN ('followed','partly','not_followed')),
  experiment_note TEXT NOT NULL DEFAULT '',
  accepted_utc TEXT NULL,
  updated_utc TEXT NULL,
  UNIQUE(journal_id, session_date));
CREATE TABLE IF NOT EXISTS session_plan_history (
  id TEXT PRIMARY KEY,
  journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE,
  session_date TEXT NOT NULL,
  revision INTEGER NOT NULL,
  action TEXT NOT NULL,
  before_json TEXT NOT NULL DEFAULT '{}',
  after_json TEXT NOT NULL DEFAULT '{}',
  created_utc TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS ix_session_plan_history_date ON session_plan_history(journal_id, session_date, revision DESC);
```
- Model it on `Data/TradeFoundryDb.DailyRatings.cs`: optimistic `expectedRevision`, every save and conflict recorded in the history.
- Call `InitializeSessionPlans(connection)` from `Initialize` after `InitializeAiPrompts`.
- **Bump `SchemaVersion` to 8** with the remark `8: session_plans and session_plan_history.`
- Validation (user-facing `InvalidOperationException` messages):
  - `max_loss` > 0, and ≤ `MaxDailyLoss` when a rule is set: "Your journal's max daily loss is $600. A plan can tighten it, not loosen it."
  - `max_trades` from 1 to 50; `stop_time` is `HH:mm`;
  - at most 5 rules, each `if`/`then` ≤ 200 characters; `focus` ≤ 200; `experiment` ≤ 400.
- Methods: `GetSessionPlan`, `GetSessionPlans(journalId, from, to)`, `SaveSessionPlan(journalId, date, SessionPlanDraft, expectedRevision, action)`, `SaveExperimentResult(journalId, date, result, note, expectedRevision)`.

### 6.2 `Services/SessionPlanCheck.cs`
Pure. Given a plan, the day's completed trades, and the time zone, it returns `DayFlag`s with the same record type as `DayStatistics`:
- "Max 4 trades: took 6" (warn), or "Max 4 trades: took 3" (ok).
- "Out by 10:30: 2 entries after" (warn).
- "Max loss $400: the day's realized low was −$520" (warn; the low is the minimum running sum of closed-trade net P&L).
- "Plan edited after the first entry (09:41)" (info, from history `created_utc` vs the first entry).

### 6.3 UI and the loop
- **Brief page**: each completed run gets **Use as plan for {date}**. It opens a small editable form pre-filled from the normalized brief (headline → focus, if-then rules, guardrails, experiment) and saves with `source_run_id`. An existing plan shows its revision and offers **Replace**.
- **Review page**: a new `_SessionPlan.cshtml` card above the day stats for that date. It shows the focus, the rules as a read-only checklist, the guardrail check flags, and the experiment with **Followed / Partly / Not followed** buttons and a note (`SaveExperimentResult`). The trader can also write a plan by hand here with no brief.
- **Day review bundle**: in `DayReviewBundleBuilder.BuildEvidence`, add `## Trader's plan for this session` (focus, rules, guardrails and their check results, experiment and result) when a plan exists. Pass the plan in through `Describe`, an optional parameter fetched by `AiReviewService`. The default day prompt already asks whether the trader "followed the trader's stated plan".
- **Next brief**: the open experiment comes from the last session's plan (§4.1 step 9). Add `## Last session's plan vs what happened`, with the `SessionPlanCheck` flags.
- **Overview** (`Pages/Index.cshtml`): a "Next-day brief" card for `NextDayBriefDates.Default`.
  - With a completed brief: the headline, the guardrails, the first watch-out, and a link.
  - With none, but AI enabled and connected: a **Write tomorrow's brief** link to the page.
  - Otherwise the card is hidden.

### 6.4 Tests — new `tests/TradeFoundry.Tests/SessionPlanTests.cs`
- Save, read, and revision conflict; history rows.
- A looser-than-rule `max_loss` is rejected; validation limits.
- Deleting the source run leaves the plan, with `source_run_id` set to NULL.
- Each `SessionPlanCheck` flag, at and around its threshold.
- The day review evidence includes the plan section only when a plan exists.
- The next brief uses the plan's experiment and result.

---

## 7. Phase 3: scheduled briefs

- **Per-journal settings**: an app setting `next_day_brief:{journalId:D}` holding JSON `{ "auto": false, "time": "17:30", "lookback": 5 }`, read and written with `GetAppSetting`/`SetAppSetting`. No schema change. UI: a **NEXT-DAY BRIEF** card in `Pages/Settings/Ai.cshtml` for the active journal, with automatic on/off, local time, and lookback.
- **`Services/Ai/NextDayBriefScheduler.cs`**: a `BackgroundService` using the injected `TimeProvider`, following `BackupScheduler`'s loop and wake handling. Every minute, for each journal with `auto`:
  1. If local time ≥ `time`, the target is `NextDayBriefDates.After(today)`. When woken after sleep, still run while local time is before 09:30 on the target date.
  2. Skip when the site is in maintenance (`AppActivityGate.InMaintenance`), when a brief for the target is running, or when the latest completed brief for the target has the **same bundle hash** as a fresh `Describe`. Re-running after a late import is intended.
  3. Skip and post one notice per day when the provider can't run or hits the usage limit.
  4. Otherwise call `NextDayBriefService.StartAsync` with the built-in default prompt.
- **Notification**: a `NextDayBriefNotices` singleton holds the newest ready run per journal. `_Layout.cshtml` renders `<div class="alert alert-info" data-notification-key="next-day-brief:{runId}" data-notification-href="/journal/{id}/next-day?date=…">Your brief for Monday is ready.</div>`, next to the import notices. The existing notification panel handles dismissal.
- **Tests**: use a fake `TimeProvider`. Cover:
  - one run after the configured time and none before;
  - an unchanged hash is skipped, and a new import causes a re-run;
  - a provider that can't run gives a notice and no run;
  - maintenance is skipped;
  - wake after sleep before 09:30 runs, after 09:30 doesn't.

---

## 8. Phase 4: feedback and custom prompts

### 8.1 Feedback on brief items
```sql
CREATE TABLE IF NOT EXISTS ai_brief_feedback (
  run_id TEXT NOT NULL REFERENCES ai_review_runs(id) ON DELETE CASCADE,
  item TEXT NOT NULL,              -- "watch_outs/0", "if_then_rules/2", "conditions/1", …
  useful INTEGER NULL CHECK(useful IS NULL OR useful IN (0,1)),
  outcome TEXT NULL CHECK(outcome IS NULL OR outcome IN ('happened','did_not','not_applicable')),
  updated_utc TEXT NOT NULL,
  PRIMARY KEY(run_id, item));
```
- **Bump `SchemaVersion`** with the remark `ai_brief_feedback`. If Phases 2 and 4 ship in the same release, one bump to 8 covers both tables.
- This is a separate layer, so runs stay immutable. Journal scoping goes through a join on `ai_review_runs.journal_id`.
- UI:
  - 👍 / 👎 on every item;
  - on watch-outs, once the brief's session date has passed, **Happened / Didn't / N/A**;
  - a one-line readout on the page: "Last 30 briefs: 41 watch-outs · 17 happened · 12 didn't · 12 unmarked · 8 items marked not useful."
- Bundle: add `## Trader's feedback on recent briefs`, with the watch-out hit rate and the text of up to 10 recent items marked not useful. The prompt gets one more rule: avoid repeating advice the trader marked not useful unless new evidence supports it.

### 8.2 Custom brief prompts
- `Pages/Settings/Ai.cshtml` gets a second prompts section, **Next-day brief prompts**, built on the scope-aware `AiPromptLibrary` from §2.4.
- Placeholders for this scope: `date`, `weekday`, `journal`, `currency`, `timezone`, `lookback_sessions`, `last_session`.
- `AiPromptLibrary.Placeholders` and `UnknownPlaceholders` become scope-aware.
- The brief panel shows a prompt select like the day review panel.

---

## 9. Steps (commit after each; each leaves the app working)
**Phase 1: on-demand brief**
1. Refactor: `AiRunRunner`, `AiRunScopes`, scope-aware DB methods and prompt library (§2). All existing tests pass.
2. `NextDayBriefStatistics` + tests (§3).
3. Bundle builder, manifest, `MarketDayLookup` extraction + tests (§4.1, the bundle parts of §4.4).
4. Prompt, schema, output and `Normalize`, service, dates + tests (§4.2–4.4).
5. Page, partials, nav, Review link, palette entry, `ai-review.js` labels, CSS (§5). Smoke test (§10).

**Phase 2: plan and loop**

6. `session_plans` schema (version 8), data methods + tests (§6.1, §6.4).
7. **Use as plan**, the Review plan card, `SessionPlanCheck`, the plan in the day review bundle, the last plan in the next brief (§6.2–6.3).
8. Overview card (§6.3).

**Phase 3: scheduled**

9. Settings card, scheduler, notices + tests (§7).

**Phase 4: feedback and prompts**

10. Feedback table, UI, readout, and bundle section (§8.1).
11. Custom brief prompts (§8.2).

## 10. Validation (follow AGENTS.md exactly)
- Build and test into a unique `.codex-build\<run>\` output. Run the host from that output on a unique port with:
  - `Storage__DataDirectory` pointing at a fresh directory;
  - `Benchmark__AutomaticRefresh=false` and `Mcp__Enabled=false`;
  - `Ai__Enabled=true` and `Ai__Provider=fake` (the deterministic offline provider; nothing leaves the machine).
- Import `Samples/NinjaTrader Executions Export.csv`. Import `Samples/phase1-bars.example.csv` too, if it gives Market Regime days, so the market cohorts are exercised. Also check the "no market data" path without it.
- Browser smoke checklist:
  - [ ] **Next-day brief** is in the TRADE group after Overview, and hidden with `Ai__Enabled=false`.
  - [ ] The page opens on the right default date (check before and after 16:00 local, or set the date input). The date input and lookback select reload correctly.
  - [ ] The summary line counts match the imported data. A date before the first trade shows the "no completed sessions" error.
  - [ ] **Generate**: the progress text uses the brief labels, the run renders every section, and Copy puts Markdown on the clipboard.
  - [ ] Evidence chips: a review key opens the right trade on the Review page; a date opens that day; a `cohort:` chip shows its stored numbers.
  - [ ] The fake provider's `max_loss` of 0 renders as "no max loss", and an uncited item shows the muted note.
  - [ ] Delete removes the run. A day-review run id passed to the brief's `Run` handler returns 404.
  - [ ] The Review page's **Next-day brief** link lands on the next weekday.
  - [ ] An **AI review** on the Review page still works end to end (refactor regression).
  - [ ] Narrow viewport (~400px): no horizontal scroll, and the cards stack.
  - [ ] No console errors on the brief page, Review, or Overview.
  - Phase 2 adds:
    - [ ] Use as plan → the plan card shows on Review for that date.
    - [ ] A looser max loss is rejected.
    - [ ] The experiment buttons save.
    - [ ] A day review's evidence includes the plan.
- Stop only the disposable host you started.

## 11. Out of scope (later candidates)
- **Economic event calendar** (FOMC, CPI, NFP, OPEX, holidays) and "your record on CPI days" cohorts. This is the most valuable follow-up.
- A pre-open refresh using overnight bars (needs bars imported before the open).
- Regime transition odds (tomorrow's type given today's).
- Chart images in the brief.
- Tray toasts: the tray has no notification mechanism today.
- Live in-session guardrail alerts that read `session_plans`: a separate feature that this plan's guardrails make possible.
- Detecting stop moves from Sierra order events.
- An MCP `get_next_day_brief` tool.
- Publishing briefs to the public journal. Never add briefs or plans to `PublicationExportService`.
