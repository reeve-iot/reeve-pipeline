namespace Reeve.Pipeline;

/// <summary>Walks a <see cref="Pipeline{TContext}"/> one step per call. It starts nothing, stores nothing and
/// waits for nothing: the caller owns the loop and the journal.</summary>
/// <typeparam name="TContext">Whatever the caller's stages need.</typeparam>
public sealed class PipelineRunner<TContext>(Pipeline<TContext> pipeline, TimeProvider time)
{
    private readonly Pipeline<TContext> _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
    private readonly TimeProvider _time = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>Makes at most one stage call and returns a new journal. Never blocks on a stage: one that is
    /// still working says so, and the next tick asks again.
    ///
    /// <para>Calls nothing, and returns <see cref="PipelineTickResult.DefinitionChanged"/>, when the journal
    /// was started against a different definition or its completed stages are no longer the leading stages of
    /// <see cref="Pipeline{TContext}.Order"/>.</para></summary>
    public async ValueTask<PipelineTick> AdvanceAsync(
        PipelineJournal journal, TContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);

        if (journal.IsTerminal)
        {
            return new PipelineTick(journal, Terminal(journal.State), null, null);
        }

        if (journal.DefinitionFingerprint is { } recorded
            && !string.Equals(recorded, _pipeline.Fingerprint, StringComparison.Ordinal))
        {
            return new PipelineTick(
                journal,
                PipelineTickResult.DefinitionChanged,
                null,
                $"the run was started against pipeline definition {recorded}, but this pipeline is "
                + $"{_pipeline.Fingerprint}: its stages, their order or their reversibility changed");
        }

        var cursor = Position(journal);
        switch (cursor.Kind)
        {
            case CursorKind.DefinitionChanged:
                return new PipelineTick(journal, PipelineTickResult.DefinitionChanged, cursor.StageId, cursor.Detail);

            case CursorKind.End:
            {
                var state = journal.Direction == PipelineDirection.Forward
                    ? PipelineState.Completed
                    : PipelineState.Compensated;
                return new PipelineTick(Stamped(journal) with { State = state }, Terminal(state), null, null);
            }
        }

        var stage = _pipeline.Find(cursor.StageId!);
        if (stage is null)
        {
            return new PipelineTick(journal, PipelineTickResult.UnknownStage, cursor.StageId, null);
        }

        var outcome = journal.Direction == PipelineDirection.Forward
            ? await stage.UpAsync(context, cancellationToken).ConfigureAwait(false)
            : await stage.DownAsync(context, cancellationToken).ConfigureAwait(false);

