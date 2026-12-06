using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradeFoundry.Core;
using TradeFoundry.Data;

namespace TradeFoundry.Services.Ai;

/// <summary>
/// Streams AI runs of every scope (day reviews, next-day briefs) in the background and records the result in
/// <c>ai_review_runs</c>. One run per journal, scope and date at a time; at most <see cref="MaxConcurrentRuns"/> overall.
/// Progress is kept in memory while a run streams.
/// </summary>
public sealed class AiRunRunner
{
    public const int MaxConcurrentRuns = 2;

    private readonly TradeFoundryDb _database;
    private readonly IAiReviewProvider _provider;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, ActiveRun> _active = new();

    private sealed class ActiveRun(Guid journalId, string scope, DateOnly date, CancellationTokenSource cancellation)
    {
        public Guid JournalId { get; } = journalId;
        public string Scope { get; } = scope;
        public DateOnly Date { get; } = date;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Stopwatch Elapsed { get; } = Stopwatch.StartNew();
        public int Characters;
        public Task Completion = Task.CompletedTask;
    }

    public AiRunRunner(TradeFoundryDb database, IAiReviewProvider provider, ILogger<AiRunRunner>? logger = null)
    {
        _database = database;
        _provider = provider;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        var interrupted = _database.FailInterruptedAiReviewRuns();
        if (interrupted > 0) _logger.LogInformation("Marked {Count} interrupted AI run(s) as failed.", interrupted);
    }

    public bool IsRunning(Guid journalId, string scope, DateOnly date) => ActiveRunId(journalId, scope, date) is not null;

    public Guid? ActiveRunId(Guid journalId, string scope, DateOnly date)
    {
        var id = _active.FirstOrDefault(pair => pair.Value.JournalId == journalId && pair.Value.Scope == scope && pair.Value.Date == date).Key;
        return id == Guid.Empty ? null : id;
    }

    /// <summary>Throws the user-facing error when another run of the same kind is going or the runner is full.</summary>
    public void EnsureCanStart(Guid journalId, string scope, DateOnly date, string alreadyRunningMessage)
    {
        if (IsRunning(journalId, scope, date)) throw new AiProviderException("already_running", alreadyRunningMessage);
        if (_active.Count >= MaxConcurrentRuns)
            throw new AiProviderException("busy", "Other AI runs are still going. Try again when they finish.", retryable: true);
    }

    /// <summary>Records the run and starts streaming it. <paramref name="outputIsValid"/> only decides whether a warning is logged.</summary>
    public void Start(AiReviewRun run, AiRequest request, TimeSpan timeout, Func<string, bool> outputIsValid)
    {
        var active = new ActiveRun(run.JournalId, run.Scope, run.ReviewDate, new CancellationTokenSource(timeout));
        if (!_active.TryAdd(run.Id, active)) throw new InvalidOperationException("Run id collision.");
        try
        {
            _database.InsertAiReviewRun(run);
        }
        catch
        {
            _active.TryRemove(run.Id, out _);
            active.Cancellation.Dispose();
            throw;
        }
        active.Completion = Task.Run(() => ExecuteAsync(run, request, active, outputIsValid), CancellationToken.None);
    }

    public AiReviewProgress? GetProgress(Guid journalId, Guid runId, string? scope = null)
    {
        if (_active.TryGetValue(runId, out var active) && active.JournalId == journalId && (scope is null || active.Scope == scope))
            return new AiReviewProgress(runId, AiReviewRunStatus.Running, Volatile.Read(ref active.Characters), active.Elapsed.Elapsed.TotalSeconds, null);
        var run = _database.GetAiReviewRun(journalId, runId);
        if (run is null || (scope is not null && run.Scope != scope)) return null;
        return new AiReviewProgress(runId, run.Status, run.OutputText.Length,
            run.CompletedUtc is { } done ? (done - run.CreatedUtc).TotalSeconds : 0, run.ErrorMessage);
    }

    public bool Cancel(Guid journalId, Guid runId, string? scope = null)
    {
        if (!_active.TryGetValue(runId, out var active) || active.JournalId != journalId || (scope is not null && active.Scope != scope)) return false;
        active.Cancellation.Cancel();
        return true;
    }

    /// <summary>Waits for a background run to finish (tests and shutdown).</summary>
    internal Task WaitForRunAsync(Guid runId) => _active.TryGetValue(runId, out var active) ? active.Completion : Task.CompletedTask;

    private async Task ExecuteAsync(AiReviewRun run, AiRequest request, ActiveRun active, Func<string, bool> outputIsValid)
    {
        var runId = run.Id;
        try
        {
            var result = await _provider.StreamAsync(request, delta => Interlocked.Add(ref active.Characters, delta.Length), active.Cancellation.Token);
            if (!outputIsValid(result.Text)) _logger.LogWarning("AI run {RunId} ({Scope}) returned output that does not match its schema.", runId, run.Scope);
            _database.FinishAiReviewRun(runId, AiReviewRunStatus.Completed, result.Text,
                result.Usage.InputTokens, result.Usage.OutputTokens, result.Usage.ReasoningTokens, null, null);
        }
        catch (AiProviderException ex) when (ex.Code == "cancelled")
        {
            _database.FinishAiReviewRun(runId, AiReviewRunStatus.Cancelled, string.Empty, null, null, null, ex.Code, "Cancelled.");
        }
        catch (AiProviderException ex)
        {
            _database.FinishAiReviewRun(runId, AiReviewRunStatus.Failed, string.Empty, null, null, null, ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            _database.FinishAiReviewRun(runId, AiReviewRunStatus.Cancelled, string.Empty, null, null, null, "cancelled", "Cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI run {RunId} failed unexpectedly.", runId);
            _database.FinishAiReviewRun(runId, AiReviewRunStatus.Failed, string.Empty, null, null, null, "unexpected", "The run failed unexpectedly. Try again.");
        }
        finally
        {
            _active.TryRemove(runId, out _);
            active.Cancellation.Dispose();
            Finished?.Invoke(run);
        }
    }

    /// <summary>Raised after a run reaches a terminal state (used for "brief ready" notices).</summary>
    public event Action<AiReviewRun>? Finished;
}
