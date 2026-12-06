using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TradeFoundry.Data;

public static class BriefItemOutcomes
{
    public const string Happened = "happened";
    public const string DidNot = "did_not";
    public const string NotApplicable = "not_applicable";

    public static bool IsValid(string? value) => value is null or Happened or DidNot or NotApplicable;
}

/// <summary>The trader's verdict on one item of a next-day brief. Runs stay immutable; feedback is its own layer.</summary>
public sealed record AiBriefFeedback(Guid RunId, string Item, bool? Useful, string? Outcome, DateTimeOffset UpdatedUtc);

/// <summary>Feedback joined with the brief it belongs to, for summaries and the next brief's evidence.</summary>
public sealed record AiBriefFeedbackRow(AiBriefFeedback Feedback, DateOnly SessionDate, string OutputText);

public sealed partial class TradeFoundryDb
{
    public const int MaxBriefFeedbackItemLength = 40;

    private static void InitializeAiBriefFeedback(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS ai_brief_feedback (
                run_id TEXT NOT NULL REFERENCES ai_review_runs(id) ON DELETE CASCADE,
                item TEXT NOT NULL,
                useful INTEGER NULL CHECK(useful IS NULL OR useful IN (0,1)),
                outcome TEXT NULL CHECK(outcome IS NULL OR outcome IN ('happened','did_not','not_applicable')),
                updated_utc TEXT NOT NULL,
                PRIMARY KEY(run_id, item));
            """;
        command.ExecuteNonQuery();
    }

    public IReadOnlyDictionary<string, AiBriefFeedback> GetAiBriefFeedback(Guid journalId, Guid runId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.run_id, f.item, f.useful, f.outcome, f.updated_utc FROM ai_brief_feedback f
            JOIN ai_review_runs r ON r.id = f.run_id WHERE f.run_id = $run AND r.journal_id = $journal
            """;
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var feedback = new Dictionary<string, AiBriefFeedback>(StringComparer.Ordinal);
        while (reader.Read()) feedback[reader.GetString(1)] = ReadAiBriefFeedback(reader);
        return feedback;
    }

    /// <summary>Feedback on this journal's briefs whose session is before <paramref name="before"/>, newest session first.</summary>
    public IReadOnlyList<AiBriefFeedbackRow> GetRecentAiBriefFeedback(Guid journalId, DateOnly before, int briefLimit = 30)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.run_id, f.item, f.useful, f.outcome, f.updated_utc, r.review_date, r.output_text FROM ai_brief_feedback f
            JOIN ai_review_runs r ON r.id = f.run_id
            WHERE r.journal_id = $journal AND r.scope = 'next_day' AND r.review_date < $before
              AND r.id IN (SELECT id FROM ai_review_runs WHERE journal_id = $journal AND scope = 'next_day' AND status = 'completed' AND review_date < $before
                           ORDER BY review_date DESC, created_utc DESC LIMIT $limit)
            ORDER BY r.review_date DESC, f.updated_utc DESC
            """;
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$before", before.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$limit", briefLimit);
        using var reader = command.ExecuteReader();
        var rows = new List<AiBriefFeedbackRow>();
        while (reader.Read())
            rows.Add(new AiBriefFeedbackRow(ReadAiBriefFeedback(reader), DateOnly.ParseExact(reader.GetString(5), "yyyy-MM-dd", CultureInfo.InvariantCulture), reader.GetString(6)));
        return rows;
    }

    /// <summary>Sets or clears one item's verdicts. Both null removes the row. Returns false when the run isn't this journal's brief.</summary>
    public bool SetAiBriefFeedback(Guid journalId, Guid runId, string item, bool? useful, string? outcome)
    {
        if (string.IsNullOrWhiteSpace(item) || item.Length > MaxBriefFeedbackItemLength) throw new ArgumentException("Unknown brief item.", nameof(item));
        if (!BriefItemOutcomes.IsValid(outcome)) throw new ArgumentException("Unknown outcome.", nameof(outcome));
        if (GetAiReviewRun(journalId, runId) is not { Scope: "next_day" }) return false;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        if (useful is null && outcome is null)
        {
            command.CommandText = "DELETE FROM ai_brief_feedback WHERE run_id = $run AND item = $item";
        }
        else
        {
            command.CommandText = """
                INSERT INTO ai_brief_feedback (run_id, item, useful, outcome, updated_utc) VALUES ($run, $item, $useful, $outcome, $updated)
                ON CONFLICT(run_id, item) DO UPDATE SET useful = excluded.useful, outcome = excluded.outcome, updated_utc = excluded.updated_utc
                """;
            command.Parameters.AddWithValue("$useful", useful is { } value ? (value ? 1 : 0) : DBNull.Value);
            command.Parameters.AddWithValue("$outcome", (object?)outcome ?? DBNull.Value);
            command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        }
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        command.Parameters.AddWithValue("$item", item);
        command.ExecuteNonQuery();
        return true;
    }

    private static AiBriefFeedback ReadAiBriefFeedback(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetInt64(2) != 0,
        reader.IsDBNull(3) ? null : reader.GetString(3),
        ParseDate(reader.GetString(4)));
}
