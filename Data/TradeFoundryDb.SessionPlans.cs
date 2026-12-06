using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradeFoundry.Core;

namespace TradeFoundry.Data;

public sealed partial class TradeFoundryDb
{
    private const string SessionPlanColumns = "journal_id, session_date, revision, source_run_id, focus, rules_json, max_loss, max_trades, stop_time, experiment, success_measure, experiment_result, experiment_note, accepted_utc, updated_utc";

    private static void InitializeSessionPlans(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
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
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>The plan for a session, or an empty plan (revision 0) when none was saved.</summary>
    public SessionPlan GetSessionPlan(Guid journalId, DateOnly date)
    {
        using var connection = OpenConnection();
        return ReadSessionPlanOrDefault(connection, null, journalId, date);
    }

    public IReadOnlyList<SessionPlan> GetSessionPlans(Guid journalId, DateOnly from, DateOnly to)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionPlanColumns} FROM session_plans WHERE journal_id = $journal AND session_date BETWEEN $from AND $to ORDER BY session_date";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$from", DateText(from));
        command.Parameters.AddWithValue("$to", DateText(to));
        using var reader = command.ExecuteReader();
        var plans = new List<SessionPlan>();
        while (reader.Read()) plans.Add(ReadSessionPlan(reader));
        return plans;
    }

    public IReadOnlyList<SessionPlanHistoryEntry> GetSessionPlanHistory(Guid journalId, DateOnly date)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision, action, created_utc FROM session_plan_history WHERE journal_id = $journal AND session_date = $date ORDER BY created_utc";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", DateText(date));
        using var reader = command.ExecuteReader();
        var entries = new List<SessionPlanHistoryEntry>();
        while (reader.Read()) entries.Add(new SessionPlanHistoryEntry(reader.GetInt32(0), reader.GetString(1), ParseDate(reader.GetString(2))));
        return entries;
    }

    /// <summary>
    /// Saves the plan's content. A plan may tighten the journal's max daily loss but never loosen it. A stale
    /// <paramref name="expectedRevision"/> is recorded as a conflict and nothing changes.
    /// </summary>
    public SessionPlanSaveResult SaveSessionPlan(Guid journalId, DateOnly date, SessionPlanDraft draft, int expectedRevision, string action = "saved")
    {
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var focus = Clean(draft.Focus);
        var experiment = Clean(draft.Experiment);
        var measure = Clean(draft.SuccessMeasure);
        var rules = (draft.Rules ?? Array.Empty<SessionPlanRule>())
            .Select(rule => new SessionPlanRule(Clean(rule.If), Clean(rule.Then)))
            .Where(rule => rule.If.Length > 0 || rule.Then.Length > 0)
            .ToArray();
        var limits = GetDailyLimitSettings(journalId);
        if (focus.Length > SessionPlan.MaxFocusLength) throw new InvalidOperationException($"Keep the focus under {SessionPlan.MaxFocusLength} characters.");
        if (rules.Length > SessionPlan.MaxRules) throw new InvalidOperationException($"A plan can have at most {SessionPlan.MaxRules} if-then rules.");
        if (rules.Any(rule => rule.If.Length == 0 || rule.Then.Length == 0)) throw new InvalidOperationException("Each rule needs both an “if” and a “then”.");
        if (rules.Any(rule => rule.If.Length > SessionPlan.MaxRulePartLength || rule.Then.Length > SessionPlan.MaxRulePartLength))
            throw new InvalidOperationException($"Keep each “if” and “then” under {SessionPlan.MaxRulePartLength} characters.");
        if (draft.MaxLoss is <= 0m) throw new InvalidOperationException("The max loss must be more than zero.");
        if (draft.MaxLoss is { } maxLoss && limits.MaxDailyLoss is { } rule && maxLoss > rule)
            throw new InvalidOperationException($"Your journal's max daily loss is {rule.ToString("0.##", CultureInfo.InvariantCulture)}. A plan can tighten it, not loosen it.");
        if (draft.MaxTrades is < 1 or > SessionPlan.MaxTradesLimit) throw new InvalidOperationException($"Max trades must be between 1 and {SessionPlan.MaxTradesLimit}.");
        if (experiment.Length > SessionPlan.MaxExperimentLength || measure.Length > SessionPlan.MaxExperimentLength)
            throw new InvalidOperationException($"Keep the experiment and its measure under {SessionPlan.MaxExperimentLength} characters each.");

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadSessionPlanOrDefault(connection, transaction, journalId, date);
        var now = DateTimeOffset.UtcNow;
        if (current.Revision != expectedRevision)
        {
            InsertSessionPlanHistory(connection, transaction, journalId, date, current.Revision, "conflict", current, draft, now);
            transaction.Commit();
            return new SessionPlanSaveResult(current, Conflict: true);
        }

        var sourceRunId = draft.SourceRunId ?? current.SourceRunId;
        if (sourceRunId is { } runId && GetAiReviewRun(journalId, runId) is null) sourceRunId = null;
        var saved = new SessionPlan
        {
            JournalId = journalId,
            Date = date,
            Revision = current.Revision + 1,
            SourceRunId = sourceRunId,
            Focus = focus,
            Rules = rules,
            MaxLoss = draft.MaxLoss,
            MaxTrades = draft.MaxTrades,
            StopTime = draft.StopTime,
            Experiment = experiment,
            SuccessMeasure = measure,
            ExperimentResult = current.ExperimentResult,
            ExperimentNote = current.ExperimentNote,
            AcceptedUtc = current.AcceptedUtc ?? now,
            UpdatedUtc = now,
        };
        WriteSessionPlan(connection, transaction, saved);
        InsertSessionPlanHistory(connection, transaction, journalId, date, saved.Revision, action, current, saved, now);
        transaction.Commit();
        return new SessionPlanSaveResult(saved, Conflict: false);
    }

    /// <summary>Records whether the trader followed the plan's experiment. Null clears it.</summary>
    public SessionPlanSaveResult SaveSessionExperimentResult(Guid journalId, DateOnly date, string? result, string? note, int expectedRevision)
    {
        if (!SessionExperimentResults.IsValid(result)) throw new InvalidOperationException("Choose followed, partly, or not followed.");
        var cleanNote = Clean(note);
        if (cleanNote.Length > SessionPlan.MaxNoteLength) throw new InvalidOperationException($"Keep the note under {SessionPlan.MaxNoteLength:N0} characters.");
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadSessionPlanOrDefault(connection, transaction, journalId, date);
        var now = DateTimeOffset.UtcNow;
        if (!current.Exists) throw new InvalidOperationException("Save a plan for this session first.");
        if (current.Revision != expectedRevision)
        {
            InsertSessionPlanHistory(connection, transaction, journalId, date, current.Revision, "conflict", current, new { result, note = cleanNote }, now);
            transaction.Commit();
            return new SessionPlanSaveResult(current, Conflict: true);
        }
        var saved = new SessionPlan
        {
            JournalId = current.JournalId, Date = current.Date, Revision = current.Revision + 1, SourceRunId = current.SourceRunId,
            Focus = current.Focus, Rules = current.Rules, MaxLoss = current.MaxLoss, MaxTrades = current.MaxTrades, StopTime = current.StopTime,
            Experiment = current.Experiment, SuccessMeasure = current.SuccessMeasure, ExperimentResult = result, ExperimentNote = cleanNote,
            AcceptedUtc = current.AcceptedUtc, UpdatedUtc = now,
        };
        WriteSessionPlan(connection, transaction, saved);
        InsertSessionPlanHistory(connection, transaction, journalId, date, saved.Revision, "experiment result", current, saved, now);
        transaction.Commit();
        return new SessionPlanSaveResult(saved, Conflict: false);
    }

    private static void WriteSessionPlan(SqliteConnection connection, SqliteTransaction transaction, SessionPlan plan)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO session_plans (id, {SessionPlanColumns})
            VALUES ($id, $journal, $date, $revision, $source, $focus, $rules, $maxLoss, $maxTrades, $stop, $experiment, $measure, $result, $note, $accepted, $updated)
            ON CONFLICT(journal_id, session_date) DO UPDATE SET revision = excluded.revision, source_run_id = excluded.source_run_id, focus = excluded.focus,
                rules_json = excluded.rules_json, max_loss = excluded.max_loss, max_trades = excluded.max_trades, stop_time = excluded.stop_time,
                experiment = excluded.experiment, success_measure = excluded.success_measure, experiment_result = excluded.experiment_result,
                experiment_note = excluded.experiment_note, accepted_utc = excluded.accepted_utc, updated_utc = excluded.updated_utc
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", plan.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$date", DateText(plan.Date));
        command.Parameters.AddWithValue("$revision", plan.Revision);
        command.Parameters.AddWithValue("$source", plan.SourceRunId is { } source ? source.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$focus", plan.Focus);
        command.Parameters.AddWithValue("$rules", JsonSerializer.Serialize(plan.Rules));
        command.Parameters.AddWithValue("$maxLoss", plan.MaxLoss is { } maxLoss ? maxLoss.ToString(CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$maxTrades", plan.MaxTrades is { } maxTrades ? maxTrades : DBNull.Value);
        command.Parameters.AddWithValue("$stop", plan.StopTime is { } stop ? stop.ToString("HH:mm", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$experiment", plan.Experiment);
        command.Parameters.AddWithValue("$measure", plan.SuccessMeasure);
        command.Parameters.AddWithValue("$result", (object?)plan.ExperimentResult ?? DBNull.Value);
        command.Parameters.AddWithValue("$note", plan.ExperimentNote);
        command.Parameters.AddWithValue("$accepted", plan.AcceptedUtc is { } accepted ? accepted.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$updated", plan.UpdatedUtc is { } updated ? updated.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        command.ExecuteNonQuery();
    }

    private SessionPlan ReadSessionPlanOrDefault(SqliteConnection connection, SqliteTransaction? transaction, Guid journalId, DateOnly date)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {SessionPlanColumns} FROM session_plans WHERE journal_id = $journal AND session_date = $date";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", DateText(date));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSessionPlan(reader) : new SessionPlan { JournalId = journalId, Date = date };
    }

    private static SessionPlan ReadSessionPlan(SqliteDataReader reader)
    {
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        IReadOnlyList<SessionPlanRule> rules;
        try { rules = JsonSerializer.Deserialize<SessionPlanRule[]>(reader.GetString(5)) ?? Array.Empty<SessionPlanRule>(); }
        catch (JsonException) { rules = Array.Empty<SessionPlanRule>(); }
        return new SessionPlan
        {
            JournalId = Guid.Parse(reader.GetString(0)),
            Date = DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            Revision = reader.GetInt32(2),
            SourceRunId = Text(3) is { } source ? Guid.Parse(source) : null,
            Focus = reader.GetString(4),
            Rules = rules,
            MaxLoss = Text(6) is { } maxLoss ? decimal.Parse(maxLoss, CultureInfo.InvariantCulture) : null,
            MaxTrades = reader.IsDBNull(7) ? null : reader.GetInt32(7),
            StopTime = Text(8) is { } stop ? TimeOnly.ParseExact(stop, "HH:mm", CultureInfo.InvariantCulture) : null,
            Experiment = reader.GetString(9),
            SuccessMeasure = reader.GetString(10),
            ExperimentResult = Text(11),
            ExperimentNote = reader.GetString(12),
            AcceptedUtc = Text(13) is { } accepted ? ParseDate(accepted) : null,
            UpdatedUtc = Text(14) is { } updated ? ParseDate(updated) : null,
        };
    }

    private static void InsertSessionPlanHistory(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, DateOnly date, int revision, string action, object before, object after, DateTimeOffset createdUtc)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO session_plan_history (id, journal_id, session_date, revision, action, before_json, after_json, created_utc) VALUES ($id, $journal, $date, $revision, $action, $before, $after, $created)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", DateText(date));
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$action", action.Length > 100 ? action[..100] : action);
        command.Parameters.AddWithValue("$before", JsonSerializer.Serialize(before));
        command.Parameters.AddWithValue("$after", JsonSerializer.Serialize(after));
        command.Parameters.AddWithValue("$created", createdUtc.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static string Clean(string? value) => (value ?? string.Empty).Replace("\r\n", "\n").Trim();

    private static string DateText(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
