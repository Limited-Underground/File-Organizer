# Rules for people and AI working in this repository

This file is for maintainers and AI agents. Outside contributors start with [CONTRIBUTING.md](CONTRIBUTING.md).

On the maintainer's PC this repository sits in the Limited Underground workspace. Its rules in `C:\Projects\LimitedUnderground\AGENTS.md` come first, including the device register; where this file disagrees, the workspace file wins and this file should be corrected.

## Before you start

- Maintainers keep their status and decisions outside this repository. Check the GitHub issue and the current state of `main` before work.
- [docs/PROJECT_STATUS.md](docs/PROJECT_STATUS.md) is an older dated engineering record, not the current status.
- Older documents may quote earlier working rules for this repository. They are retired; follow this file.

## Writing in this public repository

This repository is public. Write its records in the maintainer's own voice, first person singular, or neutrally. Do not record who directed or assigned the work: no third-person notes on the owner's or maintainer's instructions, approvals, choices or deferrals, no notes on which AI tool was asked to do what, no private workspace paths or references to the maintainer's private records, and no links to private task systems. Those stay in the maintainer's private records. Technical uses of "owner" (for example the owner of a file) are unaffected.

## Repository facts

- Windows desktop app in C# on .NET 10 with Avalonia and SQLite. The SDK version is pinned in `global.json`; packages are pinned with lock files and restored in locked mode.
- Build warnings fail the build (`TreatWarningsAsErrors`).
- Full build and test: `pwsh -NoProfile -File tools/Test-Development.ps1`. It runs a locked restore, then Debug and Release builds and tests. Setting `DOTNET_PROCESSOR_COUNT=1` makes runs steadier on a busy PC. Report the actual counts from the run.
- Documentation check: `pwsh -NoProfile -File tools/Validate-Foundation.ps1`. It checks required files, local links and that no private path or credential pattern is in the documents.
- Desktop launch: `dotnet run --project src/FileOrganizer.Desktop`. Test runs of the app use a marked disposable profile (`--smoke-test --data-root <folder>`), never the normal profile. `tools/New-DesktopCheckFixtures.ps1` makes the folders for the hand check in [docs/DESKTOP-CHECK.md](docs/DESKTOP-CHECK.md).
- Every pull request runs the Debug and Release tests on a GitHub Windows runner.

## Safety rules for the code

- Tests and checks use generated, disposable folders only, never real user files.
- Nothing is deleted outright. Moved and replaced files go to the hidden `.file-organizer-retained` folder.
- A path is not an identity. Re-check a file's identity and version before any step that changes it, and never let an error turn into a false "done" or "unchanged".
- Keep UI code out of the engines. Use explicit cancellation, async I/O and bounded work.

## Pull requests

1. Work on a topic branch from `main`. Never push to `main`.
2. Each pull request names its GitHub issue: `Closes #n` when it finishes the issue, `Part of #n` when it only advances it.
3. Describe what changed, what was run and the result, and any limits.
4. Remove temporary worktrees and scratch output once the work is committed.
