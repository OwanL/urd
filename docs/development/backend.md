# Backend development

Core is an ASP.NET-free .NET library. The [server](server.md) composes it with SQLite and the provider manager. See the [session](../architecture/sessions.md), [execution](../architecture/execution.md), [context](../architecture/context.md) and [provider](../features/providers.md) guides for their contracts.

## Storage and migration

`UrdStore` owns the shared SQLite database. `DatabaseSchema` defines the current schema; schema 36 is the durable-data baseline, including development builds. Fresh/version-0 databases create current tables and indexes transactionally and start setup incomplete. Schema 36 profiles upgrade with setup complete. Every later durable schema change must bump the version and register a migration from the previous supported version. `DatabaseMigrations` applies required steps and the version change together in one startup transaction before using data. Steps must not manage transactions, change the version themselves or modify sidecar files. Failed upgrades must leave prior data recoverable; unsupported or newer versions are refused, never reset or downgraded. Verify upgrades and failure recovery with owned test profiles, not live data.

The 75 → 76 upgrade numbers started background calls in dispatch order per session.
`execution_background_calls` maps request and call IDs to numbers without rewriting tool
payloads. History edits remove the mapping but leave the session counter intact.
`BackgroundExecutionStorageTests` covers rollback, retry, reopen and numbering after an edit.

The 74 → 75 upgrade adds nullable `execution_pauses.stream_timeout` for ChatGPT model and
transport timeouts. Older outages remain unclassified. `DatabaseSchemaPauseTests` checks
failed upgrade, retry and reopen with mixed pauses on one provider.

The 73 → 74 upgrade rebuilds fold positions only for sessions with agent questions inside
current-history folds. Those questions no longer split a fold. Only affected sessions advance
`position_version`; messages and fold records are unchanged. `TranscriptFoldPositionMigrationTests`
checks rollback on failed invalidation, retry and reopen without a second version increment.

Schema 73 records an immutable profile key backend; existing bindings remain native. New Linux
system-service bindings are opt-in and use a provisioned systemd credential. The SQL migration
reads or writes no OS credentials or sidecar files.

Schema 72 adds retained operation-addressed Interrupt decisions, immutable input-to-execution
and resume-generation mappings, and queue-only interrupt checkpoints and release receipts.
Admission and queue dispatch share these durable fences; both background dispatch and pre-claim
steering honor the hold. Direct Send and queued-start publication failures fault the registered
start gate instead of leaving a driver parked or releasing it to send after failed handoff.

Schema 71 adds encrypted provider credentials and the profile's OS-vault key binding, including
its one-way browser-cookie format marker. The SQL upgrade preserves legacy credentials;
secret migration runs only after the vault key has been verified and durably bound. Vault
failures leave credentials intact and do not reset sign-ins. See
[profile secret protection](../features/profile-secrets.md).

Schema 70 adds checkpoint-bound Resume receipts and a pending Resume reference on interrupted
pauses. Accepting Resume during cancellation does not clear the pause or release queued prompts;
the root applies it only after owned cleanup drains. Startup revokes pending intents and changes
their interrupt checkpoint identities while retaining receipts, so reopening never replays Resume.

Schema 69 adds a privacy-minimal daily count of primary session closures, without backfill.
The host-local calendar day and count are updated in the same transaction as deletion; children
and rejected or duplicate closes do not add to it. A successful close returns a current snapshot
in the `X-Urd-Closed-Day` and `X-Urd-Closed-Today` headers on its bodyless 204 response.
Cleanup can fail after deletion commits, so an uncertain response can still have incremented the
count; a later successful close reflects that durable deletion. Concurrent responses may arrive
out of order.

Schema 68 adds a session-owned prompt queue. Enqueue receipts keep their identity after dispatch
or removal, and admission to an execution updates the queue in the same transaction.

Schema 67 rebuilds the derived transcript folds and position index so one completed run's
work can collapse across visible steering messages. Raw transcript entries and attachments
are unchanged.

Schema 66 permits GIFs in managed Markdown images. Its transactional table rebuild preserves
image references and dimensions without reading sidecar files; user-image formats are unchanged.

Schema 65 stores nullable width and height for managed Markdown images. New captures save
the dimensions from the existing image header probe; older images remain unknown without
reading or rewriting their files during migration.

