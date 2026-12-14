# File Organizer by Limited Underground

An open-source, installed file-management application planned for Windows 11, with Linux as a future platform. Official distribution will be free. Personal and commercial use and community modifications are welcome under [Apache License 2.0](LICENSE).

**Local host continuation — November 10, 2026:** local dev/20261110 preserves the executable baseline and adds filename-extension filtering through the saved-query port and host view-model. Final Debug/Release each pass 221 host tests with seven explicit skips and zero warnings/errors. No extension desktop control, real indexing or GUI acceptance is claimed. See [current project status](docs/PROJECT_STATUS.md); earlier counts below remain historical.

**Historical saved-search checkpoint:** the bounded FO-012 Inventory view adds selected-root saved Name/Path literal matching and Kind filters to generation-pinned paging. Normal Debug/Release each passed 170 tests with six explicit skips; the separate 88-case query benchmark, actual desktop filter navigation and final independent audits passed. Completion evidence was saved/read back under the existing FO-012 item, which remains In Progress for its broader search/storage/snapshot scope and dependencies. FO-005 remains verified Done. There is no source scan, transfer engine, installer or release. See [project status](docs/PROJECT_STATUS.md) for evidence, tracking facts and limits.

Confirmed baseline: C#, .NET 10, SQLite, offline core operation. Avalonia is the preferred UI, subject to technical evaluation.

Development requires .NET SDK 10.0.303 and PowerShell 7.2+. Run `./tools/Test-Development.ps1` for locked restore, Debug/Release builds and tests. Launch `dotnet run --project src/FileOrganizer.Desktop` for the shell. Normal application state uses the per-user LocalApplicationData convention; developer smoke runs require the marked disposable fixture described in [project status](docs/PROJECT_STATUS.md). Closing the window stops the in-process worker. No folders are scanned.

The Windows-only test harness creates small, owned fixtures beneath ignored `artifacts/FO-003-fixtures-20261029/fixtures/`, retains manifests and receipts, and has no cleanup API. It exercises deterministic throw/cancel checkpoints without running the large benchmark or production recovery scenarios in the [benchmark plan](docs/BENCHMARKS.md).

Choose **Inventory** to read saved catalogues and 50-row pages. Refresh selects current saved publication; Previous/Next remain pinned to one generation and warn if publication changes. A known catalogue with only unfinished attempts shows status without staging rows. The view explicitly reports non-atomic observations and unknown live-drive availability. Cancel, navigation and shutdown invalidate stale completions; shutdown joins every outstanding read before releasing the profile lease. Fresh schema-1 profiles show no saved inventory; opening this view does not create or migrate an inventory database or start indexing.

Choose Name or root-relative Path, enter up to 128 UTF-16 code units and choose All/File/Folder/Excluded-link kind, then **Apply** or press **Enter**; **Clear** resets the applied filter. Typing alone runs no query. Matching is literal fixed ordinal case-insensitive substring search: `%`, `_`, quotes and whitespace are literal, with no automatic Unicode normalization or volume case detection. The applied summary is separate from draft controls; counts describe the saved catalogue total, not a filtered-total count. Cursor history resets when filters change. Active-filter evaluation has cancellation and typed time/work limits; it does not promise a universal five-second query or shutdown deadline.

The completed FO-005 engine retains resumable SQLite-backed capture/frontier/verification and schema-3 storage. Its separate approved native initial scan and million-metadata-entry capacity evidence remain historical acceptance for FO-005, not global FO-012 search qualification. Core saved-result reads remain offline; this UI neither probes drive presence nor treats an unavailable source as deleted.

The authorized B01 run uses one million **synthetic metadata entries**, not one million physical files. The separate authorized B02 initial-scan case uses 20,000 generated files/1 GiB in an internally minted root; no incremental mutation/deletion or FO-006 work is included. Both expensive cases require explicit filtered Release opt-in and are skipped by normal regressions. [Benchmarks](docs/BENCHMARKS.md) owns reproduction/budgets; current counts and actual outcomes belong to [project status](docs/PROJECT_STATUS.md). IX-01 passed for selected disposable roots. Full FO-004 filesystem-capability/removable qualification and downstream gates remain open under their existing tasks.

Start with [project status](docs/PROJECT_STATUS.md), then [requirements](docs/REQUIREMENTS.md), [technology evaluation](docs/TECHNOLOGY.md), [architecture](docs/ARCHITECTURE.md), [roadmap](docs/ROADMAP.md), and [benchmark plan](docs/BENCHMARKS.md). [Contributing](CONTRIBUTING.md) owns development and maintenance rules. [Publication proposal](docs/PUBLICATION.md) owns the proposed GitHub setup.

## Review backup exclusions

**Existing jobs also use the expanded defaults.** A Keynote presentation named `slides.key` or a public certificate named `site.pem` will be skipped on the next run unless the job opts in. Files already backed up stay in place.

Before running a backup, review each source folder and the destination. Add project-specific filenames to `ExcludeFilePatterns` and folder names to `ExcludeFolderNames`. Use `ExcludeTopFolders` on a source for exclusions limited to its immediate subfolders.

The backup engine checks each filename against the [built-in patterns](src/FileOrganizer.Application/BackupJobs.cs) at every depth, ignoring case. By default it skips matches before opening file contents. To include these files for one job, set `"IncludePrivateFiles": true` in that job’s saved definition. A missing or false setting keeps the defaults. Opting in allows **all** the names below, including private keys and credentials. Explicit file and folder exclusions still apply.

- Identity and key store patterns include `*.pem` (including `*.key.pem`), `*.key`, `*.ppk`, `*.p12`, `*.jks`, `*.pfx`, `*.dpapi`, `*.keystore`, `*.snk`, `id_rsa`, `id_dsa`, `id_ecdsa`, `id_ecdsa_sk`, `id_ed25519` and `id_ed25519_sk`.
- Settings and credential patterns include `.dev.vars`, `.env`, `.env.*`, `.git-credentials`, `.netrc`, `.npmrc`, `.pypirc`, `credentials`, `credentials.json`, `secrets.json`, `application_default_credentials.json`, `client_secret_*.json` and `service-account*.json`.

The run summary in `Runs` lists every file skipped by these defaults under its source name and relative path. Treat the summary as sensitive because it contains filenames. The engine does not inspect file contents for secrets. A renamed key, an archive or a configuration file with a different name may still be copied. Review the destination for sensitive files from earlier runs because new exclusions leave existing copies in place.
