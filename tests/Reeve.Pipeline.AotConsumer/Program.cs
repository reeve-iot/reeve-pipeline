using System.Runtime.CompilerServices;
using Reeve.Pipeline;

var scenarios = new (string Name, Func<Task<string>> Run)[]
{
    ("native", Native),
    ("forward", Forward),
    ("compensation", Compensation),
    ("irreversible", Irreversible),
    ("definition-changed", DefinitionChanged),
    ("budget", Budget),
    ("invalid-definition", InvalidDefinition),
    ("value-type-context", ValueTypeContext),
};

foreach (var (name, run) in scenarios)
{
    Console.WriteLine($"{name}: {await run()}");
}

static Task<string> Native() =>
    Task.FromResult($"dynamic-code={RuntimeFeature.IsDynamicCodeSupported}");

static async Task<string> Forward()
{
    var log = new List<string>();
    var pipeline = Pipeline<Context>.Resolve(
    [
        new Stage("c", StagePlacement.After("b"), log),
        new Stage("a", StagePlacement.First, log),
        new Stage("b", StagePlacement.After("a"), log) { UpOutcomes = [StageOutcome.Working("busy"), StageOutcome.Done] },
    ]);

    var (journal, results) = await Drive(pipeline, new FixedTime());
    return $"order={string.Join(",", pipeline.Order)} results={string.Join(",", results)} state={journal.State} "
        + $"calls={string.Join(",", log)} fingerprint={journal.DefinitionFingerprint == pipeline.Fingerprint}";
}

static async Task<string> Compensation()
{
    var log = new List<string>();
    var pipeline = Pipeline<Context>.Resolve(
    [
        new Stage("a", StagePlacement.First, log),
        new Stage("b", StagePlacement.After("a"), log),
        new Stage("c", StagePlacement.After("b"), log) { UpOutcomes = [StageOutcome.Failed("no capacity")] },
    ]);

    var (journal, results) = await Drive(pipeline, new FixedTime());
    return $"results={string.Join(",", results)} state={journal.State} calls={string.Join(",", log)} "
        + $"detail={journal.Entries.Last(e => e.State == StageEntryState.Failed).Detail}";
}

static async Task<string> Irreversible()
{
    var log = new List<string>();
    var pipeline = Pipeline<Context>.Resolve(
    [
        new Stage("a", StagePlacement.First, log),
        new Stage("ship", StagePlacement.After("a"), log)
        {
            Reversibility = StageReversibility.IrreversibleOnceEntered("the parcel has left the building"),
        },
        new Stage("c", StagePlacement.After("ship"), log) { UpOutcomes = [StageOutcome.Failed("late")] },
    ]);

    var (journal, results) = await Drive(pipeline, new FixedTime());
    var refused = !PipelineRunner<Context>.CanCompensate(journal, pipeline, out var refusal);
    return $"first={pipeline.FirstIrreversibleStageId} reason={pipeline.FirstIrreversibleReason} "
        + $"results={string.Join(",", results)} state={journal.State} refused={refused} refusal={refusal}";
}

static async Task<string> DefinitionChanged()
{
    var log = new List<string>();
    var original = Pipeline<Context>.Resolve(
    [
        new Stage("a", StagePlacement.First, log),
        new Stage("b", StagePlacement.After("a"), log) { UpOutcomes = [StageOutcome.Working()] },
    ]);
    var changed = Pipeline<Context>.Resolve(
    [
        new Stage("a", StagePlacement.First, log),
        new Stage("x", StagePlacement.After("a"), log),
        new Stage("b", StagePlacement.After("x"), log),
    ]);

    var journal = PipelineJournal.New();
    var runner = new PipelineRunner<Context>(original, new FixedTime());
    for (var i = 0; i < 2; i++)
    {
        journal = (await runner.AdvanceAsync(journal, new Context(), CancellationToken.None)).Journal;
    }

    var tick = await new PipelineRunner<Context>(changed, new FixedTime())
        .AdvanceAsync(journal, new Context(), CancellationToken.None);
    return $"result={tick.Result} sameFingerprint={original.Fingerprint == changed.Fingerprint} calls={log.Count}";
}

