# Changelog

All notable changes to `Reeve.Pipeline` are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). Removing or renaming a public member is a major
change.

## 1.1.1 - Unreleased

### Added

- The package is marked `IsAotCompatible`, so a trimmed or NativeAOT application gets no trim or AOT warning from
  it. The library uses no reflection, runtime code generation or serialisation, and the build treats the trim and
  AOT analyser warnings as errors. A test publishes a small NativeAOT application that walks a pipeline forward,
  through compensation, past an irreversible stage and across a changed definition, and fails on any warning.

## 1.1.0 - 2026-11-30

### Security

- A run is no longer resumed under a changed definition. `AdvanceAsync` used to pick the next stage from the
  last journal entry alone, so a stage inserted before the last completed one was skipped, a completed stage
  moved later ran again, and moving the last completed stage to the end marked the run `Completed`. The
  forward entries must now be exactly the leading stages of `Order`; otherwise the tick returns the new
  `PipelineTickResult.DefinitionChanged` and calls nothing.
- The journal records `DefinitionFingerprint`, the new `Pipeline<TContext>.Fingerprint` (a hash of `Order`
  and each stage's reversibility), on its first tick. A tick under a pipeline with another fingerprint returns
  `DefinitionChanged`. Journals written by 1.0.x have no fingerprint; they are still read and are stamped on
  their next tick.
- `CanCompensate` fails closed: an entered stage that is no longer in the pipeline refuses compensation
  instead of being treated as reversible. Forward entries record `ReversibleWhenEntered` and
  `IrreversibleReasonWhenEntered`, and a stage recorded as irreversible refuses compensation even if the
  definition later relaxes it.
- `Resolve` refuses a stage placed `Before` the head and a stage anchored on itself, starts its walk only from
  stages nothing has to precede, and checks that the order holds every stage exactly once. A `Before(head)`
  together with a self-anchored stage used to resolve to an order with the head twice and a stage missing.
- The release workflow pins every action to a commit, validates the tag against `<Version>`, checks that the
  tagged commit is on `main`, builds without publish permissions, and publishes from a separate job behind the
  `nuget` environment that runs no repository code.

### Changed

- Hosts that switch exhaustively over `PipelineTickResult` must handle `DefinitionChanged`. Hosts that
  serialise journals should store the new `DefinitionFingerprint`, `ReversibleWhenEntered` and
  `IrreversibleReasonWhenEntered` members. The operations guide's upgrade section explains how to change a
  definition while runs are in flight.

## 1.0.1 - 2026-11-26

### Changed

- The documentation and the XML documentation describe what happens when a stage throws: the exception
  propagates out of `AdvanceAsync`, nothing is recorded, and the stage's budget is not checked. They also
  explain that `Waiting` is returned when a forward failure turns the run around to compensate.
- The package README links the licence with an absolute URL, so the link works on nuget.org.
- The package metadata includes the project URL.

## 1.0.0 - 2026-11-25

First release: one package for `net11.0` with XML documentation, and no dependencies.

### Added

- `IStage<TContext>`: a step with `UpAsync` and `DownAsync`, each polled once per tick and answering
  `Working`, `Done` or `Failed`. A stage declares its `Id`, `StagePlacement`, `StageReversibility` and
  `StageBudget`.
- `Pipeline<TContext>.Resolve`: turns declared placements into one deterministic order. It rejects an empty
  set, a stage without an id, a duplicate id, an unknown anchor, anything other than exactly one head, and a
  cycle.
  `FirstIrreversibleStageId` reports the point of no return before anything has run.
- `PipelineJournal`: the run's durable state. It is immutable and stored by the caller; no serialiser ships.
- `PipelineRunner<TContext>.AdvanceAsync`: one stage call per tick, returning a new journal. `CanCompensate`
  names the stage that refuses an unwind and quotes its reason.
- Compensation runs in reverse order over the entered stages, including a stage that failed part-way through
  its `Up`.
- Budgets are measured from the journal's entry time, so a leader failover mid-stage does not reset them.
