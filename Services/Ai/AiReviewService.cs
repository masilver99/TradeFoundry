using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;
using TradeFoundry.Data;

namespace TradeFoundry.Services.Ai;

public sealed record DayReviewStartRequest(string? PromptId, string? ExtraInstruction, AiImageSelection? Images = null);

public sealed record AiReviewProgress(Guid RunId, string Status, int CharactersReceived, double ElapsedSeconds, string? ErrorMessage);

public sealed record DayReviewPreview(
    DayReviewManifest Manifest,
    AiConnectionStatus Connection,
    AiModel? Model,
    string? ReasoningEffort,
    IReadOnlyList<AiReviewPrompt> Prompts,
    string DefaultPromptId,
    IReadOnlyList<AiReviewRun> Runs,
    Guid? ActiveRunId,
    string? Problem,
    int MaxImages);

/// <summary>
/// Runs AI day reviews in the background and records each one immutably in <c>ai_review_runs</c>.
/// One run per journal day at a time; progress is kept in memory while a run streams.
/// </summary>
public sealed class AiReviewService
{
    public const int MaxExtraInstructionLength = 2000;

    private readonly TradeFoundryDb _database;
    private readonly TradeReviewService _reviews;
    private readonly DayReviewBundleBuilder _bundles;
    private readonly IAiReviewProvider _provider;
    private readonly AiPromptLibrary _prompts;
    private readonly AiOptions _options;
    private readonly AiRunRunner _runner;
    private readonly Func<Guid, DateOnly, SessionPlan?>? _planLookup;

    public AiReviewService(TradeFoundryDb database, TradeReviewService reviews, DayReviewBundleBuilder bundles, IAiReviewProvider provider,
        AiPromptLibrary prompts, IOptions<AiOptions> options, ILogger<AiReviewService> logger, AiRunRunner? runner = null)
    {
        _prompts = prompts;
        _database = database;
        _reviews = reviews;
        _bundles = bundles;
        _provider = provider;
        _options = options.Value;
        _runner = runner ?? new AiRunRunner(database, provider);
        _planLookup = (journalId, date) => database.GetSessionPlan(journalId, date);
    }

    public bool Enabled => _options.Enabled;

    internal AiRunRunner Runner => _runner;

    public async Task<DayReviewPreview> PreviewDayAsync(Guid journalId, DateOnly date, CancellationToken cancellationToken)
    {
        var day = _reviews.GetDay(journalId, date);
        var connection = _provider.GetStatus();
        var manifest = _bundles.Describe(day, null, MaxImages, connection.ImageDetail, PlanFor(journalId, date, day)).Manifest;
        AiModel? model = null;
        string? problem = connection.Problem;
        if (connection.CanRun)
        {
            try { model = await AiModelResolver.ResolveAsync(_provider, connection, cancellationToken); }
            catch (AiProviderException ex) { problem = ex.Message; }
        }
        var runs = _database.GetAiReviewRunsForDay(journalId, date);
        var activeRunId = _runner.ActiveRunId(journalId, AiRunScopes.Day, date);
        return new DayReviewPreview(manifest, connection, model, model is null ? null : AiModelResolver.EffectiveEffort(connection, model),
            _prompts.List(), _prompts.GetDefault().Id, runs, activeRunId, problem, MaxImages);
    }