        return Fold(Stamped(journal), stage, outcome);
    }

    /// <summary>Whether a run holding this journal may be unwound, and why not when it may not.
    ///
    /// <para>Refuses when any stage the run entered going forward was irreversible, judged both by the
    /// reversibility recorded in its entry when it was entered and by the current definition. Also refuses when
    /// an entered stage is no longer in <paramref name="pipeline"/>: whether it may be undone is then
    /// unknown.</para></summary>
    public static bool CanCompensate(PipelineJournal journal, Pipeline<TContext> pipeline, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(pipeline);

        foreach (var entry in FirstForwardEntries(journal))
        {
            var id = entry.StageId;

            if (entry.ReversibleWhenEntered == false)
            {
                refusal = $"stage '{id}' was irreversible once entered: "
                    + (entry.IrreversibleReasonWhenEntered ?? "no reason was recorded");
                return false;
            }

            // Fail closed: a stage the definition no longer has may have been irreversible, and an unwind could
            // not call its Down anyway.
            var stage = pipeline.Find(id);
            if (stage is null)
            {
                refusal = $"stage '{id}' was entered but is not in this pipeline, so whether it may be undone "
                    + "is unknown";
                return false;
            }

            if (!stage.Reversibility.IsReversible)
            {
                refusal = $"stage '{id}' is irreversible once entered: {stage.Reversibility.OperatorReason}";
                return false;
            }
        }

        refusal = null;
        return true;
    }

    private static PipelineTickResult Terminal(PipelineState state) => state switch
    {
        PipelineState.Completed => PipelineTickResult.Completed,
        PipelineState.Compensated => PipelineTickResult.Compensated,
        _ => PipelineTickResult.Failed,
    };

    private static IEnumerable<StageEntry> FirstForwardEntries(PipelineJournal journal) =>
        journal.Entries
            .Where(e => e.Direction == PipelineDirection.Forward)
            .DistinctBy(e => e.StageId, StringComparer.Ordinal);

    private static IEnumerable<string> EnteredForward(PipelineJournal journal) =>
        FirstForwardEntries(journal).Select(e => e.StageId);

    private PipelineJournal Stamped(PipelineJournal journal) =>
        journal.DefinitionFingerprint is null
            ? journal with { DefinitionFingerprint = _pipeline.Fingerprint }
            : journal;

    private static (IReadOnlyList<StageEntry> Entries, DateTimeOffset EnteredAt) Upsert(
        PipelineJournal journal,
        IStage<TContext> stage,
        PipelineDirection direction,
        StageEntryState state,
        string? detail,
        DateTimeOffset now)
    {
        var entries = journal.Entries.ToList();
        var last = entries.Count > 0 ? entries[^1] : null;

        if (last is not null
            && string.Equals(last.StageId, stage.Id, StringComparison.Ordinal)
            && last.Direction == direction)
        {
            entries[^1] = last with { State = state, Detail = detail };
            return (entries, last.EnteredAtUtc);
        }

        var entry = new StageEntry(stage.Id, now, direction, state, detail);
        if (direction == PipelineDirection.Forward)
        {
            // What was promised when the stage was entered is what binds the run, whatever a later definition
            // says.
            entry = entry with
            {
                ReversibleWhenEntered = stage.Reversibility.IsReversible,
                IrreversibleReasonWhenEntered = stage.Reversibility.OperatorReason,
            };
        }

        entries.Add(entry);
        return (entries, now);
    }

    private Cursor Position(PipelineJournal journal)
    {
        if (journal.Direction == PipelineDirection.Forward)
        {
            return ForwardPosition(journal);
        }

        var last = journal.Entries.Count > 0 ? journal.Entries[^1] : null;
        if (last is { Direction: PipelineDirection.Compensating, State: StageEntryState.Working })
        {
            return Cursor.At(last.StageId);
        }

        var undone = journal.Entries
            .Where(e => e.Direction == PipelineDirection.Compensating && e.State == StageEntryState.Done)
            .Select(e => e.StageId)
            .ToHashSet(StringComparer.Ordinal);

        var next = EnteredForward(journal).LastOrDefault(id => !undone.Contains(id));
        return next is null ? Cursor.End : Cursor.At(next);
    }

    // The forward entries must be exactly the leading stages of Order, in order, each one but the last Done.
    // Resuming from the last entry alone would skip a stage inserted before it, re-run a completed stage moved
    // after it, or complete a run whose last completed stage was moved to the end.
    private Cursor ForwardPosition(PipelineJournal journal)
    {
        var forward = journal.Entries.Where(e => e.Direction == PipelineDirection.Forward).ToList();
        if (forward.Count == 0)
        {
            return Cursor.At(_pipeline.Order[0]);
        }

        var last = forward[^1];
        if (_pipeline.Find(last.StageId) is null)
        {
            return Cursor.At(last.StageId);
        }

        for (var i = 0; i < forward.Count; i++)
        {
            var entry = forward[i];

            if (i >= _pipeline.Order.Count)
            {
                return Cursor.Changed(
                    entry.StageId,
                    $"the run entered {forward.Count} stages, but this pipeline has only {_pipeline.Order.Count}");
            }

            var expected = _pipeline.Order[i];
            if (!string.Equals(entry.StageId, expected, StringComparison.Ordinal))
            {
                return Cursor.Changed(
                    expected,
                    $"stage {i + 1} of this pipeline is '{expected}', but the run entered '{entry.StageId}' there");
            }

            if (i < forward.Count - 1 && entry.State != StageEntryState.Done)
            {
                return Cursor.Changed(
                    entry.StageId,
                    $"stage '{entry.StageId}' is recorded as {entry.State}, but a later stage was entered after it");
            }
        }

        if (last.State == StageEntryState.Working)
        {
            return Cursor.At(last.StageId);
        }

        return forward.Count < _pipeline.Order.Count ? Cursor.At(_pipeline.Order[forward.Count]) : Cursor.End;
    }

    private PipelineTick Fold(PipelineJournal journal, IStage<TContext> stage, StageOutcome outcome) =>
        outcome.Kind switch
        {
            StageOutcomeKind.Working => FoldWorking(journal, stage, outcome),
            StageOutcomeKind.Done => FoldDone(journal, stage, outcome),
            _ => FoldFailed(journal, stage, outcome),
        };

    private PipelineTick FoldWorking(PipelineJournal journal, IStage<TContext> stage, StageOutcome outcome)
    {
        var now = _time.GetUtcNow();
        var (entries, enteredAt) = Upsert(
            journal, stage, journal.Direction, StageEntryState.Working, outcome.Detail, now);

        var overBudget = stage.Budget.Limit is { } limit && now - enteredAt >= limit;
        if (overBudget && stage.Budget.Policy == StageTimeoutPolicy.FailAndCompensate)
        {
            return FoldFailed(
                journal,
                stage,
                StageOutcome.Failed(
                    $"stage '{stage.Id}' was still working after its budget of {stage.Budget.Limit}"));
        }

        return new PipelineTick(
            journal with { Entries = entries },
            overBudget ? PipelineTickResult.WaitingOverBudget : PipelineTickResult.Waiting,
            stage.Id,
            outcome.Detail);
    }

    private PipelineTick FoldDone(PipelineJournal journal, IStage<TContext> stage, StageOutcome outcome)
    {
        var (entries, _) = Upsert(
            journal, stage, journal.Direction, StageEntryState.Done, outcome.Detail, _time.GetUtcNow());
        var moved = journal with { Entries = entries };

        if (Position(moved).Kind != CursorKind.End)
        {
            return new PipelineTick(moved, PipelineTickResult.Advanced, stage.Id, outcome.Detail);
        }

        var state = moved.Direction == PipelineDirection.Forward
            ? PipelineState.Completed
            : PipelineState.Compensated;
        return new PipelineTick(moved with { State = state }, Terminal(state), stage.Id, outcome.Detail);
    }

    private PipelineTick FoldFailed(PipelineJournal journal, IStage<TContext> stage, StageOutcome outcome)
    {
        var (entries, _) = Upsert(
            journal, stage, journal.Direction, StageEntryState.Failed, outcome.Detail, _time.GetUtcNow());
        var failed = journal with { Entries = entries };

        if (journal.Direction == PipelineDirection.Compensating)
        {
            return new PipelineTick(
                failed with { State = PipelineState.Failed },
                PipelineTickResult.Failed,
                stage.Id,
                outcome.Detail);
        }

        if (CanCompensate(failed, _pipeline, out var refusal))
        {
            return new PipelineTick(
                failed with { Direction = PipelineDirection.Compensating },
                PipelineTickResult.Waiting,
                stage.Id,
                outcome.Detail);
        }

        return new PipelineTick(
            failed with { State = PipelineState.Failed },
            PipelineTickResult.Failed,
            stage.Id,
            $"{outcome.Detail} ({refusal})");
    }

    private enum CursorKind
    {
        Stage,
        End,
        DefinitionChanged,
    }

    private readonly record struct Cursor(CursorKind Kind, string? StageId, string? Detail)
    {
        public static Cursor End => new(CursorKind.End, null, null);

        public static Cursor At(string stageId) => new(CursorKind.Stage, stageId, null);

        public static Cursor Changed(string stageId, string detail) =>
            new(CursorKind.DefinitionChanged, stageId, detail);
    }
}
