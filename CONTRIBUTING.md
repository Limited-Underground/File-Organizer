# Contributing

File Organizer is free and open source under the [Apache License 2.0](LICENSE). Community changes and pull requests are welcome. Contributions you intentionally submit are covered by that license; no separate contributor agreement is needed.

Maintainers and AI agents also follow [AGENTS.md](AGENTS.md).

## Before you start

- Read the [README](README.md), the [requirements](docs/REQUIREMENTS.md) and the [architecture](docs/ARCHITECTURE.md).
- For anything larger than a small fix, open or comment on a GitHub issue first, so the work fits the current plan.
- Never use real personal files in tests or examples. The project's tests create their own disposable folders.

## Build and test

You need Windows, the .NET SDK version named in `global.json`, and PowerShell 7.2 or later.

- Full build and test: `pwsh -NoProfile -File tools/Test-Development.ps1` (locked restore, Debug and Release builds, all tests).
- Documentation check: `pwsh -NoProfile -File tools/Validate-Foundation.ps1`.
- Run the app: `dotnet run --project src/FileOrganizer.Desktop`.

Build warnings count as errors. A pull request should pass both scripts.

## Code

- Source is in `src/`, tests in `tests/`, design documents in `docs/` and developer scripts in `tools/`. Generated output goes to ignored `artifacts/` and `tmp/` folders.
- Modern C# on .NET 10 with nullable reference types, explicit cancellation, async I/O and bounded concurrency.
- Keep UI code out of the engines. Avoid catch-and-ignore, unbounded enumeration, and treating a path as a stable identity.
- File safety comes first: nothing is deleted outright, a changed source or destination stops the operation, and an error must never be reported as success.
- Package versions are pinned in `Directory.Packages.props` and lock files. A new dependency needs a license and vulnerability check.

## Pull requests

- Use a short-lived branch from `main` and keep each pull request focused on one change.
- Name the issue (`Closes #n` or `Part of #n`), describe what changed for the user, what you ran and the result, and any limits.
- Add or update tests for the behavior you change: unit tests for engine state, integration or fault tests where real files are involved.
- When a change affects a document's subject (requirements, architecture, benchmarks), update that document instead of repeating the facts elsewhere.

## Releases

Versions follow SemVer, starting with unreleased 0.1.0 development builds. A passing test run is not a release. Releases need the owner's approval, an independent review, and checked notices and installer.
