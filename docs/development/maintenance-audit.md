# Urd maintenance audit

Static review of `3f83415d` (15 December 2026). **In progress.** This is a working document, not a change list. Only this file is being edited. Concurrent work outside that revision is not under review.

## How to read the findings

- Keep supported behaviour and test coverage. Prefer deleting an unnecessary concept or making an invariant explicit over shaving lines. No points for terser syntax or moving complexity into a framework.
- Estimates are **net physical lines saved**, after replacements and caller changes. Positive numbers mean fewer lines. These are planning estimates, not measured diffs. Count overlapping proposals once, separate production from tests and tooling, and require a net reduction overall.
- Dead code needs evidence across callers and indirect entry points. A bug needs a real trigger, a trace through the relevant guards, a wrong observable result and evidence of what should happen instead. Verification suggestions are for later; no builds, tests or live profiles are part of this pass.
- Scope: authored application, tests, tools, scripts and examples. Exclude generated output, dependencies and vendored assets. Paths are relative to the repository or the section's stated root.

## Findings

### XR1 · Bind simple preference updates once on each side · 48–65 LOC saved

`source/hosting/server/PreferencesRoutes.cs:20–27,57–127` repeats POST registration, abortable JSON read, null check, manager call and `Read()` for six straightforward setters (compaction, choice, bucket, depth, providers, protected items). Replace those handlers with a local `MapUpdate<T>(path, Action<T>)` capturing the group and manager. Keep typed request records, filters and fallback-aware `Read()` (`source/backend/harness/preferences/PreferenceManager.cs:15`); leave special guards, warming and source operations explicit. In `source/ui/preferences/PreferencesClient.ts:140–229` use a private `post(path, body): Promise<Preferences>` behind existing methods, preserving hidden-model projection. Roughly 36–43 server lines plus 12–22 client lines net. Check missing/null fields, strict numbers and response defaults.

### XR2 · Stop threading working directories through transcript route callbacks · neutral

`source/hosting/server/SessionTranscriptRoutes.cs:38–44` deconstructs `GetTranscriptAsync` solely to forward both values; every callback discards the directory (lines 21, 54, 67, 86, plus adjacent `SessionPrepassRoutes.cs:29` and `SessionUserImageRoutes.cs:17`). Change the delegate to `Func<SessionTranscript, Task<IResult>>`, pass only the result’s `Transcript`, and take one argument everywhere. Keep `source/backend/harness/sessions/SessionManager.Transcript.cs:7` returning both: `source/tests/Urd.Backend.Tests/sessions/agents/SubagentRunTests.cs:82,118` explicitly verifies directory resolution for live and retained children. This narrows the HTTP adapter without weakening that contract. Check all six routes including retained-child reads.

### XR3 · Retire the parallel tool-draft SSE event · compatibility check, not counted

`source/ui/workspace/useSessionEvents.ts:90` constructs the only production `SessionEvents` without a `toolDraft` handler. Only tests consume that event. Drafts actually arrive through `source/hosting/server/transcript-sync/TranscriptSyncPublisher.cs:315` → `source/ui/sessions/transcript/TranscriptSync.ts:702`. Confirm no external stream contract, then remove `source/ui/sessions/SessionEvents.ts:62,415–428,668–681` callback, dispatch and validator (retain `ToolDraft`), early-return on watched drafts in `source/hosting/server/SessionEventPage.cs:226` rather than falling through to change, and drop adjacent `SessionEventQueue.cs` draft quota/counters. Keep backend draft notifications for transcript synchronization. Estimate excludes tests: transfer standalone parser, queue and replay cases to frame validation, concurrent drafts, reconnect and terminal removal coverage.

### MA1 · Put four viewer glyphs in the shared icon set · 40–44 LOC saved

