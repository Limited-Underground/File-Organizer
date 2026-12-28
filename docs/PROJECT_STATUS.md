# Project status

File Organizer is in development. There is no installer or release yet. This page describes what `main` does now; open work is tracked in the repository's GitHub issues. Earlier dated engineering checkpoints are in this file's Git history.

## Built

| Area | State |
|---|---|
| My PC page | The opening page. Shows each drive's size, free space, type and health, a map of what fills the chosen drive, and notes on what stands out. Read-only: it uses folder listings only, does not follow links and does not make OneDrive download anything. Test runs with their own data folder never look through real files. |
| Backups page | Save, edit and delete backup jobs; **Run now** with progress and **Stop**; a plain report after each run. A missing backup folder, such as an unplugged drive, is reported as a problem rather than a crash. Closing the window stops a running backup after its current file. |
| Backup engine | Copies through the verified transfer queue and checks each file by SHA-256. A changed file replaces the backup copy and the older copy is kept in `.file-organizer-retained`, or, per job, is left alone and listed. Files deleted from the source stay at the backup. Built-in key and credential filenames are skipped unless a job opts in, and each skipped file is listed. Links are not followed. Each run writes a summary and a file list to the backup's `Runs` folder. |
| Files page | Two independent panes for browsing local folders: back, forward, up, sorting, multiple selection and keyboard shortcuts. Read-only. |
| Transfer queue | Verified copy and move with a durable operation journal. A replacement keeps the original until the new copy is checked, and a move retires only the exact source it verified. An interrupted transfer is recovered on the next start. No screen yet. |
| Inventory engine | Records the contents of chosen folders in a local SQLite database, resumably, with saved search, filters and comparison of saved generations. Reads retry briefly when SQLite reports the database busy. No screen yet: the Inventory page is hidden until indexing can be started from the app. |
| Accessibility | Controls and list rows have plain names for screen readers. |

## How it is checked

- `tools/Test-Development.ps1` runs a locked restore, then Debug and Release builds and the full test suite. On `main` the suite has a little over 600 tests, a few of which are skipped by design (large benchmarks and checks that need specific system conditions). Build warnings fail the build.
- Every pull request runs the same tests on a GitHub Windows runner.
- `tools/Test-DesktopSmoke.ps1` starts and closes the real desktop app twice on a disposable profile.
- `tools/Validate-Foundation.ps1` checks the documents for broken links and private paths.
- All tests use generated, disposable folders, never real files.

## Next

1. Scheduled backups, and starting a backup when a registered backup drive is plugged in.
2. Copy and move on the Files page, with the queue, the conflict choices and progress.
3. A screen to review and clean up kept older copies.
4. Later: indexing and search screens, an installer and a first release.

## Known limits

- Backups copy files only. They do not save Git history or check a restore.
- The Files page cannot open network paths, device paths, links or junctions, and refuses folders with more than 10,000 items.
- Backups keep each copied file's modified time; other attributes and permissions are not copied yet.
- There is no installer, and the app is not signed.
