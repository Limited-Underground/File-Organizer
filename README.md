# File Organizer by Limited Underground

A free, open-source desktop app for Windows 11 that backs up and organizes your files safely: every copied file is checked against the original, and nothing is deleted outright. Linux may follow later. Personal and commercial use and community changes are welcome under the [Apache License 2.0](LICENSE).

File Organizer is in development. There is no installer or release yet.

## What it does today

- **My PC.** The page the app opens on: each drive with its size, free space, type and health, a map of what fills the chosen drive (click a block to see its biggest folders), and "What I noticed": plain notes such as a nearly full drive, large temporary files, two Desktops or many loose files. It only looks, using names, sizes and attributes; no file is opened, changed or downloaded.
- **Backups.** Save backup jobs: the folders to back up, a folder or drive to back up to, and what to do when a file has changed. Press **Run now** to back up, with progress and a **Stop** button. Each run ends with a plain report: what was copied, what was already backed up, what was skipped and any problems. Every copied file is checked against its source by SHA-256. A file that changed replaces the backup copy, and the older copy is kept in a hidden `.file-organizer-retained` folder at the backup; a job can instead leave changed files alone and list them. Files deleted from the source stay at the backup. Each run also writes a summary and a file list to the backup's `Runs` folder.
- **Scheduled and plug-in backups.** A job can run daily or weekly, and can be registered to a backup drive so it starts when that drive is plugged in (and unlocked), under any drive letter.
- **Runs in the background.** When a job starts by itself, closing the window asks whether to keep running in the background (an icon next to the clock) or exit. File Organizer then also starts at Windows sign-in, for your account only and without admin rights; the tray icon's menu turns that off. Opening File Organizer again shows the copy that is already running.
- **Files.** Two independent panes for browsing local folders, with back, forward, up, sorting, multiple selection and keyboard shortcuts. Selected files and folders (with everything in them, up to 20,000 files) can be copied or moved between the panes through the verified queue, and keep their original "last changed" time; a moved folder is removed once nothing is left in it.
- **Transfers.** Copies and moves that wait for a choice, failed or were paused are listed here: Skip, Keep both (a new name such as "report (2).txt") or Replace (the replaced file is kept), Retry, Continue, Pause, and Remove from list (no file is deleted).
- **Kept copies.** A list of the older copies kept when a file was moved or a backup copy replaced. **Put back** copies one back to where it came from through the verified queue; a file already there is never overwritten (it waits on the Transfers page), and the kept copy stays. **Move to Recycle Bin** cleans up the ones you select; nothing is deleted permanently, so a copy stays where it is when its drive has no Recycle Bin or the bin has no room for it.

Behind these pages, the app has a verified copy-and-move queue with a durable journal, so a transfer interrupted by a crash is recovered on the next start. It also has an inventory engine that records the contents of chosen folders in a local SQLite database, with saved search and generation comparison. These have no screens of their own yet.

## Not yet

- Indexing and search screens, an installer and a release.

## Build and run

You need Windows, the .NET SDK version in `global.json` and PowerShell 7.2 or later.

- Run the app: `dotnet run --project src/FileOrganizer.Desktop`. The app keeps its data per user under the local application data folder. Closing the window stops its background work unless you choose to keep it running; a running backup stops after its current file.
- Build and test: `pwsh -NoProfile -File tools/Test-Development.ps1` (locked restore, Debug and Release builds, all tests). Every pull request also runs these tests on a GitHub Windows runner.
- Documentation check: `pwsh -NoProfile -File tools/Validate-Foundation.ps1`.
- A hand check of the Files page: [docs/DESKTOP-CHECK.md](docs/DESKTOP-CHECK.md).

The tests use only generated, disposable folders, never real files.

## Documents

- [Project status](docs/PROJECT_STATUS.md): what is built, how it is checked and what comes next.
- [Requirements](docs/REQUIREMENTS.md), [architecture](docs/ARCHITECTURE.md), [technology](docs/TECHNOLOGY.md), [roadmap](docs/ROADMAP.md) and [benchmarks](docs/BENCHMARKS.md).
- [Contributing](CONTRIBUTING.md) and [rules for maintainers and AI agents](AGENTS.md).

## Review backup exclusions

**Existing jobs also use the expanded defaults.** A Keynote presentation named `slides.key` or a public certificate named `site.pem` will be skipped on the next run unless the job opts in. Files already backed up stay in place.

Before running a backup, review each source folder and the destination. The Backups page offers a "skip build output, caches and Git folders" choice; the settings below are kept in the saved job file and are left unchanged when you edit a job on the page. Add project-specific filenames to `ExcludeFilePatterns` and folder names to `ExcludeFolderNames`. Use `ExcludeTopFolders` on a source for exclusions limited to its immediate subfolders.

The backup engine checks each filename against the [built-in patterns](src/FileOrganizer.Application/BackupJobs.cs) at every depth, ignoring case. By default it skips matches before opening file contents. To include these files for one job, set `"IncludePrivateFiles": true` in that job’s saved definition. A missing or false setting keeps the defaults. Opting in allows **all** the names below, including private keys and credentials. Explicit file and folder exclusions still apply.

- Identity and key store patterns include `*.pem` (including `*.key.pem`), `*.key`, `*.ppk`, `*.p12`, `*.jks`, `*.pfx`, `*.dpapi`, `*.keystore`, `*.snk`, `id_rsa`, `id_dsa`, `id_ecdsa`, `id_ecdsa_sk`, `id_ed25519` and `id_ed25519_sk`.
- Settings and credential patterns include `.dev.vars`, `.env`, `.env.*`, `.git-credentials`, `.netrc`, `.npmrc`, `.pypirc`, `credentials`, `credentials.json`, `secrets.json`, `application_default_credentials.json`, `client_secret_*.json` and `service-account*.json`.

The run summary in `Runs` lists every file skipped by these defaults under its source name and relative path. Treat the summary as sensitive because it contains filenames. The engine does not inspect file contents for secrets. A renamed key, an archive or a configuration file with a different name may still be copied. Review the destination for sensitive files from earlier runs because new exclusions leave existing copies in place.
