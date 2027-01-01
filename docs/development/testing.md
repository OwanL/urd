# Testing and review

Use owned temporary data and fake providers. Do not test against a user's live profile,
shell setup, OS keyring or provider account. Assign one owner for commands that write the
same build outputs. Start with the smallest check that would catch the regression.

## Verification

| Change | Start here |
| --- | --- |
| Core, storage, host or CLI | [Filtered .NET tests](backend.md#prerequisite-and-commands) from `source/`; for schema changes also check [upgrade and failure recovery](backend.md#storage-and-migration). |
| Browser UI | [UI checks](ui.md#toolchain-and-checks) from `source/ui/`: `npm run check`, `npm test`. Add `npm run test:browser` for Chromium interaction and layout, `npm run test:integration` for the built test server. |
| Browser tool or web reader | [Backend loopbacks](backend.md#prerequisite-and-commands), not just the UI viewer tests. |
| VS Code sidebar | `npm --prefix source/vscode test` from the root; [desktop startup and tray handoff](../releases/guide.md#vs-code-distribution) need separate native trials. |
| Launcher, package or release tooling | [Command and release fixtures](#release-packages); [native acceptance](../releases/guide.md#release-qualification-gates) is separate. |
| Integrated change | `urd test` from the checkout (Linux x64); use `--source <root>` to select another tree. |

### Full local suite

Use the pinned [SDK](backend.md#prerequisite-and-commands), [Node, npm, locked UI dependencies
and Playwright Chromium](ui.md#toolchain-and-checks). Before the first run and after dependency
changes, restore the solution **and both packaging tools** from `source/`:

```sh
dotnet restore Urd.slnx --locked-mode
dotnet restore tools/portable-archive/PortableArchive.csproj --locked-mode
dotnet restore tools/release-repository/ReleaseRepository.csproj --locked-mode
```

`urd test` runs [scripts/test.sh](../../scripts/test.sh) with installed tools. To run it
directly use `bash scripts/test.sh` from the root. It builds the UI and Release backend
in parallel, stages that UI into the test server and runs the checks above. The combined
`npm run test:browser -- --integration` stage shares one .NET process across UI suites;
each server still has its own port and profile. The runner uses `bin/LocalTests/` and
`obj/LocalTests/` with the existing locked restore. It doesn't replace `source/ui/dist`
or a development server's normal output. Only these local builds
omit the Git revision and disable Source Link to avoid rebuilds after commits.

**`urd test` must finish in under 60 seconds.** Aim for about 45 seconds on repeat runs to
leave room for rebuilds and timing variation. The runner measures elapsed time from startup
through builds, checks, tests and cleanup, not the sum of parallel stages. It lets all jobs
finish and fails at 60 seconds or more, even if every test passed. Check the slowest stage
logs for individual timings. Prefer controlled clocks, cheaper setup and representative cases
for each boundary below. Keep every test group in the full run, without skips.

Warm the backend Chromium cache with a focused loopback run before timing. A green Linux
run does not include Windows-only fixtures, public websites, real accounts, native desktop
acceptance or a candidate release package.

## Test scope and budget

**Tests and helpers must not exceed application source in size.** Count physical lines,
including blanks, of first-party C#, JS/TS, JSX/TSX, CSS and HTML under `source/`. Test
directories, test/spec files, UI mockups and helpers count as tests. Include tracked and unignored new
files; exclude deletions, dependencies, generated output, documentation and project metadata.
Review the budget locally when changing tests. Strengthen an existing case or replace a weak
one before adding a new fixture. Don't move helpers or compress formatting to beat the count.

### Coverage ownership

| Boundary | What belongs here |
| --- | --- |
| Storage | Atomic decisions and receipts, rollback, durable ordering, Unicode paging, indexed plans, upgrades and reopen. Frozen schema-36 DDL with synthetic rows is not a shipped historical profile. |
| Sessions | Exact retries, selection, safe steering, stale Stop, cleanup and shutdown, restored instructions and tool definitions. |
| Execution | Completion evidence, deadline flushes, write failures, parallel/background ownership, Stop and explicit recovery without replay. |
| Providers | Account and private-context scope, refresh uncertainty, cancellation, native output validation and secret-safe errors. Use real SDKs against scripted endpoints. |
| HTTP | Wire fields and status, browser access, disconnected acknowledgements, draining and exclusive profile ownership. Don't replay every Core rule through every route. |
| UI | Fast Node tests for state, transport and geometry. Chromium for focus, layout, input, first Send and transcript interactions. Integration for UI-to-server behavior. |

The suite samples boundaries, not exhaustive combinations of validation, retries, lifecycle
races and failures. Indexed plans and small histories don't qualify huge catalogs, long
transcripts, multi-megabyte messages or sustained resource use. Measure those separately.

### Agent behavior regressions

Check [guidance](../../source/backend/harness/context/guidance/) against the actual tool
offer, including a [restored declaration](../../source/backend/harness/tools/runtime/PreviousToolDeclarations.cs).
A prompt instruction isn't a runtime guarantee. Use scripted clients to force the ordering:

- **Late result:** a tool-free wait, then a background result. Verify one delivery and a
  self-contained final answer: earlier text can fold into **Worked for…**. Repeated status
  checks aren't a substitute for waiting. See [background execution](../../source/tests/Urd.Backend.Tests/execution/BackgroundToolExecutionTests.cs).
- **Agent questions:** distinguish a background call ID from an addressable title. Check
  ambiguous names, a parked parent, a foreground wait cycle and a cancelled question.
  Verify offers and late answers after compaction with both full and pruned catalogs. See
  [scheduling](../../source/tests/Urd.Backend.Tests/execution/AskAgentSchedulingTests.cs) and
  [wait cycles](../../source/tests/Urd.Backend.Tests/execution/AgentWaitCycleTests.cs).
- **Cancellation:** during resume, hold a saved child before restore. Test individual
  cancellation and `cancel_pending_calls` separately. The cancelled branch must settle
  without reopening descendants; its sibling can finish. Check failed saves and whole-tree
  Stop separately. See [paused execution recovery](../../source/tests/Urd.Backend.Tests/execution/PausedExecutionRecoveryTests.cs).
- **Bash previews:** compare successful and failed searches, mixed pipelines and spills on
  both sides of the size limit. Check that grouping retains paths, line numbers, a lone match
  among errors, the exit status and any uncertainty about cleanup. Before changing limits,
  measure task accuracy and follow-up reads, not just initial token savings.
- **Restricted tools:** test paths and instructions with a reduced tool catalog. A spill
  notice may refer to a file the agent cannot read. Check [composition](../../source/tests/Urd.Backend.Tests/tools/ToolCompositionTests.cs)
  as well as [output bounds](../../source/tests/Urd.Backend.Tests/tools/ToolOutputLimitTests.cs).

### Test design

- For [workspace navigation](../../source/ui/src/workspace/useWorkspaceNavigation.ts), check a
  URL fragment change separately from a tab click. Hold a read for B, navigate to C and
  delay C's snapshot by two paints. A past regression rewrote the hash to B before C's
  watch started. Also release B after C is visible and check focus and draft retention.
- Assert outcomes, not helper calls or incidental scheduling. For stored state, use the
  [shared `Stored*` readers](../../source/tests/Urd.Backend.Tests/support/). Construct invalid
  state only in fixture setup. If a `*Tests.cs` must use `.Scalar(`, add `// raw-sql:` and
  a reason on the **line containing the opening parenthesis**, even for a multiline query.
  The hook checks the entire staged file. Examples: schema constraints and fixture-owned tables.
- Own the candidate files in discovery tests. Route scripted replies by request role, not
  arrival order, when a provider handles both main and auxiliary work.
- Use a controlled monotonic clock for deadlines. Wait for an observable condition with a
  bound, not an arbitrary sleep. Release barriers and join cleanup on assertion failure
  before disposing storage. Don't let teardown obscure the original failure.
- For critical guarantees, verify that a small change breaking the behavior fails the test,
  not just compilation. Repeat failures against the same source and build before calling
  them intermittent; report any intervening fixes separately.

## Code shape and review

Follow [AGENTS.md](../../AGENTS.md) and the [build-time quality gate](backend.md#code-quality-gate).
When reviewing a change, trace one operation from its caller through success, refusal,
uncertainty and cleanup. Check that:

- One owner controls each mutable state group and lifetime. Expose consistent snapshots,
  not live collections. Keep identity and revision checks, transactions, cancellation and
  settlement visible. Don't start hidden work in constructors.
- Names say what actually happened. Submission isn't acceptance; saving a reply doesn't
  mean cleanup finished. Use the same words across sessions, execution and storage. Prefer
  `SubmitUserMessage`, `QueuePrompt` and `CreateNextRequest` to abstract `Claim` or `Admit`.
  Name the receiver, then keep the operation short: `store.SessionInputs.SubmitUserMessage`.
  `Create` makes a record, `Start` begins work, `Complete` records the outcome. Use `Try`
  for expected refusal, not a storage failure. Use `Llm` for Urd-owned model request and
  response types, not ambiguous `Chat` or `Output`; keep external SDK names unchanged.
- Give each type a one-line description. Explain non-obvious constraints, not syntax.
  Name units, facts and decision priorities. Put normal loop termination in the header;
  don't hide it inside `while (true)` or `for (;;)`. Show progress or a bounded wait.
  Don't start another async read while one is pending or abandon its cleanup.
- Abstractions represent real variation. Review methods over roughly 60 meaningful lines,
  classes over 500 or constructors with more than five collaborators for mixed duties.
  These are prompts, not gates. Don't hide an atomic decision behind tiny helpers or
  parameter bags.

Before a structural change, show the current call path, the invariant at risk and a
before/after example. Distinguish a reproduced bug from a maintainability concern.
Compare a local fix with changing ownership or leaving the code alone. Get the owner's
design decision first. Keep mechanical moves separate from behavior changes. Compare
identical workloads before and after: visible results, ordering, model inputs, tool effects,
retries and cost. Get an independent review of the first conversion before repeating it.

## Release packages

From the root, `bash scripts/test-release-fixtures.sh` runs source-capture, package,
smoke/publish fixture, archive-layout and editable Git baseline checks. It builds the
packaging tools. For launcher and host bootstrap fixtures, run
`node --test scripts/host-bootstrap.test.cjs scripts/windows-entrypoints.test.mjs`;
run Windows-specific checks on Windows.

To repeat the Linux x64 command tests after `urd test`, use the local test apphost:

```bash
app=source/hosting/server/bin/LocalTests/Release/net10.0
bash scripts/command-setup.test.sh "$app"      # PATH registration, repair and removal
bash scripts/command-lifecycle.test.sh "$app"  # profile selection and exclusive ownership
bash scripts/command-host.test.sh "$app"       # trial, rollback, confirmation and restart
```

The scripts own their homes and profiles. They exercise launchers and host actions,
not `urd start` or `urd stop` commands. The CLI doesn't control the server lifetime.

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
