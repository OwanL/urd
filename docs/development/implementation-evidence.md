# Implementation evidence

See the [plan](implementation-plan.md) for acceptance criteria and the [audit](architecture-audit.md) for decisions. The application baseline is `00e9eea2`. The full local Linux x64 suite passed at the planning commit `ae7d9efc`. Tests use owned fixtures, not live accounts or profiles. Changes interleave: compare each revision to its parent. Deltas are net [source lines](testing.md), including test helpers.

Full Linux x64 verification passed at `c65df37c` (B), `d5566c71` (A including the expiry fix), `4f7c50c2` (both audit follow-ups, C through scheduled dispatch, the send-marker and fallback-title fixes, E2 characterization tests), `05d438a5` (C through Continue and D1) and `5bf4e98e` (C3). The suite also passed at `5d10379e` (D2 tests only) and `3e0b322a` (recovery fixture and D3). Both D4 steps (`a1c9d083` and `0677210b`) passed the full suite with the cold-resume checks. E1 read (`9a73621e`) and D5 (`de786d4b`) also passed separately. At D5, application / test lines were 111,906 / 96,623, including concurrent browser work through `ae6f5565`.

## A. Protect saved work

| Item | Before and after | App / tests |
| --- | --- | ---: |
| A1 `b61c41ca` | A bad draft reset the workspace. Chromium reload now identifies the affected chat and restores its snapshot without losing the other draft. Separate tests cover newer images, selection, pending journals and edits before cleanup retry. | +52 / +82 |
| A2 `d079b022` | Injected argument and JSON failures after Send and queue commits changed from 400 to 500. All four receipts survived. Known invalid input still returns 400. Separate reload tests cover first Send, existing chats and queued prompts without automatic replay. | +18 / +157 |
| A3 `b3eac517` | Four producers now share `SpillFile` creation and publication, not buffering or cancellation. Bash under Linux `umask 000`: 0666 → 0600, identical raw bytes. Collision, cancellation, reported partial output and failed final close checked. | +38 / +89 |
| A4 `9d62276c` | After a vault timeout, late success needed refocus. A visible provider view now refreshes choices once without another vault call. Synthetic vault and Chromium checks include hiding, disposal, failure and manual Retry. | +15 / +125 |
| A4 audit `d5566c71` | During initialization, repeated 503s or a stalled focus read left setup checking indefinitely. Both now restore Retry and credential-free setup at expiry. A new focus read begun after expiry still has no timeout. | +1 / +53 |
| A5 `1dd94c28` | Lost or malformed MCP acknowledgements looked like refusals. Connect and Reconnect now report uncertainty, clear the credential and refresh once without resending. Mocked requests cover confirmed refusals, failed refresh and disposal. | +20 / +91 |

The independent audit caught the A4 regression. Keep refusal decisions at the relevant route, not in generic HTTP handling. For Bash, tests distinguish readable reported bytes from failure during owner disposal; they do not force a first-close error in `BashOutput.Finish`. No production fault-injection hook was added. Windows ACLs, macOS and native vault behaviour still need platform verification.

## B. Cut repeated work

| Item | Before and after | App / tests |
| --- | --- | ---: |
| B1 `27dc1dad` | `updateTitle` displays immediately and batches only cache writes on a 50 ms timer. Cold Chromium registration at 8 / 128 chats: full saves 9→2 / 129→2, draft reads 72→16 / 16,512→256. At 128 chats, 4,858,878→75,362 UTF-8 bytes written. Warm unchanged titles wrote nothing; typing saved one draft. Frame delays were mixed. A crash can leave an older cached title until reconnect. | +40 / +22 |
| B1 audit `094212c2` | A held queue POST in Chromium proves the saved title and journal match the visible title and exact submission at dispatch and after 500 ms. Omitting the generated title from the saved state failed the dispatch assertion. This checks contents, not duplicate writes. | 0 / +41 |
| B2 `7942aeb3` | Materialise eligible requests once per query. SQLite 3.53.3: ordered rows matched in 800 pairs across 1, 16 and 256 requests, including compaction boundaries. Median warm writer time fell 17–20%; managed allocation rose 40 bytes per claim. Fresh-open wall times were mixed. Native temporary space was not measured. | 0 / 0 |
| B3 `c65df37c` | Named request options replace positional flags. `TranscriptCoverage` matched 772 sizing cases. Staging stays with the viewport that cancels it. Checked supersession in the coordinator; Chromium verified reversed scrolling and drag selection across arrivals after mouse-up, not mid-drag promotion. | +43 / +41 |