Under `source/ui`, `chat/browser/BrowserIcon.tsx:11` duplicates the SVG renderer in `controls/Icon.tsx:88` down to its accessibility attributes. `BrowserIconButton.tsx:14` wraps `IconButton` and is its only `glyph` caller. Add the four names and paths to `Icon`, use `IconButton` directly at `BrowserWindow.tsx:135` and `SavedLogin.tsx:118`, and drop the `glyph` alternative in `controls/IconButton.tsx:16`. Two files (~52 lines) disappear for eight added entries. Keep labels, button classes, tooltips and the restore/maximize switch. Check the viewer controls in both window states.

### MA2 · Delete selectors for the former transcript row wrappers · 55–62 LOC saved

Under `source/ui/chat`, `transcript/BlockContent.tsx:96,219` renders `.transcript-block-content`; neither current wrappers nor dynamically assigned classes create `.transcript-entry`, `.transcript-tool-entry`, `.agent-exchange-entry` or `.transcript-work-content`. Remove the orphan rules in `message-editing/message-editing.css:29`, `transcript/work-disclosure.css:41–54` and `transcript/tool-calls/{agent-exchange.css:5–22,tool-row.css:347–353,subagent-row.css:1–9}`. `SubagentRow.tsx:266,334` uses a title and preview, not `.subagent-preview-toggle`; trim just that selector at lines 120, 125, 136 and its disabled rule at 295. Keep shared focus rules and dynamically generated draft styles. Check folded work, adjacent exchanges and keyboard focus.

### MA3 · Enforce the documented raw SQL rule beyond literal strings · bug

`docs/development/backend.md:209–211` requires a same-line justification for raw `Scalar(...)` in tests. Staging `source/tests/Urd.Backend.Tests/hosting/ToolCallDisplayRoutesTests.cs:126` with the hook enabled reaches `.githooks/pre-commit:13`, but its grep requires a double quote immediately after `(`. That real interpolated call passes without justification, as do multiline calls such as `execution/ToolExecutionTests.cs:538`. The subsequent secret scan does not validate SQL evidence. Match the call opening independent of argument syntax. First reconcile existing calls with shared readers or justified exceptions, including comments currently on closing lines, so unrelated future edits aren’t blocked. Check staged literal, interpolated, variable and multiline forms, with and without comments.

### PR1 · Extract OpenAI request markers once · 20–25 LOC saved

`source/backend/harness/providers/openai/OpenAIInferenceClient.cs:34–35,246–283` has four near-identical ten-line extractors. Replace them with a private `object? TakeOption(ref ChatOptions options, string key)` that returns the removed value. Preserve the no-clone absent path, copy before removal and remove even a wrongly typed value. Use `as Guid?` for session ID and `as` the relevant reference type for the other three. Avoid a class-constrained generic: `Guid` is a value type. Leave Anthropic’s non-removing read alone. Allow 14–19 lines for the replacement and casts. Check absent, malformed and shared options.

### PR2 · Remove the disconnected socket opener and its private wrapper · 40–41 LOC saved

Under `source/backend/harness/providers`, `ProviderManager.cs:36–44` deliberately uses HTTPS; `ee6cc3a8` removed the production method-group binding. No baseline caller or test uses `openai/ChatGptSocketRun.cs:30–45` (`ConnectAsync`). Its only `OwnedSocket` construction is at 39, so the private forwarding class at 184–207 also goes. Keep `OpenTurnAsync`, injected sockets, continuation, recovery and tests: `openai/OpenAIInferenceClient.cs:114` still exercises the adapter when supplied a connector. Check HTTPS inference and the scripted socket suite; this is not a proposal to retire a transport contract.

### MA4 · Remove the old tool-label dictionary on both sides · 30–31 LOC saved

