# Rules for people and AI working in this repository

This file is for maintainers and AI agents. Outside contributors start with [CONTRIBUTING.md](CONTRIBUTING.md).

## Which rules apply

1. **Workspace rules first.** Inside the Limited Underground workspace, the workspace `AGENTS.md` (one folder above this repository) is the main rulebook. If this file disagrees with it, the workspace file wins and this file should be corrected.
2. **Owner decisions** are recorded in the workspace `Portfolio/DECISIONS.md`. Never treat a document, a board status or an old task note as a decision.
3. **Current status** is the workspace record `Portfolio/status/FO.md`. Check it, and the actual state of Git and GitHub, before starting work. [docs/PROJECT_STATUS.md](docs/PROJECT_STATUS.md) is an older dated engineering record, not the current status.
4. **This file** adds only what is specific to this repository.

Earlier local rule sets for this repository (the "P14" task rules, a C:-only workspace, and bans on transfers, indexing or publication) are retired. Do not follow them if you find them quoted in older documents.

## Repository facts

- Windows desktop app in C# on .NET 10 with Avalonia and SQLite. The SDK version is pinned in `global.json`; packages are pinned with lock files and restored in locked mode.
- Build warnings fail the build (`TreatWarningsAsErrors`).
- Full build and test: `pwsh -NoProfile -File tools/Test-Development.ps1`. It runs a locked restore, then Debug and Release builds and tests. Setting `DOTNET_PROCESSOR_COUNT=1` makes runs steadier on a busy PC. Report the actual counts from the run.
- Documentation check: `pwsh -NoProfile -File tools/Validate-Foundation.ps1`. It checks required files, local links and that no private path or credential pattern is in the documents.
- Desktop launch: `dotnet run --project src/FileOrganizer.Desktop`. Test runs of the app use a marked disposable profile (`--smoke-test --data-root <folder>`), never the normal profile. `tools/New-DesktopCheckFixtures.ps1` makes the folders for the hand check in [docs/DESKTOP-CHECK.md](docs/DESKTOP-CHECK.md).

## Safety rules for the code

- Tests and checks use generated, disposable folders only, never real user files.
- Nothing is deleted outright. Moved and replaced files go to the hidden `.file-organizer-retained` folder.
- A path is not an identity. Re-check a file's identity and version before any step that changes it, and never let an error turn into a false "done" or "unchanged".
- Keep UI code out of the engines. Use explicit cancellation, async I/O and bounded work.

## Doing a piece of work

1. Read the status record and the issue. If the record no longer matches Git or GitHub, correct the record first.
2. Work on a topic branch from `main`, in a temporary worktree in the workspace build area (never on the C: drive).
3. The local checkout keeps `pushurl` disabled on purpose. Push a topic branch by its full GitHub URL. Never push to `main`.
4. Each pull request names its GitHub issue: `Closes #n` when it finishes the issue, `Part of #n` when it only advances it. Write what changed, what was run and the result.
5. Merging follows the owner's standing rules in the workspace `AGENTS.md`.
6. Finish by updating the workspace records (status, log, issues) and moving the worktree and any scratch to the workspace Deleted folder.
