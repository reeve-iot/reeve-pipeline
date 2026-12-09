# Using Reeve.Pipeline in a host

`Reeve.Pipeline` is a library, not a service. It has no settings, environment variables, ports or
background workers. This guide describes how a host runs a pipeline with it.

## Requirements

- .NET 11. The package ships `lib/net11.0` only.
- A loop that ticks, ideally leader-elected so only one process advances a run at a time.
- Somewhere to store the `PipelineJournal` per run: a database row, a document, a file.

## Install

```bash
dotnet add package Reeve.Pipeline
```

The package takes no dependency.

### Trimming and NativeAOT

The package is marked `IsAotCompatible`: trimming and `PublishAot` report no warning from it, and it needs no
trimmer root, rd.xml or source-generated context. `TContext` and your stages are yours; the library never
inspects them, so they are as trim-safe as the code you write in them. The library ships no serialiser, so the
journal's format, and whether it is AOT-safe, is your host's (for `System.Text.Json`, add the journal types to a
`JsonSerializerContext`).

## Running a pipeline

1. Resolve once at startup. `Pipeline<TContext>.Resolve(stages)` validates the placements and throws
   `PipelineDefinitionException` for any mistake. Keep the resolved pipeline for the life of the process.
2. Tick from your own loop. Load the journal (`PipelineJournal.New()` for a new run), call
   `new PipelineRunner<TContext>(pipeline, TimeProvider.System).AdvanceAsync(journal, context, ct)`, and store
   `tick.Journal` before the next tick. Pass a `FakeTimeProvider` in tests.
3. Handle the result.

| `PipelineTickResult` | Meaning | What the host does |
|---|---|---|
| `Advanced` | A stage finished and the walk moved on. | Store the journal; tick again soon. |
| `Waiting` | A stage is still working, and `tick.Detail` says what for. Also returned when a forward failure turns the run around: `tick.Journal.Direction` is then `Compensating` and `tick.Detail` is the failure reason. | Store the journal; tick again on the normal schedule. |
| `WaitingOverBudget` | Still working past a `KeepWaitingAndReport` budget. | Surface it to an operator; keep ticking. |
| `Completed` | Every forward stage is done. | Store the journal; stop ticking. |
| `Compensated` | The backward walk reached the beginning. | Store the journal; stop ticking. |
| `Failed` | A stage failed and could not be compensated, or an undo failed. `tick.StageId` and `tick.Detail` name it. | Alert; the run needs a person. |
| `UnknownStage` | The journal names a stage the pipeline does not have. Nothing changed. | Decide what the stranded run means. |
| `DefinitionChanged` | The pipeline is not the one the run started under: its fingerprint differs, or the stages the run completed are no longer the leading stages of `Order`. Nothing was called and nothing changed; `tick.Detail` says what differs. | Alert. Finish the run with a process that still has the old definition, or check the run against the new one and accept it (see [Upgrading](#upgrading)). |

4. Ask before you start. `pipeline.FirstIrreversibleStageId` and `FirstIrreversibleReason` tell you which
   stage is the point of no return, so you can warn before the run reaches it.
5. Ticking a terminal journal is a no-op and returns it unchanged.

### Rules for stages

- `UpAsync` and `DownAsync` must be idempotent, because an unsaved tick is replayed.
- `DownAsync` must be safe on a stage that never started.
- A stage `Id` is stored in journals. Do not rename one while runs sit on it.
- Report progress with `StageOutcome.Working(detail)` and return; never block waiting for the world to
  change.
- Report a failure with `StageOutcome.Failed(reason)`. An exception thrown by `UpAsync` or `DownAsync`,
  including `OperationCanceledException`, propagates out of `AdvanceAsync` and no journal is returned, so the
  stored journal stays as it was and the next tick calls the same stage again. A stage that keeps throwing
  is retried on every tick and never runs out of budget, because only `Working` answers are measured.

## Configuration reference

There is none. Behaviour is configured in code through the stage declarations:

| Declaration | Effect |
|---|---|
| `Placement` | Position in the order: `First`, `After(id, ordinal)`, `Before(id, ordinal)`. Lower ordinal first; ties fall back to the id. |
| `Reversibility` | `Reversible`, or `IrreversibleOnceEntered(reason)`, which makes the run forward-only once the stage is entered. |
| `Budget` | `StageBudget.None`, or `Of(limit, policy)` with `FailAndCompensate` or `KeepWaitingAndReport`. The limit must be positive. |

## Upgrading

The package follows semantic versioning; removing or renaming a public member is a major version. Read the
[CHANGELOG](../../CHANGELOG.md) before upgrading. Stored journals are the host's format, so a library upgrade
does not migrate anything.

### Persisting the journal

Store every member, including the ones added in 1.1.0: `PipelineJournal.DefinitionFingerprint`, and
`StageEntry.ReversibleWhenEntered` and `StageEntry.IrreversibleReasonWhenEntered`. A serialiser that drops
them weakens the checks below; a journal written before 1.1.0, which has none of them, is still read and is
stamped with the current fingerprint on its next tick.

### Changing the stage definition while runs are in flight

A journal stores how far a run got, not the definition it ran under. Keeping stage ids stable is necessary
but not sufficient: inserting, removing or reordering a stage, or changing a stage's reversibility, changes
what an in-flight run would do next. The runner therefore refuses to guess:

- On its first tick a journal records `pipeline.Fingerprint`, a hash of `Order` and each stage's
  reversibility. A tick under a pipeline with a different fingerprint returns `DefinitionChanged` and calls
  nothing.
- Independently of the fingerprint, the stages a run completed going forward must be exactly the leading
  stages of `Order`, in order. A stage inserted before the last completed one, a completed stage moved later
  or a stage removed from the part already run returns `DefinitionChanged`.
- Compensation is refused when a stage the run entered is irreversible either now or when it was entered, or
  is no longer in the pipeline.

During a rolling upgrade:

1. Prefer to drain: let runs that started under the old definition finish on old-version processes before
   the new definition takes the leader, or block new runs until they have.
2. Changes that only touch budgets, ordinals that do not change `Order`, or operator reasons keep the
   fingerprint, and in-flight runs continue.
3. For any other change, handle `DefinitionChanged`. To move a run onto the new definition, check its
   journal against the new `Order` (the leading stages must match what ran, and nothing skipped may matter),
   then store it with `DefinitionFingerprint = pipeline.Fingerprint`. The prefix check still applies after
   that, so an accepted journal cannot skip a stage inserted before its position.
4. Never relax `IrreversibleOnceEntered` to unlock an unwind: runs that entered the stage keep the
   reversibility recorded in their entry.

## Troubleshooting

See the [FAQ](../faq.md).