`source/backend/transcript-projection/TranscriptWindowBuilder.cs:100,147` puts labels directly on rows; `source/ui/chat/transcript/BlockContent.tsx:242–263` reads `row.toolLabel` or a draft. Only two unit tests use the previous request/call dictionary: `source/tests/Urd.Backend.Tests/tool-call-display/ToolCallLabelsTests.cs:295–312` and `source/ui/tests/chat/transcript/tool-calls/ToolRowPresentation.test.ts:101`. Drop `source/backend/tool-call-display/ToolCallLabelSet.cs` and `source/ui/chat/transcript/tool-calls/ToolRowPresentation.ts:38–47`. Retarget those tests to projected start/return labels and resolved file paths (extend `TranscriptProjectionTests.cs:239`) and fallback for a missing row label. Budget replacement assertions against the old tests; count production only. No wire change.

### MA5 · Drop unused scroll and blob helpers · 22–24 LOC saved

Under `source/ui`, neither `chat/TranscriptWarmth.ts:59` (`adjustTranscriptWarmthScroll`) nor `http/Requests.ts:20` (`requestBlob`) has any importer, direct call or string-key reference in the tracked tree. The former is the sole caller of the private viewport class’s `adjustScroll` at 114; keep `refreshTranscriptWarmth` and normal scroll tracking. The latter is the only caller overriding `request`’s Accept header: keep `application/json` directly for both remaining callers. `chat/transcript/TranscriptImageLoading.ts:237` independently handles the image read, retry and type checks. Check scrolling, media and JSON/204 requests.

### MA6 · Remove unused test fixtures and an orphan mockup helper · 27–30 test LOC and 52 mockup LOC saved

Under `source/ui/tests`, `sessions/SessionClientFixtures.ts:104–116` exports unused `promptRef` and `positionSummary`. `browser/TranscriptFrames.ts:187` exports `assertStableAnchor` but no test invokes it. Remove those declarations and any now-unused type imports; keep `assertStableRows`, frame recording and marker readers. Separately, `mockups/session-fold/main.tsx` mounts `mountFoldPreview` without ever importing `holdWorkPosition.ts`. Its 52-line observer helper has no tracked consumer or registration side effect. Delete just that file. Browser discovery loads `*.browser.ts`, not arbitrary helpers (`support/BrowserTests.ts:14`). Check type resolution and the fold demo. No executed assertions removed.

### CH1 · Reuse transcript warmth tracking for managed images · 60–70 LOC saved

`source/ui/chat/transcript/TranscriptImageLoading.ts:340-432` and `source/ui/chat/TranscriptWarmth.ts:32-163` — `TranscriptImage.tsx:188` (managed and user images) duplicates the per-scrollport Intersection/Resize observers, passive scroll listener, RAF coalescing, 448px retention envelope, 144/320px directional leads and distance measurement already centralized by `TranscriptWarmth`; `StoredUserImage` uses that tracker already. Reuse the geometry implementation behind `observeTranscriptWarmth` with a separate image instance per root to preserve independent initial scroll direction and reset on last detach, mapping outside/retained/warm/visible to outside/retained/near/visible, then remove `ImageWindow` and its now-unused geometry import. Keep `ImageQueue`’s manual-request and decode-budget policy distinct. Estimated 60–70 net physical LOC saved after the adapter; verify priority transitions, observer cleanup and root identity for managed images.

### PK1 · Relative XDG data paths break Linux default startup · standards mismatch