Schema 64 backfills lifetime usage from the open `usage_requests` ledger. Each attributed
session has up to two rows: its own attempts and its strict descendants' attempts. The
backfill groups local requests once, then aggregates those groups along the session tree.
Ledger inserts, updates and deletes maintain the rows in the same transaction. Existing
closed summaries and time-window reports are unchanged; closed-session rollups are removed
when closure compacts the ledger. On an owned synthetic profile with 360,000 attributed
attempts, startup including backfill took 1.00 s and reopening took 52 ms. The database
grew by 56 KiB and all 16 compact lifetime reports matched schema 63. These are local
store measurements with no writers; the OS filesystem cache was not flushed.

Schema 63 protects persisted `minimal` and `max` reasoning choices from older readers. Its
migration from 62 advances only the version, without rewriting selections or preferences.

Schema 62 indexes the all-closed transcript fold baseline by rank and weight. Each row stores the
closed start coordinates and that fold's rank and weight reductions; cumulative preceding
reductions map raw positions to closed positions. Migration backfills with a partitioned window,
settlement appends from the indexed predecessor, and an unexpected middle settlement rebuilds
only that session. History edits rebuild the baseline after raw positions in the same transaction.
Fold deletion cascades to the baseline.

On a synthetic chat with 10,000 completed tool turns, a warm midpoint lookup including its
60 descriptors fell from 39 ms to 1.7 ms with all turns closed, and from 41 ms to 2.3 ms
with three open (medians of 12 reads per build). Exact-entry reads showed similar times.
The reader still has to resolve explicitly opened turns: with 1,000 open, the midpoint lookup
took 23 ms. The schema 61→62 upgrade added 1.6 MiB to this fixture. These are local store
measurements, not browser render times or latency targets.

Schema 61 adds settled transcript fold bounds and nullable per-run working milliseconds. Bounds
reference the first work entry and the exclusive final-answer entry in the current revision.
Eligible old runs are backfilled without guessing their duration. New runs accumulate known
working time at the same checkpoints as the session; a missing interval leaves the run unknown.

Schema 60 indexes non-compaction transcript entries by run. Response-header lookups no longer search earlier runs in the same chat.

Schema 59 adds nullable `ui_preferences_json` to `preferences` for motion and attention sounds.
The migration leaves both settings at their defaults.

Schema 58 adds the profile's hidden model choices to `preferences`; an existing profile starts
with an empty list.

Schema 57 adds `session_preparations`. A live claim holds a normalized request fingerprint;
closure scrubs it and retains only the reserved session ID. Legacy sessions still get
`session_creation` at create; prepared primaries get it in the transaction admitting their first
human message. The existing discovery and layout joins therefore never expose an unaccepted
preparation, including after restart. The preparation and session row are inserted together, and
closed IDs cannot be reused.

Image bytes live in the profile's content-addressed image directory, not SQLite. Request provenance distinguishes known not-attempted from attempted; transcript user entries require request links and receipts require their original model selection. Empty sessions have no selection. Storage uses `response_id`/`response_final` and request-global chunk indexes. The instruction catalog at `<DataRoot>/urd.sqlite.instructions.sqlite` is a rebuildable path-only sidecar, separate from the durable `urd.sqlite` and SQLite sidecars.