static async Task<string> Budget()
{
    var time = new FixedTime();
    var pipeline = Pipeline<Context>.Resolve(
    [
        new Stage("a", StagePlacement.First, [])
        {
            Budget = StageBudget.Of(TimeSpan.FromMinutes(1), StageTimeoutPolicy.FailAndCompensate),
            UpOutcomes = [StageOutcome.Working(), StageOutcome.Working()],
        },
    ]);
    var runner = new PipelineRunner<Context>(pipeline, time);

    var journal = PipelineJournal.New();
    var results = new List<PipelineTickResult>();
    for (var i = 0; i < 5; i++)
    {
        var tick = await runner.AdvanceAsync(journal, new Context(), CancellationToken.None);
        journal = tick.Journal;
        results.Add(tick.Result);
        time.Advance(TimeSpan.FromMinutes(2));
    }

    return $"results={string.Join(",", results)} state={journal.State}";
}

static Task<string> InvalidDefinition()
{
    try
    {
        Pipeline<Context>.Resolve(
        [
            new Stage("a", StagePlacement.First, []),
            new Stage("b", StagePlacement.After("c"), []),
            new Stage("c", StagePlacement.After("b"), []),
        ]);
        return Task.FromResult("accepted");
    }
    catch (PipelineDefinitionException exception)
    {
        return Task.FromResult($"{exception.GetType().Name}: {exception.Message}");
    }
}

static async Task<string> ValueTypeContext()
{
    var pipeline = Pipeline<int>.Resolve([new CountingStage("only")]);
    var runner = new PipelineRunner<int>(pipeline, new FixedTime());
    var tick = await runner.AdvanceAsync(PipelineJournal.New(), 41, CancellationToken.None);
    var done = await runner.AdvanceAsync(tick.Journal, 41, CancellationToken.None);
    return $"first={tick.Result} then={done.Result} detail={tick.Journal.Entries[0].Detail}";
}

static async Task<(PipelineJournal Journal, List<PipelineTickResult> Results)> Drive(
    Pipeline<Context> pipeline, TimeProvider time)
{
    var runner = new PipelineRunner<Context>(pipeline, time);
    var journal = PipelineJournal.New();
    var results = new List<PipelineTickResult>();
    while (!journal.IsTerminal)
    {
        var tick = await runner.AdvanceAsync(journal, new Context(), CancellationToken.None);
        journal = tick.Journal;
        results.Add(tick.Result);
    }

    return (journal, results);
}

internal sealed record Context;

internal sealed class FixedTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class Stage(string id, StagePlacement placement, List<string> log) : IStage<Context>
{
    private int _up;

    public string Id { get; } = id;

    public StagePlacement Placement { get; } = placement;

    public StageReversibility Reversibility { get; init; } = StageReversibility.Reversible;

    public StageBudget Budget { get; init; } = StageBudget.None;

    public StageOutcome[] UpOutcomes { get; init; } = [];

    public ValueTask<StageOutcome> UpAsync(Context context, CancellationToken cancellationToken)
    {
        log.Add($"{Id}:up");
        var outcome = _up < UpOutcomes.Length ? UpOutcomes[_up] : StageOutcome.Done;
        _up++;
        return ValueTask.FromResult(outcome);
    }

    public ValueTask<StageOutcome> DownAsync(Context context, CancellationToken cancellationToken)
    {
        log.Add($"{Id}:down");
        return ValueTask.FromResult(StageOutcome.Done);
    }
}

internal sealed class CountingStage(string id) : IStage<int>
{
    public string Id { get; } = id;

    public StagePlacement Placement => StagePlacement.First;

    public StageReversibility Reversibility => StageReversibility.Reversible;

    public StageBudget Budget => StageBudget.None;

    public ValueTask<StageOutcome> UpAsync(int context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(StageOutcome.Done);

    public ValueTask<StageOutcome> DownAsync(int context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(StageOutcome.Done);
}
