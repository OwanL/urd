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
| Schema | Fresh creation, reopen, refusal of unsupported versions, current constraints and large payload retention. Migration tests exercise ordered steps and rollback on isolated synthetic data; add a populated, authentic schema 36 upgrade fixture with the first real migration. |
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

## Deliberate reductions

The November 2026 budget pass is **not coverage-equivalent** to the former suite.
It preserves representative risk boundaries rather than every previous scenario:

- Removed repeated CRUD, retry, stop, selection, reopen and read scenarios across
  storage, session and HTTP layers; removed tests of the fake chat client itself.
- Reduced exhaustive per-field/per-error validation, native codec/output shapes,
  provider grants/rotation races, CLI options and HTTP malformed-request matrices.
- Dropped isolated schema 2/3/6 migration fixtures and broad current-schema
  corruption checks. A later pre-release schema reset removed the remaining historical
  upgrades/fixtures; current creation, constraints and version-refusal checks replace them.
- Removed several combined-failure, timer/cancellation-origin, lifecycle and
  exact-buffer-partition variations. Distinct representative rollback, cleanup,
  concurrency and uncertainty tests remain, not exhaustive combinations.

The budget changes removed test coverage, not application behavior or validation.
The later pre-release reset deliberately drops old database compatibility. Old test counts in development guides describe historical
checkpoints; they are not evidence that every old scenario remains in the current
suite. New regressions should replace a weak scenario or extend an existing
behavioral owner where possible, while respecting the hard budget.

## Aggressive suite reduction

A later owner-approved reduction removed substantial additional coverage, not just
redundant tests. This includes HTTP failure and validation cases, provider cancellation
and refresh races, tool and image edge cases, opt-in live-web scenarios, and browser
client malformed-response and settings races. Representative paths remain, including
a host-crash child-cleanup test; the suite is not exhaustive at these boundaries.

## Routine test runtime

The routine suite no longer seeds a 100,000-entry transcript solely to report lookup
latency: it had no latency assertion, while smaller tests cover history and position
behavior and indexed query plans. This removes routine evidence at that scale. The
instruction-catalog integration fixture uses a small catalog while retaining normal
selection and scripted overflow paths; it is not a large-catalog stress test.

### Browser and agent communication cuts

The remaining Chromium tool tests keep an actionable wide spill, output budgeting,
and a post-commit navigation timeout. They no longer exercise a deep actionable spill,
the exact cut notice, or a held-response timeout before commit. Pre-commit cancellation
remains covered. The viewer stream test keeps click-triggered dialog reopening, without
repeating it for keys or waiting past the production deadline.

The agent communication integration checks the foreground child report in the same fixture
that verifies only the primary is offered `ask_user`. The primary's `ask_user` round trip keeps
the custom CRLF/Unicode answer; it no longer repeats the flow with a preset answer.

## Separate Chromium checks

The November 2026 removal applied to the general workspace and renderer Playwright
suites. The later browser viewer has its own input and layout tests. Run
`npm run test:browser` from `source/ui/` to exercise those tests; `npm test` does not
launch Chromium. The backend browser-tool loopbacks have a separate filter. See
[backend development](backend-development.md#prerequisite-and-commands).
The old general workspace/renderer DOM coverage is not restored.

For the packaged Linux x64 tool path, use an extracted release, a **disposable managed
Chromium cache provisioned by that release**, and an isolated offline host with a working
Chromium sandbox. As an ordinary user, run:

```bash
URD_BROWSER_ACCEPTANCE=1 URD_BROWSER_CACHE_SOURCE=/absolute/trial/cache \
  node scripts/packaged-browser-acceptance.mjs /absolute/extracted/release
```

The script copies the cache, creates a fresh profile and uses a loopback provider. It requires
an actual `browser` navigation and click, `web_read` refusal of a private URL, and exit of the
observed Chromium processes. This is a warm-cache check, not evidence of first-use download
or a successful public-page read. `--self-test` exercises the fixture only.

## Verification

Use the pinned toolchains and commands in [backend development](backend-development.md#prerequisite-and-commands)
and [browser development](browser-development.md#toolchain-and-checks): Release
backend tests, UI static checks/unit tests, and the offline SDK integration test.
Run the separate Chromium checks when touching the browser tool or viewer.
The size budget is a maintenance constraint, not a substitute for these checks or for
reviewing whether assertions would catch a real regression. Test fixtures must
use owned temporary data and fake providers, never the user's live profile.

The budget pass verified fewer than 7,600 test/helper lines, below
both the original 8,199-line ceiling and the concurrently expanded application's
10,868 lines. Release backend tests (90), UI tests (112), static checks and the
offline integration flow passed. Isolated mutants weakening peer admission,
provider scope isolation and buffered text preservation failed their behavioral
tests; restored controls passed.
