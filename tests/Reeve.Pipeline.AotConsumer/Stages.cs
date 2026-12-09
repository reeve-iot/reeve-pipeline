namespace Reeve.Pipeline.AotConsumer;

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
