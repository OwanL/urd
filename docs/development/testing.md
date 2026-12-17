# Test scope and budget

Tests and their helpers must not exceed application source in size. This is a hard
budget selected by the owner, not a target for compressed formatting. Prefer one
clear behavioral owner per guarantee; remove duplicate scenarios before adding
another fixture or abstraction. Keep independent cases named and failures useful.

Review the budget locally when changing tests. Count physical lines, including
blanks, in first-party C#, JS/TS, JSX/TSX, CSS and HTML under `source/`. Test
directories, test/spec files and helpers count against the test budget.
Tracked and unignored new files count;
deleted files, dependencies, generated outputs, docs and project metadata do not.
Moving helpers elsewhere or packing statements onto one line is not a reduction
in maintenance cost and must not be used to evade the budget.

## Coverage ownership

| Boundary | Representative guarantees |
| --- | --- |
| Storage | Admission/receipt atomicity, durable output ordering, Stop retirement rollback, tool claim/result failure, provider/native-context rollback, Unicode content paging, indexed recent history and keyset listing. |
| Schema | Fresh creation, reopen, refusal of unsupported versions, current constraints and large payload retention. The `DatabaseSchema*Tests` classes cover targeted upgrades and rollbacks with reconstructed schemas. `Schema36UpgradeSmokeTests` verifies that opening a database created from frozen historical schema-36 DDL preserves representative synthetic data. This is not acceptance against a populated profile shipped by a historical release. |
| Sessions | Concurrent exact retries, canonical handles, initiating selection, safe-boundary steering, stale Stop isolation, held cleanup/callbacks, failed Stop writes and multi-session shutdown. Starting-context composition and exact instruction/tool restoration across loops and reopening, without duplicate user input or stale-definition execution. |
| Execution | Positive completion evidence, buffered Unicode output/deadline flush, write-failure fencing, parallel/background tool ownership, waiting, Stop/failure drain and explicit no-replay recovery. Real SDK loops exercise both provider APIs, direct/background image results, native context persistence and reopen. |
| Providers | Issued identity/state/account binding, private context scope, uncertain refresh persistence/recovery, credential mutation and cancellation drain, representative rejected native output and secret-safe errors. |
| HTTP | Representative session/provider wire/status/selection flows, browser admission, disconnected acknowledgements, host draining and exclusive process data ownership. Core policy is not replayed through every route. |
| Browser logic | Fast Node tests own shared transport, client mappings, draft/receipt uncertainty and feature state/geometry models. Browser viewer input and layout have separate Chromium checks; offline real-server/SDK integration covers the HTTP boundary. |

Use small data tables when cases exercise genuinely different outcomes through the
same setup. Assert observable results, not private task identity or incidental
serialization/planner wording. A wire field, transactional boundary or bounded
query requirement may itself be a contract: retain a direct assertion where it is
needed. Keep cancellation and cleanup barriers deterministic and waits bounded.

Deadline-policy tests should advance a controlled monotonic clock rather than race
short wall-clock sleeps. Polling intervals may wait for an observable condition;
elapsed time alone does not prove asynchronous work has finished. Release held work
and join its cleanup on assertion-failure paths before disposing its storage.
Resource-selection fixtures should own their candidate files and exclude bundled or
ambient resources unless discovery of those resources is the behavior under test.
When a provider handles both auxiliary and main requests, route scripted replies by
request role rather than arrival order. Compare repeated runs of the same source and
build before classifying a failure as intermittent; record intervening fixes separately.

## Coverage limits

The owner-approved budget reductions removed coverage, not application behavior. The
retained suite is **not coverage-equivalent** to the former suite: it keeps representative
boundaries rather than exhaustive CRUD, validation, codec, cancellation, timer, lifecycle,
provider-refresh and combined-failure matrices. HTTP failures, tool/image edge cases,
live-web routes and browser settings races remain selectively covered. A host-crash
child-cleanup case does not qualify every process integration.

The general workspace/renderer DOM suite was removed; browser-viewer tests do not restore
it. Chromium tool cases retain a wide actionable spill, output budgeting, pre-commit
cancellation and post-commit navigation timeout, not the former deep spill, exact cut
notice or held-response pre-commit timeout cases. Viewer dialog reopening is checked by
click, not every key/deadline variation. Agent communication retains a foreground child
report and primary-only user-question checks, including CRLF/Unicode answers, not every
answer-input variation.

