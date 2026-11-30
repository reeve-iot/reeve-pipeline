using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;

namespace Reeve.Pipeline.Tests;

/// <summary>Journals outlive the process that wrote them: a rolling upgrade can hand an in-flight run to a
/// pipeline whose stages were inserted, moved or removed.</summary>
public sealed class DefinitionChangeTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 21, 12, 0, 0, TimeSpan.Zero);

    private static StageEntry Done(string id) =>
        new(id, Now, PipelineDirection.Forward, StageEntryState.Done, null);

    private static PipelineJournal Journal(params StageEntry[] entries) =>
        PipelineJournal.New() with { Entries = entries };

    private static PipelineRunner<TestContext> Runner(params IStage<TestContext>[] stages) =>
        new(Pipeline<TestContext>.Resolve(stages), new FakeTimeProvider(Now));

    [Fact]
    public async Task A_stage_inserted_before_the_last_completed_one_is_not_skipped()
    {
        // Written by a, b, c. The new definition inserts x between a and b.
        var a = new ScriptedStage("a", StagePlacement.First);
        var x = new ScriptedStage("x", StagePlacement.After("a"));
        var b = new ScriptedStage("b", StagePlacement.After("x"));
        var c = new ScriptedStage("c", StagePlacement.After("b"));
        var journal = Journal(Done("a"), Done("b"));

        var tick = await Runner(a, x, b, c).AdvanceAsync(journal, new TestContext(), CancellationToken.None);

        c.Calls.Should().BeEmpty("x, which now precedes b, never ran");
        x.Calls.Should().BeEmpty("the library cannot know whether x is safe to run after b");
        tick.Result.Should().Be(PipelineTickResult.DefinitionChanged);
        tick.StageId.Should().Be("x");
        tick.Detail.Should().Contain("'x'").And.Contain("'b'");
        tick.Journal.Should().BeSameAs(journal);
    }

    [Fact]
    public async Task Moving_the_last_completed_stage_to_the_end_does_not_complete_the_run()
    {
        // Written by a, b, c. The new definition moves b to the end.
        var a = new ScriptedStage("a", StagePlacement.First);
        var c = new ScriptedStage("c", StagePlacement.After("a"));
        var b = new ScriptedStage("b", StagePlacement.After("c"));
        var journal = Journal(Done("a"), Done("b"));

        var tick = await Runner(a, b, c).AdvanceAsync(journal, new TestContext(), CancellationToken.None);

        tick.Result.Should().Be(PipelineTickResult.DefinitionChanged, "c never ran");
        tick.Journal.State.Should().Be(PipelineState.Running);
        c.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_completed_stage_moved_later_is_not_run_again()
    {
        // Written by a, b, c. The new definition swaps a and b.
        var b = new ScriptedStage("b", StagePlacement.First);
        var a = new ScriptedStage("a", StagePlacement.After("b"));
        var c = new ScriptedStage("c", StagePlacement.After("a"));
        var journal = Journal(Done("a"), Done("b"));

        var tick = await Runner(a, b, c).AdvanceAsync(journal, new TestContext(), CancellationToken.None);

        a.Calls.Should().BeEmpty("a already ran");
        c.Calls.Should().BeEmpty();
        tick.Result.Should().Be(PipelineTickResult.DefinitionChanged);
        tick.Journal.Should().BeSameAs(journal);
    }

    [Fact]
    public void An_entered_stage_that_is_no_longer_defined_refuses_compensation()
    {
        // Written by a, gate (irreversible), c. The new definition drops gate.
        var pipeline = Pipeline<TestContext>.Resolve(
        [
            new ScriptedStage("a", StagePlacement.First),
            new ScriptedStage("c", StagePlacement.After("a")),
        ]);
        var journal = Journal(Done("a"), Done("gate"));

        var can = PipelineRunner<TestContext>.CanCompensate(journal, pipeline, out var refusal);

        can.Should().BeFalse("an unknown stage may have been irreversible; the safe answer is no");
        refusal.Should().Contain("'gate'").And.Contain("not in this pipeline");
    }

    [Fact]
    public async Task A_legacy_journal_without_a_fingerprint_still_resumes_and_is_stamped()
    {
        var a = new ScriptedStage("a", StagePlacement.First);
        var b = new ScriptedStage("b", StagePlacement.After("a"));
        var pipeline = Pipeline<TestContext>.Resolve([a, b]);
        var legacy = Journal(Done("a"));
        legacy.DefinitionFingerprint.Should().BeNull("1.0.x journals carry no fingerprint");

        var tick = await new PipelineRunner<TestContext>(pipeline, new FakeTimeProvider(Now))
            .AdvanceAsync(legacy, new TestContext(), CancellationToken.None);

        tick.Result.Should().Be(PipelineTickResult.Completed);
        b.Calls.Should().Equal("up");
        tick.Journal.DefinitionFingerprint.Should().Be(pipeline.Fingerprint);
    }

    [Fact]
    public async Task The_first_tick_records_the_definition_fingerprint()
    {
        var pipeline = Pipeline<TestContext>.Resolve(
            [new ScriptedStage("a", StagePlacement.First), new ScriptedStage("b", StagePlacement.After("a"))]);

        var tick = await new PipelineRunner<TestContext>(pipeline, new FakeTimeProvider(Now))
            .AdvanceAsync(PipelineJournal.New(), new TestContext(), CancellationToken.None);

        tick.Journal.DefinitionFingerprint.Should().NotBeNullOrEmpty().And.Be(pipeline.Fingerprint);
    }

    [Fact]
    public async Task A_run_started_under_another_definition_is_not_advanced()
    {
        var before = Pipeline<TestContext>.Resolve(
            [new ScriptedStage("a", StagePlacement.First), new ScriptedStage("b", StagePlacement.After("a"))]);
        var started = (await new PipelineRunner<TestContext>(before, new FakeTimeProvider(Now))
            .AdvanceAsync(PipelineJournal.New(), new TestContext(), CancellationToken.None)).Journal;

        // The upgrade appends c: the prefix still matches, but the definition is not the one the run began with.
        var a = new ScriptedStage("a", StagePlacement.First);
        var b = new ScriptedStage("b", StagePlacement.After("a"));
        var c = new ScriptedStage("c", StagePlacement.After("b"));

        var tick = await Runner(a, b, c).AdvanceAsync(started, new TestContext(), CancellationToken.None);

        tick.Result.Should().Be(PipelineTickResult.DefinitionChanged);
        tick.Detail.Should().Contain(before.Fingerprint);
        tick.Journal.Should().BeSameAs(started);
        new[] { a, b, c }.Should().OnlyContain(s => s.Calls.Count == 0);
    }

    [Fact]
    public async Task A_host_accepts_a_new_definition_by_restamping_the_journal()
    {
        var a = new ScriptedStage("a", StagePlacement.First);
        var b = new ScriptedStage("b", StagePlacement.After("a"));
        var c = new ScriptedStage("c", StagePlacement.After("b"));
        var pipeline = Pipeline<TestContext>.Resolve([a, b, c]);
        var journal = Journal(Done("a")) with { DefinitionFingerprint = "an-older-definition" };

        var accepted = journal with { DefinitionFingerprint = pipeline.Fingerprint };
        var tick = await new PipelineRunner<TestContext>(pipeline, new FakeTimeProvider(Now))
            .AdvanceAsync(accepted, new TestContext(), CancellationToken.None);

        tick.Result.Should().Be(PipelineTickResult.Advanced);
        b.Calls.Should().Equal("up");
    }

    [Fact]
    public async Task A_completed_stage_removed_from_the_middle_is_a_definition_change()
    {
        var a = new ScriptedStage("a", StagePlacement.First);
        var c = new ScriptedStage("c", StagePlacement.After("a"));
        var journal = Journal(Done("a"), Done("b"), Done("c"));

        var tick = await Runner(a, c).AdvanceAsync(journal, new TestContext(), CancellationToken.None);

        tick.Result.Should().Be(PipelineTickResult.DefinitionChanged);
        tick.Journal.Should().BeSameAs(journal);
    }

    [Fact]
    public async Task A_compensating_run_under_another_definition_is_not_unwound()
    {
        var a = new ScriptedStage("a", StagePlacement.First);
        var b = new ScriptedStage("b", StagePlacement.After("a"));
        var journal = Journal(Done("a")) with
        {
            Direction = PipelineDirection.Compensating,
            DefinitionFingerprint = "an-older-definition",
        };

        var tick = await Runner(a, b).AdvanceAsync(journal, new TestContext(), CancellationToken.None);

        tick.Result.Should().Be(PipelineTickResult.DefinitionChanged);
        a.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Forward_entries_record_the_reversibility_in_effect()
    {
        var a = new ScriptedStage("a", StagePlacement.First);
        var gate = new ScriptedStage("gate", StagePlacement.After("a"))
        {
            Reversibility = StageReversibility.IrreversibleOnceEntered("data was migrated"),
        };
        var runner = Runner(a, gate);

        var journal = PipelineJournal.New();
        for (var i = 0; i < 2; i++)
        {
            journal = (await runner.AdvanceAsync(journal, new TestContext(), CancellationToken.None)).Journal;
        }

        journal.Entries[0].ReversibleWhenEntered.Should().BeTrue();
        journal.Entries[0].IrreversibleReasonWhenEntered.Should().BeNull();
        journal.Entries[1].ReversibleWhenEntered.Should().BeFalse();
        journal.Entries[1].IrreversibleReasonWhenEntered.Should().Be("data was migrated");
    }

    [Fact]
    public void A_stage_entered_as_irreversible_stays_irreversible_when_the_definition_relaxes_it()
    {
        var pipeline = Pipeline<TestContext>.Resolve(
            [new ScriptedStage("a", StagePlacement.First), new ScriptedStage("gate", StagePlacement.After("a"))]);
        var journal = Journal(
            Done("a") with { ReversibleWhenEntered = true },
            Done("gate") with { ReversibleWhenEntered = false, IrreversibleReasonWhenEntered = "data was migrated" });

        PipelineRunner<TestContext>.CanCompensate(journal, pipeline, out var refusal).Should().BeFalse();
        refusal.Should().Contain("'gate'").And.Contain("data was migrated");
    }

    [Fact]
    public void The_fingerprint_depends_on_order_and_reversibility_only()
    {
        static string Of(params IStage<TestContext>[] stages) => Pipeline<TestContext>.Resolve(stages).Fingerprint;

        var plain = Of(new ScriptedStage("a", StagePlacement.First), new ScriptedStage("b", StagePlacement.After("a")));
        var same = Of(
            new ScriptedStage("b", StagePlacement.After("a", ordinal: 5)) { Budget = StageBudget.Of(TimeSpan.FromMinutes(1), StageTimeoutPolicy.FailAndCompensate) },
            new ScriptedStage("a", StagePlacement.First));
        var reordered = Of(new ScriptedStage("b", StagePlacement.First), new ScriptedStage("a", StagePlacement.After("b")));
        var irreversible = Of(
            new ScriptedStage("a", StagePlacement.First),
            new ScriptedStage("b", StagePlacement.After("a")) { Reversibility = StageReversibility.IrreversibleOnceEntered("x") });

        same.Should().Be(plain);
        reordered.Should().NotBe(plain);
        irreversible.Should().NotBe(plain);
    }
}