The independent audit found no production regression. Pin the complete claim workload to an exact source revision before C3. Do not infer smoother rendering or lower total memory use from these measurements.

## C. Move durable decisions

| Item | Before and after | App / tests |
| --- | --- | ---: |
| C1 `4411dbce` | Send calls `store.SessionInputs.SubmitUserMessage` instead of composing the transaction. On both paths, forced rollback preserved the pause and pending input; retry after reopen started once. Publication failure after driver registration retained the committed receipt without another start. | +25 / +41 |
| C2 queue `bb1c59b1` | `PromptQueueStorage.Enqueue` already owned the write. Removed a duplicate hold lookup, not the post-commit refresh. Concurrent retries published twice with one receipt, advanced the queue version once and retained the hold. | −1 / +55 |
| C2 dispatch `6e4168ad` | Scheduled dispatch delegates the transaction to `SessionInputStorage.DispatchPrompts`. Aborting pause deletion rolled back promotion and generation without releasing the waiter or calling the model. Reopen restored the same run with both inputs in order. | +9 / +45 |
| C2 Continue `c624f032` | `SessionInputStorage.Continue` decides replay and pause release. Aborting pause deletion rolled back the receipt without waking the waiter. Concurrent Resume retries retained one intent. Restart during cleanup revoked the intent but preserved the receipt and queue. | +14 / +31 |
| Before C3 `cd8d3456` | Stop during delegation eligibility: user rows placed in model history 1→0, model calls 0→0. Reopen retained the pending submission; ending the pause reported it as not sent. No automatic resend. The disposable probe blocked eligibility using private state. The committed test fails the lookup instead. | +2 / +27 |
| C3 `5bf4e98e` | The driver now asks the session for the next request instead of coordinating steering and calling `QuestionDelivery`. `SessionInputs` collects eligible inputs. Idle question start remains atomic. A failed active claim withdrew the question presentation in a disposable probe. | +3 / +4 |

A separate Continue probe threw during publication after registering the driver. Before and after C2, retry returned the exact committed receipt, the registered run required recovery and the Continue client received no calls. This did not simulate a crash between commit and registration.

Compared with `05d438a5`, the B2 storage workload retained the same ordered history checks, one writer entry per claim and identical median managed allocations. Across five histories, warm median writer time changed by −5.5% to +0.4%. Fresh-copy timings varied widely: query CPU for one prior request rose from 1.85 to 3.50 ms while writer wall time fell from 91 to 62 ms. These separate runs do not establish a speed change. They exclude writer lock acquisition, session coordination and request preparation.

The independent C audit found no regression. Snooze expiry while waiting for the writer was checked by inspection, not forced in a test. One pre-existing risk remains for lifecycle review: if internal publication throws after registering an idle question run, the driver could wait indefinitely for its start signal. No ordinary production trigger was established.

## D. Share the turn, not the lifetime

| Item | Before and after | App / tests |
| --- | --- | ---: |
| Before D1 `4f7c50c2` | A fallback-title save failure left a held main request running. Rejecting either generated or fallback title publication in SQLite now cancels held work, preserves the error and does not retry. Generation errors alone still allow fallback. | 0 / +46 |
| D1 `05d438a5` | Each session selects its own title input. Title and tool notifications now check the live recorder, not just the run ID. A retained recorder could previously write to a resumed run with the same ID and revision. Tests now reject stale writes, wake-ups and fatal notifications. A held title allowed one late tool result without an extra request. | 0 / +121 |
| D2 checks `5d10379e` | Rejected main and title response saves left the observed tool call unclaimed, cancelled the other request and required recovery. A tool-free replacement could not reuse an earlier offer. After compaction, the tool received the effective context stamp. No production change. | 0 / +91 |
| Recovery test `871245ca` | The cancel tool acknowledges a request, not delivery. The existing internal fixture hook now passes the invocation token so the test can wait for cancellation before allowing restore. No change to cancellation behaviour. | 0 / +2 |
| D3 `3e0b322a` | `SessionExecution` asks `SessionContextManager` to reuse or restore a snapshot before preparing one. Boundary checks, pruning and compaction planning move together. A same-boundary hit needs neither a snapshot read nor an async preparation task. | +33 / 0 |
| D3 reopen checks `8fe63759` | Interrupt during skill selection or after context activation, close the store, then resume the same execution. Only the main request may run after reopening. Check one copy of the prompt, retained skills and, when saved, the original message roles and text. | 0 / +78 |
| D4a `a1c9d083` | `SessionToolExecution` creates each invocation context from shared session services and rejoins through the session. The recorder no longer needs a subagent runner. It still guards the cancellation write if individual cancellation wins before child startup. | +3 / 0 |
| D4b `0677210b` | `SessionExecutionController` now registers and retains one `SessionExecution` instead of wrapping it in a driver. The execution handles its own cancellation, wake, joins and settlement. The controller still coordinates Stop across the tree. Activity callers no longer need a forwarding method on a second object. | −28 / 0 |
| D5 `de786d4b` | The context builder joins live selectors without creating pruning results for inherited or fallback choices. It reuses capability and instruction sets. Fresh tool selections still match exact offered names. Only the pruner needs the task brief. | −8 / 0 |