Browser tests check screenshot coordinates in Chromium and block a resize during a
controlled click, not repeated real-browser resize races. Web rendering uses one
intercepted page, not a burst of concurrent reads. Login submission covers clicks
with navigation and Enter with navigation prevented. Tests check dialogs during
click-triggered navigation, not direct navigation to the same alert. Tab selection
covers diffs and unchanged pages, not the first view after listing an unseen tab.
Snapshot and diagnostic tests sample changes and deduplication, not every size or
cancellation boundary.

Provider integrations sample reasoning levels and retry paths. Interrupted tool drafts
are retried on Chat Completions and stopped on Responses. Manual compaction and model
switching are checked separately, not as a combined ChatGPT flow.

The backend suite samples model buckets and compaction provider scopes. Edit-and-reopen
tests keep the first and middle turns, and history navigation covers an abort while
already waiting. Route validation, cache access bookkeeping and title fallback checks
are selective rather than exhaustive.

Routine transcript tests use smaller histories and indexed query-plan checks, not a
100,000-entry latency workload. Formatting fixtures cross background-format and cache-pack
boundaries; they do not qualify multi-megabyte message latency or memory use. Catalog
fixtures cover selection and scripted overflow, not large-catalog stress. Qualify scale
and native resource recovery separately.

Schemas below 36 are unsupported. Every later durable schema change still requires
migration and failure-recovery verification under [the data policy](../../AGENTS.md).
Historical test counts and reset-era checks are not current compatibility evidence.
For new regressions, strengthen an existing behavioral owner or replace a weak scenario
where possible while respecting the hard budget.

## Separate Chromium checks

The browser viewer has its own input and layout tests. Run
`npm run test:browser` from `source/ui/` to exercise those tests; `npm test` does not
launch Chromium. The backend browser-tool loopbacks have a separate filter. See
[backend development](backend.md#prerequisite-and-commands).
The old general workspace/renderer DOM coverage is not restored.

### Release packages

Run `node --test scripts/package.test.mjs scripts/package-target.test.mjs scripts/capture-source.test.mjs`
for release selection, source capture and failure handling. For ZIP, tar and VSIX layout checks,
build `source/tools/portable-archive/PortableArchive.csproj` in Release and run
`node --test source/tools/portable-archive/portable-archive.test.mjs`. Run
`scripts/release-repository.test.sh` via `sh`, with the built `ReleaseRepository.dll` path,
for the editable Git baseline and cross-target executable modes. These fixture checks don't
replace packaging from an actual clean commit and inspecting the resulting archives.

The Linux x64 suite includes command setup. To rerun it separately after the build, use
`bash scripts/command-setup.test.sh source/hosting/server/bin/LocalTests/Release/net10.0`.
This copies the test apphost to a temporary package and uses a disposable home for registration,
repair and removal. The lifecycle fixture also uses an owned temporary profile to check command
target changes and `start` / `stop` behavior:
`bash scripts/command-lifecycle.test.sh source/hosting/server/bin/LocalTests/Release/net10.0`.
Never test setup against your own shell files or live profile.

On Windows, run `node --test scripts/windows-entrypoints.test.mjs` for the build wrapper and
immutable per-build entrypoint layout. It checks that `builds/<id>/Start.exe` is produced and a
legacy `staged/` folder remains untouched; it does not qualify native Windows profile discovery
or lifecycle behavior. Windows and macOS CLI transport/lifecycle still need native testing.
Cross-publishing and portable fixtures alone do not establish native support.

### Packaged Linux browser acceptance

On a separate Ubuntu Desktop x64, use the retained Linux x64 release archive and this
repository's `scripts/packaged-browser-acceptance.mjs` (copy that script separately; an older
archive may not contain it). Run as an ordinary user, with the OS libraries needed by the
packaged Node and Chromium and a working stock Chromium sandbox. Do not disable the sandbox.
No system Node, npm, existing Urd profile or managed cache is needed.

Extract the archive into a new directory and set `RELEASE` to the single extracted top-level
`Urd-linux-x64-*` directory, and `SCRIPT` to the absolute path of the copied repo script.
Use absolute paths; keep the temporary directory until the test is complete:

```bash
TRIAL=$(mktemp -d)
tar -xzf /absolute/path/to/Urd-linux-x64.tar.gz -C "$TRIAL"
RELEASE=/absolute/path/to/extracted/Urd-linux-x64-directory
SCRIPT=/absolute/path/to/packaged-browser-acceptance.mjs
NODE="$RELEASE/app/.playwright/node/linux-x64/node"
"$NODE" "$SCRIPT" --self-test
```