    /// <summary>Builds the bundle, records the run, and starts streaming in the background. Returns the new run.</summary>
    public async Task<AiReviewRun> StartDayReviewAsync(Guid journalId, DateOnly date, DayReviewStartRequest request, CancellationToken cancellationToken)
    {
        if (!_options.Enabled) throw new AiProviderException("disabled", "AI review is turned off.");
        _runner.EnsureCanStart(journalId, AiRunScopes.Day, date, "A review of this day is already running.");

        var extra = (request.ExtraInstruction ?? string.Empty).Trim();
        if (extra.Length > MaxExtraInstructionLength)
            throw new AiProviderException("instruction_too_long", $"Keep the extra instruction under {MaxExtraInstructionLength} characters.");
        var prompt = _prompts.Find(request.PromptId) ?? _prompts.GetDefault();

        var connection = _provider.GetStatus();
        if (!connection.CanRun) throw new AiProviderException("not_connected", connection.Problem ?? "Connect an AI provider in Settings → AI review first.");
        var model = await AiModelResolver.ResolveAsync(_provider, connection, cancellationToken)
            ?? throw new AiProviderException("no_models", "No models are available for this connection.");
        var effort = AiModelResolver.EffectiveEffort(connection, model);

        var day = _reviews.GetDay(journalId, date);
        var bundle = _bundles.Describe(day, request.Images, MaxImages, connection.ImageDetail, PlanFor(journalId, date, day));
        if (!bundle.Manifest.HasContent) throw new AiProviderException("empty_day", "There is nothing to review on this day yet.");
        if (!model.SupportsImages && bundle.Manifest.IncludedImageCount > 0)
            throw new AiProviderException("model_text_only", $"{model.DisplayName} doesn't accept images. Choose another model in Settings → AI review or exclude the images.");

        var context = new AiPromptContext(date, day.Journal.Name, day.Journal.Currency, day.Journal.TimeZone, bundle.Manifest.Trades.Count);
        var instructions = AiReviewPrompts.BuildInstructions(prompt, extra, context);
        var (aiRequest, hash) = await _bundles.BuildRequestAsync(bundle, model.Slug, effort, instructions, cancellationToken, connection.ImageDetail);

        var run = new AiReviewRun
        {
            Id = Guid.NewGuid(),
            JournalId = journalId,
            Scope = AiRunScopes.Day,
            ReviewDate = date,
            PromptId = prompt.Id,
            PromptName = prompt.Name,
            PromptSnapshot = instructions,
            ExtraInstruction = extra,
            Provider = _provider.Id,
            Model = model.Slug,
            ReasoningEffort = effort,
            BundleHash = hash,
            BundleManifestJson = bundle.Manifest.ToJson(),
            Status = AiReviewRunStatus.Running,
            CreatedUtc = DateTimeOffset.UtcNow,
        };
        _runner.Start(run, aiRequest, TimeSpan.FromMinutes(Math.Max(2, _options.RequestTimeoutMinutes + 1)),
            text => DayReviewOutput.TryParse(text) is not null);
        return run;
    }

    public AiReviewProgress? GetProgress(Guid journalId, Guid runId) => _runner.GetProgress(journalId, runId, AiRunScopes.Day);

    public bool Cancel(Guid journalId, Guid runId) => _runner.Cancel(journalId, runId, AiRunScopes.Day);

    public AiReviewRun? GetRun(Guid journalId, Guid runId) =>
        _database.GetAiReviewRun(journalId, runId) is { Scope: AiRunScopes.Day } run ? run : null;

    public bool DeleteRun(Guid journalId, Guid runId) => GetRun(journalId, runId) is not null && _database.DeleteAiReviewRun(journalId, runId);

    /// <summary>Waits for a background run to finish (tests and shutdown).</summary>
    internal Task WaitForRunAsync(Guid runId) => _runner.WaitForRunAsync(runId);

    private int MaxImages => Math.Clamp(_options.MaxImagesPerReview, 0, 50);

    private DayReviewPlanEvidence? PlanFor(Guid journalId, DateOnly date, DailyReviewModel day)
    {
        if (_planLookup?.Invoke(journalId, date) is not { HasContent: true } plan) return null;
        var completed = day.CompletedTrades.Select(t => t.Trade).ToArray();
        var flags = SessionPlanCheck.Check(plan, completed, day.Journal.TimeZone, _database.GetSessionPlanHistory(journalId, date));
        return new DayReviewPlanEvidence(plan, flags);
    }
}

/// <summary>Picks the model and reasoning effort a run uses from the connection's preferences.</summary>
public static class AiModelResolver
{
    public static async Task<AiModel?> ResolveAsync(IAiReviewProvider provider, AiConnectionStatus connection, CancellationToken cancellationToken)
    {
        var models = await provider.ListModelsAsync(cancellationToken);
        return models.FirstOrDefault(m => m.Slug == connection.Model)
            ?? models.FirstOrDefault(m => m.SupportsImages)
            ?? models.FirstOrDefault();
    }

    public static string? EffectiveEffort(AiConnectionStatus connection, AiModel model) =>
        connection.ReasoningEffort is { } effort && model.ReasoningLevels.Contains(effort) ? effort : null;
}