`PreferenceManager.Read()` supplies an immutable snapshot. The store lazily caches preferences, serializes updates and publishes only after persistence succeeds. Add profile-wide user settings to `UserPreferences`, persist through `PreferencesStorage.Update`, and validate changes in `PreferenceManager`; do not introduce a separate store for each setting. Consumers receive values rather than callbacks per setting. Working-directory fallback applies when creating a session. See [where to save UI state](ui.md#where-to-save-state) for the browser boundary.

## Transcript rendering

`source/backend/markdown-rendering/` owns Markdown parsing, source mapping and render
contracts in `Urd.Core`, outside the harness. `source/backend/transcript-projection/`
projects committed source and row facts into bounded blocks and owns scheduling and the
versioned disposable render cache. The hosting layer publishes ordered viewport updates
on the page's transcript watch. Reads finish before formatting; intermediate changes can
coalesce, and publication checks source identity before exposing derived content. See
[transcript architecture](../architecture/transcript.md) for the read and render contracts.

## Prerequisite and commands

The direct commands below require the exact SDK declared in `source/global.json`; do not
change that pin just to match another machine. The [Build and Package workflows](../releases/guide.md)
resolve their pinned tools automatically.

Run from `source/`, because SDK selection follows the working directory:

```powershell
Set-Location 'C:\dev\repos\urd\source' # or your own copy's source directory
$dotnet = 'C:\Program Files\dotnet\dotnet.exe' # adjust for your SDK installation
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1' # this terminal/child processes only
$env:MSBUILDDISABLENODEREUSE = '1'
& $dotnet --version # must print the global.json pin
& $dotnet restore Urd.slnx --locked-mode --disable-parallel -m:1 -nodeReuse:false
& $dotnet test Urd.slnx --no-restore --configuration Release --disable-build-servers -m:1 -p:UseSharedCompilation=false
```

For iteration, append `--filter 'FullyQualifiedName~ClassName'` to run just the
relevant tests. For a broader pass without launching the browser-tool Chromium
fixtures, use `--filter 'Category!=BrowserToolLoopback'`. Run the real browser-tool
suite with `--filter 'Category=BrowserToolLoopback'` when changing that tool, or
omit the filter to run the full suite. For an isolated run, point `URD_TEST_BROWSER_CACHE`
at an absolute, disposable directory before running the browser-tool Chromium fixtures
or `WebPageVisitorLiveTests`. A cold cache downloads the pinned Chromium. The latter
also requires `URD_TEST_LIVE_WEB=1`; its rendering fixture serves HTML inside the
browser and checks text produced by JavaScript, without contacting a public site.

On Linux x64, run `LinuxChatProcessesTests` normally for the managed supervisor. To exercise
that same suite against the native helper from `urd build`, set `URD_TEST_LINUX_APP` to the
absolute path of the staged `app/` directory for that test command. The tests require the
native executable when the override is set. They do not start a server or use its profile.

Normal restore is locked and must not change the committed `packages.lock.json`
files. A mismatch fails instead of silently upgrading. Restore needs public NuGet
access or already cached packages; it does not require personal credentials.
Test also builds Core, Server and tests with nullable checking and the code-quality gate below.
The command avoids persistent build/compiler servers and limits build parallelism.
If a running development server owns the normal Release files, preserve it and add
`-p:BaseOutputPath=bin/Verification/` to build/test commands. This stages isolated per-project
outputs without changing restore paths. Also add `-p:DefaultItemExcludesInProjectFolder=bin/**`
to exclude every sibling output directory from SDK content globs; otherwise isolated Web SDK
builds can recursively copy previous `bin/` outputs. Cross-process backend and browser integration
fixtures run the test assembly's server entrypoint with a synthetic profile-secret protector, not
production `Main`; they do not validate native vault integration or production CLI composition.
Build the backend tests in Release before browser integration. To select isolated output, set
`URD_TEST_SERVER_ASSEMBLY` to its `Urd.Backend.Tests.dll` (not `Urd.Server.dll`). Never point
test data at a personal profile.

Dependency versions are owned by project references and lockfiles; the shared analyzer is a build-time dependency.

For an intentional reviewed dependency update only, edit the project reference and
regenerate the project locks from `source/` with:

```powershell
& $dotnet restore Urd.slnx --force-evaluate -p:RestoreLockedMode=false --disable-parallel -m:1 -nodeReuse:false
& $dotnet restore Urd.slnx --locked-mode --disable-parallel -m:1 -nodeReuse:false
```

Review the lock changes and run tests before committing. Do not disable locked mode
for ordinary builds. SDK maintenance is a separate explicit `global.json` edit.

## Code-quality gate

Ordinary `dotnet build` and `dotnet test` commands enforce the gate in Core, Server and
their tests, in Debug and Release. No separate lint command, IDE extension, Sonar server
or cloud upload is required. `dotnet test --no-build` deliberately skips compilation
and therefore is not a quality-gate check.

- `source/Directory.Build.props` selects the .NET 10 recommended analyzer rules,
  enables build-time code-style analysis, and loads the pinned Sonar analyzer.
  Compiler/analyzer warnings are errors: a finding stops compilation before tests run.
- `.editorconfig` promotes unused private members, unread private members, dead
  assignments and unused non-public parameters to warnings. Other IDE style rules
  retain their default severities; formatting preferences are not blanket build errors.
- Sonar's enabled-by-default rules catch additional bug and smell patterns. Disabled
  rules and suggestions do not become errors merely because warnings-as-errors is on.
  This is a concrete rule set, not a promise to detect every smell or prove correctness.

Fix findings rather than disabling analysis or lowering severity to make a build pass.
An intentional exception must name the specific rule, explain the actual invariant or
false positive, and cover the smallest practical scope. There is no blanket existing-code
baseline. Current local exceptions preserve private execution signals, deferred validation
of captured input arguments, the async lock's managed-only semaphore use, and deliberately
failing provider cleanup in a test. CA1861 alone is disabled for test sources so expected
arrays stay beside their assertions rather than becoming shared fixture fields; production
keeps that rule. Revisit exceptions when their surrounding behavior changes.

Analyzer upgrades are reviewed dependency changes: update the shared reference and project
locks, triage new diagnostics, then run tests. Verify the gate itself with deliberately bad
code in an isolated copy: builds and tests must exit unsuccessfully with the expected rule
IDs, and clean code must pass again after removing the probe. Passing tests or analyzers
still does not replace review of ownership, concurrency, SQL or error handling.

## Test effectiveness

Prefer improving an existing behavioral case over adding overlapping tests or fixture
machinery. Assert observable outcomes and durable state, not private helper calls or
incidental execution order. Assertions on durable state read through the shared `support/`
readers (`StoredExecutions`, `StoredSubmissions`, `StoredLlmResponses`, `StoredSessions`, `StoredDeliveries`, `StoredTools`),
not ad-hoc SQL, so schema evolution touches one reader instead of every test. If a
`*Tests.cs` file needs a raw `Scalar(...)` call, put `// raw-sql:` and the reason on the
line with the opening `(`, even for a multiline query. The pre-commit hook checks each
staged test file in full. Current-schema constraint checks and fixture-owned witness
tables are the expected exceptions. Forging state the API would never produce (stale revisions, corrupt bytes,
rollback witnesses) stays in arrangement code, shared where repeated (for example
`TemporaryDatabase.ForceHistoryRevision`). Coverage helps find untested paths; it is not a quality score
or a percentage target. For critical invariants, use small semantic mutations in an
isolated copy and verify that tests—not compiler/analyzer errors—reject the broken
behavior. Keep waits bounded and cleanup safe; teardown must not mask the original
assertion failure or dispose resources while owned work may still be running.

## Local secret checks

From the repository root, enable the staged-change commit check on each new Windows x64
checkout:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .githooks/install.ps1
```

The installer downloads pinned Gitleaks **8.30.1**, verifies its SHA256, stores the binary
and license under ignored `.tools/gitleaks/`, and sets only this checkout's
`core.hooksPath` to `.githooks`. It refuses to replace another hook setup. No machine-wide
installation or CI is involved. Other platforms need their native Gitleaks binary at
`.tools/gitleaks/gitleaks` and the same local hook setting; the installer is Windows x64 only.

Commits scan **staged changes**, not the working copy or full history, using the standard
rules in `.gitleaks.toml`. Findings are redacted; findings, scanner errors and a missing
scanner block the commit. Commits do not download tools or run builds/tests. The hook also rejects staged `*Tests.cs`
changes whose raw SQL observation lacks a `// raw-sql:` justification (see Test
effectiveness). Re-run the
installer if the managed scanner is missing; review the version and checksum together
when upgrading it. Investigate findings rather than bypassing the check or adding a
blanket allowlist. Hooks are a local guardrail, not access control or proof that no secret
exists. Existing history needs a separate scan.

Local `.env` files and SQLite databases/sidecars are ignored; `.env.example` and
`.env.template` remain trackable and must contain placeholders, never real credentials.
Git attributes normalize text to LF, preserve detected binary files, and check out
`.bat`/`.cmd` files with CRLF. Adding this policy does not require mass-renormalizing files.

## Outputs and data

Normal generated `bin/`, `obj/` and test results stay inside the repository and are
ignored. NuGet uses its standard package cache. The instruction-resource catalog is a
rebuildable sidecar at `<DataRoot>/urd.sqlite.instructions.sqlite` (plus SQLite sidecars),
separate from the durable `<DataRoot>/urd.sqlite` session database. Tests own disposable
temporary SQLite directories; they must not open personal sessions, credentials or the per-user
OS profile. Build/test never resets application data. See the [portable Windows trial](../releases/guide.md)
for packaging and staged-build activation. When agents share a checkout, assign one owner
for restore/build/test and run commands that write the same outputs serially. Agree on file
ownership before editing; if unexpected edits overlap your work, check with the other writer
or the owner before replacing them.