While online, explicitly permit a **one-time download** into a new disposable seed. The
packaged driver chooses its own pinned revision; the script refuses an existing destination
and removes its newly created destination if preparation fails. Do not point it at a real
managed cache. This step uses the network and does not exercise Urd's provisioning code:

```bash
URD_BROWSER_PREPARE=1 "$NODE" "$SCRIPT" --prepare "$RELEASE" "$TRIAL/seed"
```

Disconnect all non-loopback network interfaces and isolate the test environment from real
network access before continuing. The script checks interface addresses, but that check is
not a firewall or proof of isolation. Run:

```bash
URD_BROWSER_ACCEPTANCE=1 URD_BROWSER_CACHE_SOURCE="$TRIAL/seed" \
  "$NODE" "$SCRIPT" "$RELEASE"
```

The script verifies the seed matches the packaged driver, copies it to a fresh temporary
managed cache, creates a fresh profile, and uses only a loopback provider and fixture. It
requires actual `browser` navigation and click, `web_read` refusal of a private URL, and exit
of the observed Chromium processes. It removes its temporary profile and cache on normal
exit; remove `"$TRIAL"` yourself after the trial. This is a **seeded-cache** check, not
proof of Urd's cold first-use download or a successful public-page read. `--self-test` checks
the fixture and preparation guards only; it does not launch Urd or Chromium.

## Verification

On Linux x64, run `bash scripts/test.sh` for local end-to-end verification. It checks
and builds the UI, builds the Release backend, and runs the backend, Chromium,
UI/server integration, VS Code, command setup and release fixture suites. The backend and UI
builds overlap. The real-server suites use this run's UI bundle without replacing
`source/ui/dist`. The runner reports each stage's time, total wall time, and a
directory with all logs. Only the local test build omits the Git revision from
assembly versions and disables Source Link, so committing already-built source
does not force a full rebuild. Release builds retain both.
Windows-only fixtures skip on Linux. Actual release packaging and native desktop acceptance
are still separate.