The D1 tests deliberately retained an old recorder. They do not show that work escaped a normal join. Reverting the notification guard to ID-only failed both checks in six runs. The wake check depends on lock-queue ordering, which is not guaranteed. The D1 comparison against `4f7c50c2` preserved inputs and effects for first Send, follow-up, continuation after compaction and cold resume. Model calls stayed at 3/1/2/1 and storage transactions at 38/10/26/18. Median managed allocation changed by less than 1% in each case. Repeating on `5bf4e98e` before D2 gave the same inputs, effects and counts. Median managed allocations were 617,672 / 322,432 / 527,072 / 340,480 bytes.

D2 experiments against `05d438a5` rejected two approaches. A common turn added 75 production lines and required both callers to supply role-specific state. A narrower save helper added 41 lines but still relied on callers to decide success and pair the winning response with its offers and stamp. Neither changed the observed calls or transactions or demonstrated a reliable allocation benefit. Reassessment after D4a found the same constraint: the response runner closes a stream before the caller decides whether to replace the response or retry after compaction. Sharing a helper there would not enforce acceptance of the winning attempt. The two loops remain separate.

The first D3 verification failed on the number of child registrations during recovery. Five isolated reruns passed. On both `5d10379e` and the original D3 candidate, a disposable probe delayed cancellation delivery until the nested child registered. Both showed three registrations instead of two. Delivering cancellation before reopening the gate gave two. Neither ordering sent a provider request in the probe; the failed suite did not reach that assertion. With the corrected fixture on both versions, holding back delivery until the test observed an uncancelled invocation preserved two registrations and zero sends.

Three runs of `871245ca` alone failed different checks outside the patch: a console error on a second evaluation, a timeout waiting for tab focus after closing a chat and two timeouts waiting for the first onboarding response. The first two checks each passed five isolated reruns. All Chromium checks passed separately on the third build. The combined D3 tree passed in one run without browser or UI changes.

The D3 comparison against `5d10379e` retained the same inputs, effects, model calls and transaction counts across the four D1 scenarios. Median managed allocations changed by less than 2% in each. A separate reopen probe interrupted the run before or after snapshot activation. Resume kept the original prompt and reused the saved selection when present. Neither case repeated title generation or pruning. These comparisons preceded the fixture correction.

In a disposable build, re-enabling the pruner on recovery broke the case without a saved context. The saved-context case still passed.

Both D4 steps, compared in sequence from `f9df9219`, preserved the D1 scenarios' model inputs, effects, calls and transaction counts. Median managed allocations differed by less than 3% per step; no speedup claimed. Focused checks covered publication failure, held Stop callbacks, saved-tree cancellation, rejoining children, same-ID replacement and shutdown. This did not establish a production trigger for the idle-question risk noted in C.

Two provider replay cases timed out on the unchanged baseline during heavy disk I/O. All three cases of that method passed separately on the same build. With small temporary test databases on the system drive and unchanged deadlines, the focused suite passed on the baseline and both D4 steps.

D5 against the `0677210b` tree (`4c5c1566`) preserved the four probe scenarios' model inputs, side effects, calls and transaction counts. Median managed allocations changed by less than 1%. The final comparison against `ae6f5565` again matched across nine samples per workload. Median allocations fell 3.7% on first Send and changed by less than 1% elsewhere; no speedup claim. The cold probe has a saved snapshot; separate tests cover a missing snapshot, inherited selections, protected resources and selector failure. No pruning policy change.