With an absolute `HOME`, `XDG_DATA_HOME=relative` and no explicit root, `Start.sh:52–55,92` passes a relative profile. `source/hosting/server/ServerOptions.cs:15–16` rejects it and `Program.cs:33–39` exits 2. `Host.sh:12,49` exits at its own guard; `cli/ProfileCommand.cs:8–18,59–60` gets null and prints usage. The [XDG Base Directory specification, §3](https://specifications.freedesktop.org/basedir-spec/latest/) says to ignore relative environment paths. Apply the existing unset-variable fallback consistently to all three defaults; still reject an explicit relative `--data-root`. Check unset, absolute, relative and isolated cases on disposable profiles. This changes profile selection; review separately, not as a cleanup.

### MA7 · Retire a snapshot record and an exception helper with no consumers · 10–11 LOC saved

Under `source/backend/harness`, `sessions/transcript/Messages.cs:12–17` declares `MessagePreview` but `sessions/state/SessionState.cs:21` has a first-user string and pending inputs, not a `MessagePreview`. No baseline construction, reference, serializer registration or lookup uses the record. Remove it and its execution import, not the cursor/page used by `SessionTranscriptRoutes.cs:85`. Separately, `providers/ProviderOperationException.cs:224` has an uncalled `IsContextWindowExceeded(ClientResultException)` wrapper. `FromProviderError` already reads details once and checks `IsContextWindowExceededCode` at 61. Keep that predicate (also used at 134 and 159) private to its type. Check snapshot/content contracts and overflow classification. This assumes Urd’s application boundary, not external consumers of the assembly.

### FT1 · Remove the unused alternate Chromium global setup · external runner check, not counted

`source/ui/tests/support/BrowserSuite.ts:6-20`, `tests/support/ChromiumFixture.ts:6-7`, and `tests/support/ViteBrowserFixture.ts:15-23` — tracked-reference search finds no import, CLI setup option, package script, or documentation invoking `globalSetup`/`globalTeardown`; only this file publishes the two `URD_UI_TEST_*` values. The declared `test:browser` runs `BrowserTests.ts`, which imports `ViteBrowserFixture` and owns its lazy local server/browser hooks directly. Remove the unused setup and its environment-variable branches, unless an out-of-tree runner is intentionally supported (then document and wire that entrypoint). Current declared browser coverage remains unchanged; confirm no external runner before deleting.

### FT2 · Reuse the command client contract in tests · 34–37 test LOC saved

`source/ui/tests/workspace/WorkspaceCommandsFixture.ts:118–140,189–208` repeats the same 17-member `Pick<SessionClient, …>` for `commands` and `emptyClient`. `source/ui/workspace/WorkspaceCommands.ts:104–122,150` already names exactly those 15 methods plus the two from `PromptQueueClient`. Export that existing `WorkspaceCommandClient` type and import it in the fixture instead of declaring a third list. Keep `SessionClient` for individual method signatures and retain the throwing defaults that catch unexpected calls. Check the fixture against the real constructor after replacing both lists; no runtime change.

### FT3 · Reuse the existing deferred test helper · 20–25 LOC saved

`source/ui/tests/support/Deferred.ts:1-7` already provides the shared resolver-only primitive, while `tests/mcp/McpSettingsFixtures.ts:19-31`, `tests/providers/settings/ProviderSettingsFixtures.ts:36-48`, and `tests/workspace/WorkspaceCommandsFixture.ts:242-250` each reimplement deferred promises with rejection; MCP and provider fixtures also duplicate the same one-turn `setImmediate` flush. Extend the support helper to expose `reject` and a one-turn flush, then import those helpers from the fixtures. Keep `SessionEventFixtures.flush()`'s intentional eight-turn SSE drain separate. Test-only refactor, with scenarios and assertions unchanged; net savings should be about 20–25 LOC including the added shared helper.

### SE1 · Require the execution timer for tool tracking · 6–8 LOC saved

`source/backend/harness/execution/SessionToolExecution.cs:21-28,45,152-159,199-203` and `source/backend/harness/execution/SessionExecution.cs:56-59` — the nullable timer and `runningBackgroundTools` fallback duplicate the timer’s own background-call map. The sole tracked construction creates `WorkingTime` unconditionally and passes it, so require the timer and use its `HasBackgroundTools`, `StartBackground` and `FinishBackground` directly. Keep `PendingToolCalls`: it owns cancellation and joins, unlike timing. The estimate removes the fallback field and conditional branches without replacement code. Before implementation, recheck tests or reflective construction beyond tracked callers.

### TL1 · Inline the one-use invocation base · 8–10 LOC saved

`source/backend/harness/tools/runtime/AgentToolCall.cs:3-10`, `tools/ReadCall.cs:5-6,10-28`, `tools/ReadTool.cs:34-35` — baseline references show `ToolRuntime` and `AgentTool<TArguments>` serve only `ReadCall`. `ReadTool.CreateCall` already parses arguments and allocates a fresh invocation. Pass parsed `ReadInput`, `ToolContext`, and cancellation directly to `ReadCall`; remove the generic base/runtime record, but keep the per-call object and shared mutation queue so concurrent reads retain isolated context and read-after-mutation ordering. Keep a read-only context property for the existing `ReadToolCallTests.ConcurrentReadsShareMutationOrderButNotCallState` and update its three `.Runtime.Context` accesses.

### WS1 · Reuse the existing validation and error helpers · 4–5 LOC saved

`source/ui/workspace/WorkspacePersistence.ts:1,188–190` defines `isRecord` with the same non-null, non-array object check as `chat/ChatState.ts:341–343`; it already imports `isUserImage` from that module, so reuse the guard and remove the local copy. `source/ui/sessions/SessionEvents.ts:708–710` likewise duplicates `http/ErrorMessages.ts:5–8`; its three call sites (212, 557, 655) use the same one-argument formatting. Keep draft-field/version validation and event error handling intact. Net estimate includes the new `SessionEvents` import. Later, grep for remaining duplicate definitions and confirm non-Error fallbacks match.

### WS2 · Centralize command-state record updates · 6–10 LOC saved

`source/ui/workspace/WorkspaceCommands.ts:1171–1215` repeats copying a readonly record, setting/deleting one key, then publishing across six typed setters; `clearQueueStart` (1153–1157) repeats deletion for `startInterrupts`. Add a small `withRecordValue(record, key, value)` helper where `null` deletes, retain the named setters as typed wrappers, and allow `setStartInterrupt` to accept null and route that direct clear through `setStartInterrupt(id, null)`. Preserve the field-specific API and `checking: false`-means-absent behavior; do not replace these with a broader state framework. Net estimate accounts for the helper and wrappers. Later, check set/clear paths and confirm flags are removed, not stored as `false`.

### UI2 · Reuse the shared request-error formatter in preferences · 2 LOC saved

`source/ui/preferences/usePreferences.ts:313–318` duplicates the `RequestError` body extraction and HTTP fallback already implemented by `requestErrorDescription` in `source/ui/http/ErrorMessages.ts:11–18` (also used in `build-management/useBuilds.ts:322` and `mcp/McpSettingsController.ts:186`). Keep the preference-specific fallback for non-`RequestError` causes, but delegate HTTP formatting to the shared helper. `RequestError.ts:7` constructs the same HTTP fallback; both use a nonblank `body.error` string when present. The six-line local implementation becomes a three-line wrapper, offset by one import: about 2 net LOC. Check server error envelopes and generic failures.

### MA8 · Keep polling deadlines in TestAsync · 15–19 test LOC saved

Under `source/tests/Urd.Backend.Tests`, five local `WaitUntilAsync` implementations already import `support/TestAsync.cs` statically. `execution/{LiveTreeInterruptionTests:388,PausedExecutionRecoveryTests:496,RateLimitSessionExecutionTests:598}.cs` use async predicates; `execution/AgentWaitCycleTests.cs:267` and `hosting/ToolHostCrashTests.cs:165` use synchronous ones. Same `TestTimeout`, immediate first probe and 10 ms cancellation-aware delay. Replace five loops with one async loop and a synchronous overload, then drop `Task.FromResult` at synchronous call sites such as `LiveTreeInterruptionTests.cs:282`. Preserve exceptions and timeouts; don’t fold in `LinuxChatProcessesTests` with its own deadline. Check both predicate types and timeout cleanup.

### MA9 · Keep the isolation switch local to launcher parsing · 1 production LOC and 3 test LOC saved

`source/hosting/launcher/LauncherOptions.cs:21–62` resolves `--isolated-profile` to a unique temporary `DataRoot` and rejects combination with an explicit root. Only `source/tests/Urd.Backend.Tests/hosting/LauncherOptionsTests.cs:14,29,44` reads the resulting `IsolatedProfile` flag. Remove that internal record’s redundant property and initializer, not the local variable or option. Drop just the three flag assertions: the same cases already assert default and explicit roots, fresh paths, no directory creation and invalid combinations. Check that the server is still launched with the resolved path. The win is one source of truth, not the line count.

### MA10 · Remove the obsolete provider group heading selector · 5 LOC saved

`source/ui/providers/settings/provider-settings.css:84–95` groups `.provider-settings-group-heading` with `.provider-settings-actions`, then separately justifies the heading. No tracked component or dynamic class builder emits that heading class. `ProviderChooser.tsx:86` and `ProviderBucketSuggestions.tsx:32` use a plain `h4` in `.provider-settings-group`. Drop the heading branch and its standalone rule, not the shared action layout. Check the unfinished and suggested-provider groups and their action rows.

### MA11 · Give prepass status icons one SVG frame · 28–35 LOC saved

`source/ui/chat/prepass/PrepassRows.tsx:237–300` repeats nearly identical SVG markup four times in `RowStatusMood`. Render one local 16×16 SVG, choose its contents with a short switch on the five moods from `PrepassPresentation.ts:12`, and set the warning stroke to 1.7 rather than 1.8. Preserve both warning paths, the running class, the two different dash patterns and `aria-hidden`. This replaces ~64 lines with ~29–36, without folding a special-purpose spinner into the shared 24×24 icon library. Check all five moods, including the reduced-motion rule in `response-status.css:239`.

### MA12 · Stop fabricating a session snapshot for a child view · neutral to 5 LOC added

Under `source/backend/harness/sessions`, `SessionBase.cs:530–544` fills a `SessionSnapshot` with dummy arguments just to call `SessionStatus.WithLiveState`, which copies it and computes unused background-tool and retry fields. Give `state/SessionStatus.cs:40–82` a small `WithLiveSubagentView` using the existing `LiveState` and `ReadWorkingTime` directly. Preserve the current `paused: false`, ownership, revision and stopping checks. Share the estimate-or-stored choice with `WithLiveMetrics` and the snapshot at `SessionBase.cs:284`, not the different compaction eligibility check. Keep the child lock and retained-child fallback in `SessionManager.Transcript.cs:77–80`. Compare fenced, stopping, compacting and retained views. Worth a few lines to remove two unnecessary snapshot objects per live poll.

### DX1 · Combine viewer cancellation with the existing drain helper · 16–17 test LOC saved

`source/tests/Urd.Backend.Tests/hosting/BrowserViewerStreamsTests.cs:85–86,110–111,…,761–762` has 19 identical `end.CancelAsync()` then `DrainAsync(…)` pairs. Every call to the private helper at 766 has that prefix. Change it to `CancelAndDrainAsync(CancellationTokenSource end, params Task[] watching)` and await cancellation first. This saves one line per site less two or three extra helper lines. No new lifetime object or task registration needed. Keep socket creation, gate and dialog releases, `finally` blocks, explicit lifecycle assertions, timeout and suppressed cleanup failures in their existing order. Check single viewer, three viewers and reopen after retirement.

### BT1 · Remove unreferenced fold-schema teardown · 5 test LOC saved

`source/tests/Urd.Backend.Tests/support/TemporaryDatabase.cs:115–120` — `RemoveFoldSchema` has no baseline caller; `git grep` finds only its declaration. Its drops of `transcript_folds`, `transcript_fold_positions`, and `execution_runs.working_ms` are not needed by current fixtures, which use narrower schema-removal helpers or direct SQL to preserve the fold data under test. Delete the unused helper, keeping those distinct reconstruction paths intact. Net saving is its five-line body/declaration with no replacement; no scenario or isolation changes. Recheck callers if a later legacy-schema fixture is added.
