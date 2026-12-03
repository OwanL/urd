# Backend development

Core is an ASP.NET-free .NET library. The [server](server.md) composes it with SQLite and the provider manager. See the [session](../architecture/sessions.md), [execution](../architecture/execution.md), [context](../architecture/context.md) and [provider](../features/providers.md) guides for their contracts.

## Storage and migration

`UrdStore` owns the shared SQLite database. `DatabaseSchema` defines the current schema; schema 36 is the durable-data baseline, including development builds. Fresh/version-0 databases create current tables and indexes transactionally and start setup incomplete. Schema 36 profiles upgrade with setup complete. Every later durable schema change must bump the version and register a migration from the previous supported version. `DatabaseMigrations` applies required steps and the version change together in one startup transaction before using data. Steps must not manage transactions, change the version themselves or modify sidecar files. Failed upgrades must leave prior data recoverable; unsupported or newer versions are refused, never reset or downgraded. Verify upgrades and failure recovery with owned test profiles, not live data.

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

## Markdown rendering

`source/backend/markdown-rendering/` owns transcript formatting outside the harness, in the `Urd.Core` assembly. The harness supplies bounded content reads, not Markdown types. `MarkdownParser` produces a render index, `MarkdownPageReader` serves bounded forward/backward pages and manifests, and `MessageMarkdownScheduler` coordinates source capture, queued parsing and separate large/small BelowNormal lanes. Leases keep generations readable during handoff and count against explicit cache budgets. `MessageMarkdownService` resolves positioned text and returns independently owned public leases; `MarkdownRenderJson.Options` is the shared immutable wire-size contract. The server composes the page-scoped bridge; SSE disconnect cancels pending opens and releases delivered leases. Shutdown drains the service and HTTP requests before disposing shared storage.

The phase-2 shadow reader is an explicit `UrdStore.OpenTranscriptProjection()` opt-in; the
preview publisher opens it on demand; legacy transcript routes still use the original renderer.
A read returns a ready window of flat blocks, a deferred exact rebuild key, or an exact rebuild
error. Ready windows keep row facts separate from cached Markdown. Dispose the reader before
its store. The position index supplies committed revision, order and extent; cache identities
alone never authorize a read. The reader warms recent committed changes without registering
an HTTP watcher. Its versioned `*.transcript-cache.sqlite.*` files are disposable; they hold
checked, compressed settled records, not authoritative row facts. An unfinished message
manifest is a miss, including after restart. Each cache partition owns a versioned database
and reserves space within its file cap for the SQLite journal.

Stored misses and live reads use the same settlement logic over bounded storage reads.
Checkpoints preserve proven closed roots and some open container ranges: fences,
lists and closed inner blocks in explicit quote chains. At a proven item boundary a tight list
can release its source without fixing its final spacing. One formatter revision changes
its layout descriptor over the prior block range, appends new slices and replaces the
frontier. The reader applies this before returning a window. Disk cache packs stay
immutable; a generation-fenced list layout overlay resolves on read and is never visible
before the message manifest completes. An anchored cold read cannot stop inside a list
whose layout is still provisional. Phase 3 publishes this as a coherent window, not a
separate range-delta wire operation.

A supported giant root or quoted paragraph cuts at a word boundary in an 8 KiB
UTF-8 source budget, with fixed source lookahead. A single long word can cut at a
Unicode scalar. Each fragment keeps the original paragraph and quote origins and starts
a new packing group. After an explicit quoted blank, a later giant paragraph gets its
own source budget without reopening the earlier quote. An existing quote-only checkpoint
can also resume into a giant paragraph. Only inline syntax spanning a forced cut may
render differently. Setext and GFM can still reinterpret the open paragraph. A late flip
rereads its committed source, revises the affected suffix and frontier together,
and updates only the unpublished cache manifest. The mutable tail keeps the suffix,
not a duplicate of the reread source. Exceptional repair reparses the affected
range and may scan earlier chunks to reopen it. Anchored reads cannot end within
a still-provisional range.

A top-level HTML checkpoint restores the original termination rule using a short synthetic
opener, even when the completed opening line is long. It emits original literal text and
settles only at complete body lines. A bounded paragraph probe cannot treat an apparent
HTML opener as prose when it cannot see the full candidate tag line.

Unindented root fences and supported explicit quote chains can replay a completed opener
of up to 8 KiB, including Unicode and escaped info and arguments. Continued slices refer
to the original fragmented metadata without publishing it twice. A completed, exactly
mapped top-level code line can also resume at a render atom, keeping its line number,
source origin, part numbers and newline mapping. This does not cut an unfinished physical
line: a later NUL can change all of its exact mappings to containing ranges, and a pending
CR can become CRLF. Fences with larger openers, still-oversized literal lines and unproved
nesting remain subject to the exact rebuild path below rather than retaining unbounded
foreground source.

