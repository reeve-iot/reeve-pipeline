# CLAUDE.md

This file guides Claude Code and contributors working in this repository. [README.md](README.md) introduces the
library and [CONTRIBUTING.md](CONTRIBUTING.md) covers building, pull requests and releases.

## What this repository is

`Reeve.Pipeline`, a small .NET library that walks an ordered set of stages one step per tick. Each stage has an `Up`
and a `Down`, and a journal the caller stores records how far a run got. It is published on NuGet and used by the Reeve
workloads library and the Reeve platform ([reeve-iot/reeve](https://github.com/reeve-iot/reeve)), which consume it
as a package.

## Build and test

```bash
dotnet build Reeve.Pipeline.slnx -c Release
dotnet pack src/Reeve.Pipeline -c Release -o artifacts/nupkg --no-build
dotnet test tests/Reeve.Pipeline.Tests -c Release --no-build
```

Pack before testing: the package test inspects the produced nupkg and fails when there is none. The library and its
tests target `net11.0`, so you need the .NET 11 SDK.

## Rules to read before changing code

[docs/architecture/README.md](docs/architecture/README.md) holds the building blocks and invariants. Three hold
throughout:

- The package takes no dependency. Everything in `Directory.Packages.props` is test-only, and a test asserts the nuspec
  lists none.
- The library does no I/O, no scheduling and no dependency injection. The caller owns the loop and the journal.
- Every `await` in `src` uses `ConfigureAwait(false)`.

## Engineering principles

Refuse rare cases instead of building mechanisms for them. The code does not have to survive every misuse: whoever
sets out to break an installation will manage it, and what matters is that the damage is noticed early and named in
plain words. Before adding a fallback, recovery path, retry, second check, compatibility shim or tolerant reader, ask
how often the case really occurs. If it is extremely rare, or only hand-crafted input reaches it, detect it, refuse it
with a clear error that says what the operator can do, and document the refusal. Stopping is a valid outcome; the
system does not have to recover from everything. When the choice is between a cheap detection with a refusal and heavy
machinery or a hopeful rescue, choose the refusal.

Source code carries no comments. Do not add any, including the explanatory comments a generated change tends to
carry: names, types and tests carry the meaning, and the documentation carries what code cannot show. The exceptions
are tool and compiler directives, documentation comments on the public API of published packages, and licence
headers of vendored files.

When review finds a serious defect, fix its cause and every other place that relies on the same assumption, not only
the line that showed it. When a plan disagrees with the code, the code wins.

Never claim a build or a test passed without the output that shows it. If you could not run something, say so.

## Tests

A test proves behaviour, never a value: assert what the code does, not that a constant holds its literal or that a
file contains a line. Never write a test that reads source or project files and matches a pattern. No fixed sleeps and
no wall-clock assertions; use fake time or an awaited signal. The tests use xUnit v3 and AwesomeAssertions, and run
without a database, a container or a real clock. [CONTRIBUTING.md](CONTRIBUTING.md) lists the commands.

## Documentation

Update the documentation a change affects in the same pull request, and add a `CHANGELOG.md` entry for a user-visible
change. Describe the system as it is now, without history. Use no internal hostnames, private addresses, home paths or
credentials, in docs or anywhere else in a diff. Do not commit plans, task lists, notes or scratch files.

## Pull requests

Open a pull request against `main` when the branch is finished and its tests pass, and push follow-up commits rather
than force-pushing during review. Leave the Claude Code session link out of pull request descriptions, comments and
reviews, and end a description written by Claude with:

`🤖 Generated with [Claude Code](https://claude.com/claude-code)`