Before using the runner, install the pinned tools, locked UI dependencies and Playwright
Chromium as described in [UI development](ui.md#toolchain-and-checks) and
[backend development](backend.md#prerequisite-and-commands). Restore NuGet dependencies
from `source/` before the first run and after package changes:

```bash
dotnet restore Urd.slnx --locked-mode
dotnet restore tools/portable-archive/PortableArchive.csproj --locked-mode
dotnet restore tools/release-repository/ReleaseRepository.csproj --locked-mode
```

Warm the pinned backend Chromium cache with a focused `Category=BrowserToolLoopback` run
before timing this command. The runner uses `bin/LocalTests/` and `obj/LocalTests/`
for backend builds and reuses the locked restore in `obj/`. It does not replace a
running development server's build. For focused checks,
use the commands in [backend development](backend.md#prerequisite-and-commands) and
[browser development](ui.md#toolchain-and-checks).

The size budget is a maintenance constraint, not a substitute for these checks or for
reviewing whether assertions would catch a real regression. Test fixtures must
use owned temporary data and fake providers, never the user's live profile.


## Code shape and review

These are engineering review signals, not hard limits or substitutes for behavioral requirements. Follow [AGENTS.md](../../AGENTS.md) for code style.

## What matters more than size

1. **One clear responsibility and lifetime.** A class should own a recognizable piece
   of behavior/state, not collect everything related to sessions or the backend.
   Keep invariants that must change together under one coordinating owner.
2. **Controlled state.** Mutable fields are private; callers issue meaningful commands
   rather than change flags or collections directly. Read models are consistent
   snapshots, not references to live mutable collections. Identify who may write each
   state group and when; private visibility alone does not prevent stale writes.
3. **Explicit boundaries.** Make admission, execution identity/revision checks,
   transaction boundaries, cancellation and settlement visible in the design. Avoid
   hidden constructor I/O or background work; start/stop resources deliberately.
4. **Useful abstraction, not ceremony.** Use an interface for a real boundary or
   variation, not for every class. Composition is the default; retain the selected
   small session hierarchy without inventing unsupported base hooks. No generic
   managers, event buses, factory/service chains or DTO wrappers without a current need.
5. **Readable operations.** A method should describe a coherent operation; extract
   helpers when their names clarify it or provide genuine reuse. Do not scatter an
   atomic operation across tiny methods merely to make each one short.
6. **Behavioral evidence.** Test boundary behavior and invariants, not private helper
   structure. Review the initial implementation against the approved design; document
   material departures instead of allowing the first draft to become accidental policy.

Favor concrete domain names, direct operations and cohesive classes. Shorter code is not
automatically clearer.

## Naming and discoverability

- Make each snippet understandable locally through its names and structure. The owner
  reaffirmed this priority during the incremental quality review: code should document
  itself, rather than depend on a tour of the surrounding system.
- Read operation names at their call sites: identify the action and its subject.
  The receiver supplies context, not a missing purpose. A reader should not need to
  open a method body to discover what is submitted, recorded, stopped or returned.
  Do not lengthen names that are already unambiguous in context.
- Names must describe the actual effect and completion guarantee. Submitting input
  is not accepting it; acceptance is not successful execution; saving final text is
  not finishing cleanup. Keep these distinctions visible without encoding the whole
  contract in a method name.
- Name flags and intermediate values for the facts they represent, including units
  where relevant. Do not use one label for different lifecycle states, or hide a
  semantic mismatch behind a friendlier name. Important conditions should read from
  named facts rather than unexplained numeric reader positions or nested ternaries;
  keep decision priority and transaction boundaries visible.
- Name data types for the values or facts they represent, rather than phrases that
  read as instructions. Operations belong in method names. A cohesive record is
  justified by keeping related data together; unclear naming alone is not a reason
  to replace it with a parameter list.
- Use `Llm` for Urd-owned data types describing language-model requests, responses
  or their outcomes, so their source or target is explicit. Avoid ambiguous `Chat`
  or `Output` labels for those concepts. Keep external SDK names such as `IChatClient`
  and `ChatMessage` unchanged; session/run concepts retain their own vocabulary.
- Give each class its own file. Small data-only types (records, enums) of one concept
  share a file named for that concept, such as `Input.cs` or `Messages.cs`. Give each
  type a one-line comment saying what it is.
- File placement and short boundary comments should make purpose, producer/consumer
  roles and important lifecycle guarantees apparent. Do not cram the whole contract
  into a long identifier or require a separate glossary to understand a declaration.

## Control flow and failure paths

- Put a loop's normal termination condition in its header. Use `foreach` / `await foreach`
  for straightforward enumeration; use a meaningful condition for polling or manual reads.
  Do not use `while (true)` or `for (;;)` with exits hidden in the body, or replace them
  with a flag that merely disguises the same control flow.
- Keep progress visible: each pass consumes input, advances a cursor, or awaits a specific
  event. Polling tests need a deadline. A bounded loop may still exit early when the next
  item will not fit; keep that reason beside the exit rather than adding artificial state.
- Separate waiting from processing when their responsibilities differ. For an async stream
  with timed flushes, make the pending read and its cleanup ownership explicit; never start
  a second read while the first is pending or dispose work before it has stopped.
- Name the facts behind decisions and preserve their priority. Prefer guard clauses to
  nested branches, and let SQL ordering name its columns instead of their positions.
- Comments explain constraints and reasons, not what an obvious statement does. Do not
  replace meaningful names with narration or turn an uncertain failure into success.

## Size signals — prompts for review, not targets

| Signal | Review question |
| --- | --- |
| Method exceeds roughly **60 meaningful lines** | Does it contain separable operations or tangled branching? Is the longer form clearer for an explicit state transition/transaction? |
| Substantial class exceeds roughly **500 meaningful lines** | Does it still have one coherent responsibility and lifetime, or has it accumulated unrelated jobs? |
| Constructor needs more than roughly **5 collaborators** | Does this object really coordinate all of them, or is it absorbing another owner's work? |
| Several unrelated mutable-state groups or a broad public surface | Can we explain one owner/invariant for each? Are callers being handed internal controls? |

These size signals are **not automatic failure thresholds**. Comments, data literals,
generated code and test fixtures need judgment, not identical line-count treatment.
Do not create parameter/state bags solely to beat a count. Small classes are fine;
a justified larger class/method can also be the better design. No file-size gate is
proposed. The separate [code-quality gate](backend.md#code-quality-gate)
enforces selected analyzer rules during builds and tests; its findings need real fixes
or narrow, documented exceptions, not code reshuffling to beat a metric. Neither these
signals nor analyzer rules override accepted behavioral requirements.