If a stored parse cannot keep its unsettled source within 64 KiB, it still falls back
to the whole-message oracle rather than changing the render. This is a checkpoint attempt
limit, not a scratch memory limit. The reference settler indexes Markdig's normalized labels,
including unresolved ones, for top-level paragraphs and headings that start at a physical line
boundary, use no pipe syntax, and fit within 4 KiB of source. Completed definitions survive source
cuts; the first valid definition wins. A definition at the mutable end can change until its syntax
closes. Refresh affected groups of up to 8 KiB and the frontier together, including any separate
destination records, without reparsing intervening roots. Foreground checkpointing accounts for
committed and mutable definition strings and unresolved label/root edges, with a 1 MiB weighted
metadata budget (not a managed-heap measurement). A single reference update is limited to 512
affected roots and 64 KiB of their source including replay gaps. Before replay, bounded mode also
limits a conservative expanded-work estimate to 16 MiB: affected source bytes (including replay
gap allowances) multiplied by the sum of UTF-16 byte lengths of all effective definition URLs and
titles. This accounts for repeated uses and already known definitions, but may overestimate actual
work; it is not a managed-heap limit. Exceeding a budget requests the exact off-foreground rebuild
before replay; it does not limit message length or discard references. Foreground parsing separately
charges resolved reference values as Markdig encounters candidate lookups, including local and settled
definitions. Repeated uses count separately against a 1 MiB weighted allowance per append, before the
parser produces typed records. That allowance includes checkpoint probes and may count syntax that
would not ultimately render as a link. Exact background formatting does not apply these foreground
limits. The cache repairs only an unpublished generation. If the number of records changes, the cache
also reranks later manifest entries without rewriting their immutable bodies.

Reference-dependent roots whose structure cannot be proved (including pipe grammar and
unbounded open constructs) use the conservative gate. An unproved open construct cannot keep
more than 64 KiB of live source between foreground appends. If it hits that limit, a structural
flip needs a larger source reread, or a localized reference repair cannot prove exact viewport
coverage, the formatter drops the live parser and queues an exact committed-source rebuild
outside the foreground lane. The same rule applies to stored viewport misses. This preserves
rendering and bounded output slices, but is not an incremental proof for those constructs.
Viewport misses and warm fills use the same bounded, separate exact queue. Demand outranks
hints, and duplicate anchors share work for the same committed extent. The queue has one pending
descriptor per session and runs just one rebuild at a time. A viewport returns without waiting
for admission, parsing or publication. Completion triggers reconciliation after reserving the
next job, so a full queue can be retried on completion or heartbeat. A failed attempt is retained in
a bounded outcome set. Unchanged demand does not immediately respawn it; explicit Retry
requests another attempt but does not change the cap.

Exact packs use a separate cache partition within the combined 320 MiB hard disk budget.
Cache reads never wait for the exact writer. Completion requires a successful manifest and
strict committed-extent checks: an append, closure, retraction or edit cannot authorize a stale
key. Failure exposes no partial window.

The Windows exact rebuild runner uses a one-shot child created in a private one-process
job with a 96 MiB private commit limit and kill-on-close. Before resuming its first thread,
the host sets and checks the kernel's hard working-set maximum at 63 MiB total, including
runtime startup, managed and native allocations, and resident mapped pages. This leaves
room below the approximately 64 MiB budget for page-granularity effects; it does not
measure whole-machine page cache or kernel memory. The commit limit separately prevents
unbounded paging. The child rechecks the limits before opening its private pipe, reads
its captured extent over separate read-only SQLite snapshots, and encodes exact blocks
one at a time. It never opens the derived cache. The host checks block identity, rank,
record size and the success trailer plus process exit before trying to publish the
unpublished generation under a fresh source fence. Cancellation kills and joins the
child; an exhausted or missing limit is not permission to retry in-process.

The runner reports itself unavailable on Linux and macOS. This does not affect ordinary
checkpointed reads. On Linux, `RLIMIT_RSS` does not enforce a resident ceiling and
`RLIMIT_AS` covers virtual reservations rather than residency. A Linux alternative would
require usable cgroup v2 memory delegation and a launch inside the constrained group from
startup. [`memory.max`](https://docs.kernel.org/admin-guide/cgroup-v2.html#memory) limits
cgroup-accounted memory, can temporarily be exceeded, and does not bound exact RSS growth.
A deployed alternative needs its own lifecycle and pressure qualification.
No equivalent hard resident cap is qualified on macOS. A GC heap ceiling or a periodic
sample is not a substitute on any host.

Whole-message exact parsing is still synchronous inside the isolated worker. The broader
streaming and end-to-end budgets remain separate qualification gates, including
high-fanout reference repair and count-changing manifest reranking. Oversized inline
values remain separate bounded records that must resolve before reveal.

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
at an absolute, disposable directory before running `BrowserToolLoopbackTests` or
`WebPageVisitorLiveTests`. A cold cache downloads the pinned Chromium. The latter
also requires `URD_TEST_LIVE_WEB=1`; its rendering fixture serves HTML inside the
browser and checks text produced by JavaScript, without contacting a public site.

Normal restore is locked and must not change the committed `packages.lock.json`
files. A mismatch fails instead of silently upgrading. Restore needs public NuGet
access or already cached packages; it does not require personal credentials.
Test also builds Core, Server and tests with nullable checking and the code-quality gate below.
The command avoids persistent build/compiler servers and limits build parallelism.
If a running development server owns the normal Release files, preserve it and add
`-p:BaseOutputPath=bin/Verification/` to build/test commands. This stages isolated per-project
outputs without changing restore paths. Also add `-p:DefaultItemExcludesInProjectFolder=bin/**`
to exclude every sibling output directory from SDK content globs; otherwise isolated Web SDK
builds can recursively copy previous `bin/` outputs. Browser integration can target that server assembly
with `URD_TEST_SERVER_ASSEMBLY`; never point its temporary test data at a personal profile.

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
not ad-hoc SQL, so schema evolution
touches one reader instead of every test. Raw `Scalar(...)` observation inside a `*Tests.cs`
file needs a same-line `// raw-sql:` justification, which the pre-commit hook enforces on
staged files; current-schema constraint checks and fixture-owned witness tables are the expected
exceptions. Forging state the API would never produce (stale revisions, corrupt bytes,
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