**Combined D review.** The execution now owns its lifetime; turn ordering is still separate. Revisit sharing only if it replaces ordering in both callers, including rejection before tool dispatch. The main and title save tests force a transaction failure, not every possible refusal or recovery. An invalid inherited instruction path could still throw after skill selection starts but before the join. No normal producer of such a path was found. The refactor preserves failure order. D-only net change, excluding interleaved work: 0 application / +338 test lines.

## E. Simplify extension points

| Item | Before and after | App / tests |
| --- | --- | ---: |
| E1 read `9a73621e` | Replaced three adapter classes with typed fields shared by the schema and parser. `read`, `Read` and `read_file` keep their saved declarations, permissions, validation differences and paging conventions. A bound read stays bound when the family changes. | +32 / +13 |
| E2 baseline `88c1c653` | Added tests for Copilot protocol drift, stale catalogue removal and distinct endpoints sharing one model alias. No production change. Scripted client baseline only, not a comparison with the proposed model entry point. | 0 / +74 |

A build from `60a08613` saved all three read declarations. The new build reopened that database, matched each name, description and raw schema, and restored all nine source and target family combinations. Other checks covered removed and unoffered tools, page hints, cancellation and queue order. The tool still belongs to the catalogue; the per-call tool design is not implemented. No alias wording change. The trade is one definition for the read family instead of translating and then reparsing every alias call. Do not repeat the pattern across the catalogue without reviewing the real caller.

In a paired comparison on the D4 preview with 16 small warm files, each alias batch allocated about 9 KiB less out of roughly 2.7 MiB. Generic reads queued behind held writes took 23% and 1% longer in two comparisons. A separate same-process comparison of 200 paired held batches at `a0bac3d0` found no clear change in total time. The discrepancy remains unexplained. No throughput or parity claim.

E3 baseline at `c624f032`: a scripted provider wrote oversized-response metadata to the local log but separate session recovery checks found no structured retraction or replacement outcome. A malformed provider response and a tool argument rejection did not have distinct structured reasons. An attached trace listener received raw exception text on queued dispatch failure. These are separate probes, not an end-to-end test. The [approved diagnostics pilot](error-handling-plan.md#approved-local-diagnostics-pilot) still needs a normal-path cost comparison.

## F. CLI feasibility

F1 remains an experiment. A combined Linux x64 fixture at `f9df9219` used a synthetic selector (A), an isolated server build (B) and an archived checkout (C). A located B for the selected profile in standalone and supervised modes. The captured open target matched the launcher’s ready address. While B ran, A separately routed test and build requests to C’s wrappers with stubbed steps. No installed command, browser launch or live profile.

The selector checked kernel credentials, the selected directory and the responder’s exclusive profile lock. A same-user impostor repeating the right origin without owning the lock failed. A Linux abstract socket worked with profile paths over 190 bytes. After a controlled standalone crash, A rejected an interrupted lookup and found the replacement without deleting a socket file. These checks establish neither TCP ownership nor availability: readiness preceded binding, and an occupied name allowed startup but prevented discovery. The fixture shared a test namespace. Native Windows and macOS discovery remain unverified.

The [stopped-build guarantee](architecture-audit.md#launchers-cli-and-packaging--decided-direction) is separate. Changing a DLL in an in-memory fixture left the manifest, apphost and build ID unchanged. Even matching contents cannot identify the last successful launch if a later launch left no record. The host can set its initial build ID before readiness. Neither that ID nor failed discovery grants permission to launch.

**F2 source review (`ae6f5565`).** A package marker could distinguish a fresh archive from a local build, not a normal launch from a test. The [smoke script](../../scripts/smoke-release.mjs) bypasses `Start.exe` on Windows and supplies `--data-root` on Unix. But a [desktop qualification run](../releases/guide.md#release-qualification-gates) can use the same defaults as a real first launch. `--no-open` is also used by VS Code.

Unix passes the resolved profile to the server, not whether the caller supplied it. On Windows a legacy `custom/app` can override the packaged runtime; reusing the launcher pipe skips server creation. Agent shells use the environment captured before readiness, so changing PATH later would miss the first shell. Bring these cases to Urd CLI Design before choosing registration rules. No package, shell or launcher changes tested.
