# Urd maintenance audit

**Schedule 12 of 60 findings.** Start with the misleading loading message after a failed edit read (UI7), the risk of accidental save or cancellation during text composition (D3) and gaps in test coverage for the existing-chat queue (D6). Protect the queue before retiring any direct-Send tests.

## Which changes are worth making?

Static review of each proposal against `1f6b41b6`. The verdict under each heading takes precedence over the original proposal. **Do** means worth scheduling, not necessarily urgent or a separate patch. **Alongside** means worthwhile only when changing the same code. **Hold** needs a specific decision or evidence. **Skip** means reject the proposal as scoped. **Closed** means the work already landed.

| Verdict | Count | Findings |
| --- | ---: | --- |
| **Do** | 12 | UI7, D3, D6, D8, D9, D11, D12, D1, PK1, MA2, PR2, MA5 |
| **Alongside** | 24 | D13, SE1, MA10, MA14, XR1, MA1, MA11, UI5, UI6, UI3, WS1, UI2, MA12, XR2, FX1, FX2, FT2, MA6, FT3, DX1, MA8, BT3, BT4, BT1 |
| **Hold** | 13 | D4, CH1, EX1, D2, D7, D10, MA4, MA7, LG1, XR3, FT1, MA3, FX6 |
| **Skip** | 10 | D5, FX4, MA13, MA9, TL1, WS2, UI4, BT2, FX3, FX5 |
| **Closed** | 1 | PR1 |

After the three priorities above:

- **Behaviour:** align the read-only composer’s presentation (D1) and fix the Linux default when `XDG_DATA_HOME` is relative (PK1). Review profile selection separately from cosmetic changes.
- **Tests and documentation:** cover model setup and mismatched tool labels (D8–D9), then correct the HTTP and migration guides (D11–D12).
- **Deletion:** remove obsolete transcript selectors (MA2), unused scroll and blob helpers (MA5) and the disconnected socket opener (PR2). None requires deleting a public API.

The original file inventory and proposal evidence below refer to `3f83415d` (15 December 2026); references in the verdicts refer to `1f6b41b6`. The follow-up checked the findings, not every file again. It excludes uncommitted work. Both reviews were static: no builds, tests, runtime checks or profile access. Only this document changed. See [coverage and limits](#coverage-and-limits).

## Estimated net reduction

**Historical estimates, not a target or remaining savings.** These figures cover the original candidates, including items now declined, held or already done. The three recommended deletions (MA2, MA5, PR2) account for **117–127 estimated production lines**. This is not a net estimate for the whole plan: the fixes, new tests and narrower alternatives have not been costed.

| Scope | Physical lines saved | Accounting |
| --- | ---: | --- |
| Production: obsolete code | 182–196 | Includes only the production line of MA9 |
| Production: consolidation | 247–309 | After replacement logic and caller changes |
| Production: readability | −5 to 0 | Allows five added lines in MA12 |
| **Production subtotal** | **424–505** | Excludes tests, mockups and tooling |
| Tests | 273–346 | Includes three MA9 assertions and FX5’s fixture additions |
| Mockups | 75–77 | MA6 and FX5, separate from browser tests |
| Tooling | 0 | No credited deletion |
| **All counted code** | **772–928** | Net reduction, not gross deleted lines |

These estimates treat Urd as the application, not its assemblies as a supported public SDK. If external assembly compatibility is required, set aside MA4 and MA7 in full: the estimate still comes to **384–463 production lines** and **732–886 lines overall**.

The baseline code count is 113,803 production lines, 92,560 test lines, 7,597 mockup lines and 2,457 tooling lines. Counts use physical lines including comments and whitespace in tracked source, styles, markup, SQL, scripts and build definitions, not vendored code, output, package metadata or prose. This is a modest reduction, not a rewrite. Estimates are not measured diffs; do not claim success until implementation reduces total authored code with coverage intact.

Duplicate reports were merged. Estimates include replacement code and caller changes; IDs identify findings, not priority. Prefer removing an unnecessary concept to compressing syntax. Treat a change as a win only if it makes the code easier to maintain without losing supported behaviour or meaningful coverage. Keep intentional differences: for example, schema migrations describe historical shapes, shared tool cancellation is not time tracking, and a test-only entry point is not automatically dead. Paths are repository-relative or share the nearest stated directory.

## Duplication and drift

Compare what two surfaces do with the same input, not just whether their source looks alike. The first pass leaned too heavily on unused symbols, similar blocks and line savings. The follow-up compares selected parallel implementations, their history, tests and documented contracts. Reading the full source does not check every pairing or state. These items do not contribute to the LOC totals: some require a behaviour decision, and some may be worth doing even if they add code.

### D1 · Give both composers one visual definition · confirmed drift

**Do.** Align the idle glyph and styling for known effort values. Keep the child visibly read-only; it has a model ID, not necessarily a display label. Never invent an effort when none is reported.

Before `8e6160ab`, both composers rendered `IconButton` with `icon="send"` and `class="composer-send"`. That change introduced the main play/stop control but left the child on the paper plane. `f3a4cfcf` then refined model and effort styling for the interactive pickers. At `3f83415d`, the same effort `high` renders as lowercase 11px text after a dot in the main composer, but as `High` at 12px without the separator in the child.

- Main: `source/ui/chat/composer/Composer.tsx:218–267`, `ComposerAction.tsx:67–68,188–195`, `composer.css:86–109,285–324`. Child: `source/ui/chat/subagents/SubagentComposer.tsx:31–70`, `subagent-view.css:14–30`. Both already use `ComposerControls` for overflow and focus transfer.
- Share the idle glyph, disabled appearance and model/effort presentation, not the interactive form. The child deliberately has native disabled controls, static labels, panel focus fallback and its own metrics (`docs/development/ui.md:391–394`). Only the main form should submit, stop work or open pickers.
- Put the shared glyph inside a disabled child button without relying on `IconButton.glyph` (MA1). Keep the SVG fallback and CSS animation in sync; set `data-state="idle"` explicitly because the non-idle selector also matches a missing state. Include native `:disabled` as well as `[aria-disabled="true"]` in the disabled and hover rules.
- Compare both with identical model and effort at wide and narrow widths, and with effort absent. `source/ui/tests/browser/SubagentView.cases.ts:73–104` checks disabled controls, child metrics and overflow focus, not parity with `ChromeControls.browser.ts:163–179`. Keep those checks and add a paired presentation check. If unifying the buttons, retire `.composer-send` instead of also counting MA13.

### D2 · Compare the child’s context warning before and after opening it · policy divergence

**Hold.** Decide whether a compact row and the full meter should use the same severity. The 75% versus 70%/85% difference is real; no contract establishes which policy to apply.

Under `source/ui/chat`, `transcript/SubagentRow.tsx:386–409` and `composer/SessionIndicators.tsx:58–65,100–108,158` independently derive the token label, usage qualifier and warning level. At a fixed **72%** the parent’s child row is neutral but the opened child composer warns. At **90%** the row warns while the composer is critical. The row uses one 75% cutoff; the composer uses 70% and 85%. See `transcript/tool-calls/subagent-row.css:199–201`, `composer/composer.css:160–165` and `subagents/SubagentComposer.tsx:58–69`.

Share the calculation from usage and capacity, not the popovers or polling. Decide whether the row intentionally has fewer levels. If so, map a shared severity to that compact display explicitly. Compare the same snapshot at each boundary, including estimated, last-measured and missing data. This is a presentation discrepancy, not evidence that either token count is wrong.

### D3 · Keep text composition guards consistent across editors · input guard divergence

**Do.** Guard edit Enter and Escape during composition. The missing guard risks an early save or cancellation; this was not reproduced with a real input method. Cover the existing composer’s synthetic composition sequence before changing editor handling.

Under `source/ui/chat`, `composer/Composer.tsx:172–183,211–216` and `ask-user/QuestionPrompt.tsx:118–134` both track composition start/end and also check `isComposing` and key code 229. `message-editing/EditableMessage.tsx:196–201,224–230` uses only the event checks for Enter and only `isComposing` for Escape. With a valid edit, an Enter between composition start and end that lacks both event markers can reach `save()` where the other fields would ignore it. `source/ui/tests/browser/ChromeControls.browser.ts:227–233` already models that sequence for the main composer. This is a testable difference, not a reproduced IME failure.

Use the same composition guard in all three fields, keeping each field’s send, answer, save and cancel actions local. Check Enter, Shift+Enter, Escape and post-composition submission; preserve draft text and avoid submitting twice.

### D4 · Resolve composer model and reasoning choices once · duplicated policy

**Hold.** Decide whether to show effort with no selected model before unifying the resolver. A disabled picker is not proof either fallback is wrong. Paused and frozen selections must remain distinct.

`source/ui/workspace/NewChat.tsx:82–92,160–178` and `source/ui/chat/Chat.tsx:590–603,906–917,990–995` both build the model key, search the catalog, check API identity, select reasoning options, apply the Copilot fallback and wire model changes. They differ when there is no selection: New chat supplies no efforts; an existing chat with no selection and no unavailable-provider flag falls back to the legacy effort list. With providers present, `chat/composer/Composer.tsx:248–259` can then show a disabled effort picker without a model.

Extract one pure presentation function taking the effective selection, catalog and whether to offer reasoning. Decide the no-selection display once. Keep saved, queued, paused and unavailable selection rules in their owners: a paused run can still show its original model. Check a missing model, an empty advertised list, a changed API on the same connection, and the paused-provider case. Do not fold the read-only child into selection logic.

### D5 · Give composer image paste one listener lifecycle · duplicated handling

**Skip.** The file and target filters are already shared. A hook would need to preserve different editor routing and focus rules just to remove listener boilerplate. No duplicate upload was established.

*Original proposal:*

`source/ui/workspace/NewChat.tsx:61–80` and `source/ui/chat/Chat.tsx:224–251` each keep a ref to the latest callback, install and remove a window paste listener, filter the target and files, prevent default and focus the composer. `chat/user-images/ImagePaste.ts:1–26` already shares the two filters, not the event handling. Use a small `useImagePaste` hook for the listener and accepted-image path. Let callers decide eligibility before consuming the event. Only a live chat can route to its own active message editor, and it must not refocus the composer in that case. Check plain text, other inputs, inactive panels, settings and the first-send handoff. No double upload has been established.

### D6 · Test the Send path the composer actually uses · retired UI paths still under test

**Do.** Cover existing-chat enqueue first, especially a failed journal write, deferred images and uncertain retry. The browser test checks a successful journal write, not those failures. Keep first Send and receipt recovery. Correct the stale browser resend claim at `docs/development/server.md:708–710`.

In `source/ui`, `a36cb63a` switched existing chats from direct Send to the prompt queue, including when idle. `chat/Chat.tsx:372–380,524–539,920,951–971` passes `canQueue` as the composer’s `canSend` prop, then calls `enqueuePrompt`, not `WorkspaceCommands.send`. Earlier, `d9f29b9a` removed the not-sent input panel that called `resendNotSent`. Only tests still consume either command or the `ChatStatus.canSend` and `canResendNotSent` results.

This matters more than the size of the code. `tests/chat/ChatStatus.test.ts:396–408` says an admission fence blocks direct Send. `tests/workspace/WorkspacePromptQueue.test.ts:20–44` correctly accepts a queued prompt during fenced Stop drain. Making those gates agree would break queueing. Assertions on the old flags do not protect the current button. One browser test does cover the live path: `tests/browser/WorkspaceMembership.browser.ts:224–251` presses Enter and checks the queue journal against the outgoing POST.

Use this map before retiring any assertions. Test files are relative to `source/ui/tests/workspace` unless otherwise noted; production paths are relative to `source/ui`.

| Existing coverage | Live path and remaining checks |
| --- | --- |
| `ImageSubmissionLimit.test.ts:12–30`, `WorkspaceCommandsSend.test.ts:71–178` | `WorkspacePromptQueue.test.ts:46–80` checks one captured upload and newer edits. Exercise ordered multiple images, the ninth-image rejection, a text-only model and a selection change during upload through `chat/ChatStatus.ts:46–67` and `workspace/PromptQueueCommands.ts:37–86`. Check `pendingPrompt`, not just `pending`. |
| `WorkspaceCommandsSend.test.ts:179–198` | Force the actual enqueue journal write to fail (`WorkspaceCommandsFixture.ts:84–89,98–113`). Expect no POST, a retained draft, a queue error and no pending prompt or matching start. Direct Send instead expects an uncertain in-memory journal. The failed **Resume** write at `WorkspacePromptQueue.test.ts:277` is a different operation. |
| `WorkspaceCommandsCompaction.test.ts:137–199`, `WorkspaceCommandsProviders.test.ts:15–35` and the status flags | Check admission and deferred dispatch separately in `chat/Chat.tsx:369–380,546–575,951–971`. Preserve Continue and compaction assertions; waiting for a settings write is not the same as rejecting the prompt. |
| `SubmissionRejection.test.ts:15–73`, `SubmissionRejectionAdditional.test.ts:6–22`, `WorkspaceCommandsSend.test.ts:200–271` | Separate first refusal, uncertain retry and an already accepted receipt. `WorkspacePromptQueue.test.ts:82–116` checks both 500/reload outcomes and exact replay. Keep direct receipt tests too. New chat calls `NewChatDraft.send`, **not** `WorkspaceCommands.send` (`workspace/WorkspaceNewChat.tsx:100`, `workspace/NewChatDraft.ts:456`); see `NewChatDraft.test.ts:125–183,271–310,386–404`. |
| `WorkspaceCommandsSend.test.ts:272–401` | A fresh not-sent resend ID is **not** an exact-ID retry. Decide whether to retain this command separately. Keep the read API (`docs/development/server.md:348`), but correct lines 703–705: the browser no longer offers this action (`docs/development/ui.md:592–593`). Only a test calls `getNotSent` (`sessions/SessionClient.ts:236`). |

Review `chat/ChatStatus.ts:38,41,127–151,185–186`, `chat/ChatCommands.ts:136–143`, `workspace/WorkspaceCommands.ts:73–76,346–356,468–475` and `workspace/SubmissionCommands.ts:67–126,194–238` together. These span **165 gross lines**, not a net saving. Keep journal reads, `preserveDraft`, exact-ID retry and receipt reconciliation (`chat/Chat.tsx:757–758`, `chat/ChatState.ts:300–305,612`, `workspace/SubmissionCommands.ts:374–428`). Do not infer that the server API is dead.

### D7 · Decide whether direct Send permits blank user messages · API contract difference

**Hold.** Decide the public direct-Send contract before restricting blank inputs. Neither UI path sends one, and the storage test deliberately covers zero-text weight.

An otherwise valid new `POST /api/sessions/{sessionId}/message-submissions` with `text: " "` and no images can obtain an accepted receipt and start work in an idle, accepting session at the current revision. The route rejects null, not blank text (`source/hosting/server/SessionRoutes.cs:40–42,175–189`). Under `source/backend/harness`, `sessions/inputs/SessionInputs.cs:286–312` calls `storage/messages/SessionInputStorage.cs:17–36`. `UserMessageStorage.cs:38–51,65–99,189–196,249–284` checks UTF-8 and attachments but does not require content. By contrast, `PromptQueueStorage.cs:36–39`, `MessageEditStorage.cs:91–92` and the actual first-send UI (`source/ui/workspace/NewChatDraft.ts:221–230`) require text or images.

This is not a demonstrated UI bug. Under `source/tests/Urd.Backend.Tests`, `hosting/SubmissionRoutesTests.cs:53–54` explicitly tests blank rejection only on the queue, and `storage/transcript/TranscriptPositionWriterTests.cs:19–27` **relies on** admitting an empty input to check position weight. Confirm the intended public contract before tightening it. If changed, apply the rule to new human submissions after checking retained receipts; keep exact replay, image-only input, internal context and zero-text position coverage. Otherwise document the difference and test both routes.

### D8 · Test model-bucket readiness where setup uses it · stale test target

**Do.** Test the setup gate with missing preferences and each bucket empty. The test and `docs/development/ui.md:113–114` still describe a removed empty-chat notice. Replace the stale assertion and wording; do not introduce a helper solely to make the test easier.

Under `source/ui`, `tests/preferences/ModelBucketSelection.test.ts:38–45` claims to check an empty-chat notice. `afbb1ee0` removed that caller. Only the test uses `missingModelBuckets` (`preferences/ModelBucketSelection.ts:48–53`); changing it cannot break the actual setup gate. `setup/SetupDialog.tsx:42,307–312` checks three nonempty buckets independently, and `settings/ModelPreferencesSettings.tsx:20,212,329,359` lists the same keys. Share the ordered keys and test the readiness predicate setup actually calls. Keep missing preferences blocked, each empty-bucket case, all assigned, the separate `describeBucket` assertion and server validation. Do not restore the old notice just to satisfy the test name.

### D9 · Exercise the two mismatched handoffs already in the fixture · untested branches

**Do.** Use both existing mismatch buttons. Each isolates a different condition that stops the wrong command appearing on a row; the unrelated-row assertion can pass with either guard missing.

`source/ui/chat/transcript/TranscriptRows.tsx:64–78,90` borrows a draft label only when entry, execution, request, call and tool name all match. Under `source/ui/tests/browser`, `BashStreaming.browser.ts:39–61` checks a match and an unrelated row that differs in several fields. That would not catch dropping just the request or execution comparison. `BashStreamingFixture.tsx:37–62,184–199,216–225` already has buttons that change just one ID on a promoted draft. Neither is exercised. Start each case separately, wait for the applied promotion and assert the open, unlabeled `entry` did not inherit the command. Keep the positive match. The fixture’s `?write` draft is not a matching control: the durable row still says `bash`.

### D10 · Check the provider set restored for first Send · malformed saved state

**Hold.** The comparison fails on duplicate IDs, but no normal writer was found. A stricter decoder can also block receipt checks for an uncertain Send. Define recovery before rejecting saved journals.

Under `source/ui/workspace`, `NewChatState.ts:49–78,85–103` checks image ID uniqueness but accepts duplicate provider IDs, including in preparation and attempt settings. `WorkspaceNewChat.tsx:49–53,100` passes these through. With a confirmed preparation, `NewChatDraft.ts:382–387,437–444,558–565` treats existing `[A,B]` and requested `[A,A]` as equal: both lists have two items and each requested ID appears in the existing set. That skips the update. Fresh preparation instead rejects duplicates (`source/backend/harness/sessions/SessionManager.Preparation.cs:12`, `preferences/PreferenceManager.cs:226–235`).

This needs malformed saved state; the normal toggle avoids duplicates (`source/ui/providers/subagents/SubagentProviderSelection.ts:8–17`). Validate uniqueness before comparing or sending. Do not silently widen a selection to `null` (all connected), conflate it with `[]` (none), discard an uncertain journal or rewrite its frozen request. Check duplicates, order-only changes and both empty cases.

### D11 · Document the live pending-message preview · missing HTTP contract

**Do.** Document the preview endpoint alongside receipts (`docs/development/server.md:322–323`). A caller must distinguish missing preview (404) from missing receipt (200 with `null`); no endpoint change.

`docs/development/server.md:317–318` lists the submission and receipt but not `GET /api/sessions/{sessionId}/message-submissions/{submissionId}/presentation`. `source/ui/chat/transcript/ClaimedUserMessage.tsx:23–41` requests it through `sessions/SessionClient.ts:433–440`. Document the bounded Markdown, images and truncation flag, not a second authoritative transcript. A missing receipt returns JSON `null`. The preview returns 404 for both missing and refused submissions. See `source/hosting/server/SessionRoutes.cs:43–46,312–330`, `source/backend/harness/sessions/inputs/UserMessagePresentation.cs:7–33` and `source/tests/Urd.Backend.Tests/hosting/SessionRoutesTests.cs:25–56`. No route change needed.

### D12 · Record the 73 → 74 fold-position rebuild · missing migration note

**Do.** Record the selective schema-74 rebuild and recovery coverage. Otherwise the guide omits why some position versions advance. No new migration.

`docs/development/backend.md:7–17` starts its recent migration notes at 73. `source/backend/harness/storage/DatabaseSchema.cs:7,435` already upgrades to 74. `transcript/TranscriptFoldPositions.cs:61–80` rebuilds fold positions and advances `position_version` for sessions with agent questions inside current-history folds. Document that selective invalidation and point to `source/tests/Urd.Backend.Tests/storage/transcript/TranscriptFoldPositionMigrationTests.cs:120–168` for failure recovery. This is a gap in the guide, not a missing migration or a reason to bump the schema.

### D13 · Check the same runtime files in local packages and releases · validation gap

**Alongside.** Align local **build** checks only. Both package wrappers now use `scripts/package.mjs` → `package-target.mjs:58–61`. Windows `portable.ps1:44–52` still omits both native libraries below and now `agent-bin/urd`; Unix `build.sh:42–47` checks the CLI but still omits the three files below.

*Original proposal:*

Under `scripts`, `package-target.mjs:4–7,58–61` checks the release payload for all three targets. The local Build and Package scripts check different subsets. The Windows checks (`portable.ps1:57–71`) omit `e_sqlite3.dll` and `libSkiaSharp.dll`. The Unix checks (`portable-unix.sh:43–48`) omit `Urd.Server.dll`, `Urd.Server.runtimeconfig.json` and `.playwright/package/browsers.json`. Align these required-file checks before staging or archiving. Preserve executable checks, target-specific paths, Windows VSIX packaging and distinct archive formats. Use missing-file cases alongside `package-target.test.mjs:8–11,34–37`. This shows inconsistent validation, not that any published package is incomplete.

## Remove unreachable or obsolete code

### MA2 · Delete selectors for the former transcript row wrappers · 55–62 LOC saved

**Do.** Remove only the obsolete app selectors. The wrappers are gone, but `.agent-exchange`, `.subagent-preview` and the independent mockup selector at `source/ui/tests/mockups/work-studies/sidecar.css:229` must stay.

Under `source/ui/chat`, `transcript/BlockContent.tsx:96,219` renders `.transcript-block-content`; neither current wrappers nor dynamically assigned classes create `.transcript-entry`, `.transcript-tool-entry`, `.agent-exchange-entry` or `.transcript-work-content`. Remove the orphan rules in `message-editing/message-editing.css:29`, `transcript/work-disclosure.css:41–54` and `transcript/tool-calls/{agent-exchange.css:5–22,tool-row.css:347–353,subagent-row.css:1–9}`. `transcript/SubagentRow.tsx:266,334` uses a title and preview, not `.subagent-preview-toggle`; trim just that selector at lines 120, 125, 136 and its disabled rule at 295. Keep shared focus rules and dynamically generated draft styles. Check folded work, adjacent exchanges and keyboard focus.

### PR2 · Remove the disconnected socket opener and its private wrapper · 40–41 LOC saved

**Do.** Remove the unreferenced real socket opener and its ownership wrapper. Production deliberately uses HTTPS. Keeping a second real connection path suggests support that no production caller provides. Keep the injected test adapter.

Under `source/backend/harness/providers`, `ProviderManager.cs:36–44` deliberately uses HTTPS; `ee6cc3a8` removed the production method-group binding. No baseline caller or test uses `openai/ChatGptSocketRun.cs:30–45` (`ConnectAsync`). Its only `OwnedSocket` construction is at 39, so the private forwarding class at 184–207 also goes. Keep `OpenTurnAsync`, injected sockets, continuation, recovery and tests: `openai/OpenAIInferenceClient.cs:114` still exercises the adapter when supplied a connector. Check HTTPS inference and the scripted socket suite; this is not a proposal to retire a transport contract.

### MA4 · Remove the old tool-label dictionary on both sides · 30–31 LOC saved

**Hold.** Retarget the label assertions before considering deletion. The public lookup needs a compatibility decision; the row projection does not prove that external callers have migrated.

`source/backend/transcript-projection/TranscriptWindowBuilder.cs:100,147` puts labels directly on rows; `source/ui/chat/transcript/BlockContent.tsx:242–263` reads `row.toolLabel` or a draft. Only two unit tests use the previous request/call dictionary: `source/tests/Urd.Backend.Tests/tool-call-display/ToolCallLabelsTests.cs:295–312` and `source/ui/tests/chat/transcript/tool-calls/ToolRowPresentation.test.ts:101`. Drop `source/backend/tool-call-display/ToolCallLabelSet.cs` and `source/ui/chat/transcript/tool-calls/ToolRowPresentation.ts:38–47`. Retarget those tests to projected start/return labels and resolved file paths (extend `source/tests/Urd.Backend.Tests/transcript-projection/TranscriptProjectionTests.cs:239`) and fallback for a missing row label. Budget replacement assertions against the old tests; count production only. The wire format stays unchanged, but `ToolCallLabelSet.CreateLookup` is public: confirm no supported external callers before deletion.

### MA5 · Drop unused scroll and blob helpers · 22–24 LOC saved

**Do.** Remove the two unused UI exports without waiting for CH1. The live image loader has its own read path; `StoredUserImage.tsx:120` needs the refresh helper, not scroll adjustment.

Under `source/ui`, neither `chat/TranscriptWarmth.ts:59` (`adjustTranscriptWarmthScroll`) nor `http/Requests.ts:20` (`requestBlob`) has any importer, direct call or string-key reference in the tracked tree. The former is the sole caller of the private viewport class’s `adjustScroll` at 114; keep `refreshTranscriptWarmth` and normal scroll tracking. The latter is the only caller overriding `request`’s Accept header: keep `application/json` directly for both remaining callers. `chat/transcript/TranscriptImageLoading.ts:237` independently handles the image read, retry and type checks. Check scrolling, media and JSON/204 requests.

### MA7 · Retire a snapshot record and an exception helper with no consumers · 10–11 LOC saved

**Hold.** Keep the public `MessagePreview` until support is settled. The separate internal wrapper at `ProviderOperationException.cs:235` can go during provider cleanup without waiting for that decision.

Under `source/backend/harness`, `sessions/transcript/Messages.cs:12–17` declares `MessagePreview` but `sessions/state/SessionState.cs:21` has a first-user string and pending inputs, not a `MessagePreview`. No baseline construction, reference, serializer registration or lookup uses the record. Remove it and its execution import, not the cursor/page used by `SessionTranscriptRoutes.cs:85`. Separately, `providers/ProviderOperationException.cs:224` has an uncalled `IsContextWindowExceeded(ClientResultException)` wrapper. `FromProviderError` already reads details once and checks `IsContextWindowExceededCode` at 61. Keep that predicate (also used at 134 and 159) private to its type. Check snapshot/content contracts and overflow classification. This assumes Urd’s application boundary, not external consumers of the assembly.

### MA13 · Trim the subagent composer’s separate Send styling · 9 LOC saved

**Skip.** D1 replaces this style. A standalone cleanup would be undone as soon as the button changes.

*Original proposal:*

Only `source/ui/chat/subagents/SubagentComposer.tsx:56` uses `.composer-send`, always disabled. In `source/ui/chat/composer/composer.css:325–340`, the enabled hover rule cannot match and the disabled rule overrides every base declaration except `border-radius`. Move that radius into the disabled rule (16 lines become 7). This standalone cleanup preserves the current appearance. D1 addresses the underlying drift and supersedes this change if chosen. The main `Composer.tsx:208` `readOnly` prop only affects the textarea, not the pickers or submission logic.

### SE1 · Require the execution timer for tool tracking · 6–8 LOC saved

**Alongside.** Make the timer required at the existing construction site. Remove the fallback counter, not the cancellation registry. Do not extend the change to every nullable `WorkingTime` read.

`source/backend/harness/execution/SessionToolExecution.cs:21-28,45,152-159,199-203` and `source/backend/harness/execution/SessionExecution.cs:56-59` — the nullable timer and `runningBackgroundTools` fallback duplicate the timer’s own background-call map. The sole tracked construction creates `WorkingTime` unconditionally and passes it, so require the timer and use its `HasBackgroundTools`, `StartBackground` and `FinishBackground` directly. Keep `PendingToolCalls`: it owns cancellation and joins, unlike timing. The estimate removes the fallback field and conditional branches without replacement code. Before implementation, recheck tests or reflective construction beyond tracked callers.

### MA10 · Remove the obsolete provider group heading selector · 5 LOC saved

**Alongside.** Drop the stale heading selector next time provider styles change. The shared action layout is still active.

`source/ui/providers/settings/provider-settings.css:84–95` groups `.provider-settings-group-heading` with `.provider-settings-actions`, then separately justifies the heading. No tracked component or dynamic class builder emits that heading class. `ProviderChooser.tsx:86` and `ProviderBucketSuggestions.tsx:32` use a plain `h4` in `.provider-settings-group`. Drop the heading branch and its standalone rule, not the shared action layout. Check the unfinished and suggested-provider groups and their action rows.

### MA14 · Remove the former Reveal menu’s client method · 4 LOC saved

**Alongside.** Remove the unused browser wrapper on the next client edit. The documented Windows HTTP operation is a separate contract.

`f5365924` removed the tool menu’s call to `client.revealPath`. The private UI package has no remaining reference to `source/ui/sessions/SessionClient.ts:266–269`, including tests. Remove only that method and its separator; `requestEmpty` still has callers at 391 and 400. Keep `source/hosting/server/FileRoutes.cs:8–14,68–79`, the documented Windows operation (`docs/development/server.md:473`) and `ToolCallDisplayRoutesTests.cs:233–238`. A vanished menu does not retire an HTTP endpoint.

### MA9 · Keep the isolation switch local to launcher parsing · 1 production LOC and 3 test LOC saved

**Skip.** Keep the explicit isolation assertions. The launcher now also tracks `DefaultProfile` for CLI setup; removing one property buys little and does not simplify the three parsing cases.

*Original proposal:*

`source/hosting/launcher/LauncherOptions.cs:21–62` resolves `--isolated-profile` to a unique temporary `DataRoot` and rejects combination with an explicit root. Only `source/tests/Urd.Backend.Tests/hosting/LauncherOptionsTests.cs:14,29,44` reads the resulting `IsolatedProfile` flag. Remove that internal record’s redundant property and initializer, not the local variable or option. Drop just the three flag assertions: the same cases already assert default and explicit roots, fresh paths, no directory creation and invalid combinations. Check that the server is still launched with the resolved path. The win is one source of truth, not the line count.

## Consolidate duplicated production code

### CH1 · Share viewport measurement with transcript images · 60–70 LOC saved

**Hold.** First pin down remount and direction reversal at 144, 320 and 448 px. Sharing state can change when images load. Share only geometry once those cases are covered; this does not establish a performance benefit.

Under `source/ui/chat`, `transcript/TranscriptImageLoading.ts:340–432` repeats the observers, scroll handling and geometry in `TranscriptWarmth.ts:32–163`. `transcript/TranscriptImage.tsx:188` uses it for both user and managed images. Reuse the tracker class, not the same instances: keep a separate image map per root and remove each tracker from its own map on last detach. Otherwise a newly mounted image can inherit an earlier scroll direction and use a 320px lead instead of 144px. Map warm to near and pass through outside, retained, visible and distance. Allow 23–33 lines for this adapter and cleanup; keep image request and decode budgets separate. Check hidden panels, reversals and the 448px cutoff. No credit here for MA5’s unused methods.

### XR1 · Bind simple preference updates once on each side · 48–65 LOC saved

**Alongside.** Share the six identical read/check/update/respond steps when adding a preference. Keep specialized validators explicit; a client helper need not be coupled to the server refactor.

`source/hosting/server/PreferencesRoutes.cs:20–28,57–127` repeats POST registration, abortable JSON read, null check, manager call and `Read()` for six straightforward setters (compaction, choice, bucket, depth, providers, protected items). Replace those handlers with a local `MapUpdate<T>(path, Action<T>)` capturing the group and manager. Keep typed request records, filters and fallback-aware `Read()` (`source/backend/harness/preferences/PreferenceManager.cs:15`). Reject a null body, not every null field: `ConnectionIds` is required but nullable (`PreferencesRoutes.cs:198`, `PreferenceManager.cs:146`). Leave special guards, warming and source operations explicit. In `source/ui/preferences/PreferencesClient.ts:139–225` use a private `post(path, body): Promise<Preferences>` behind existing methods, preserving hidden-model projection. Roughly 36–43 server lines plus 12–22 client lines net. Check missing/null fields, strict numbers and response defaults.

### MA1 · Put four viewer glyphs in the shared icon set · 40–44 LOC saved

**Alongside.** Move viewer glyphs into the existing icon set when editing those controls. This removes a second renderer. Retain the four-name restriction where viewer controls select a glyph; role tests alone cannot verify its shape.

Under `source/ui`, `chat/browser/BrowserIcon.tsx:11` duplicates the SVG renderer in `controls/Icon.tsx:88` down to its accessibility attributes. `BrowserIconButton.tsx:14` wraps `IconButton` and is its only `glyph` caller. Add the four names and paths to `Icon`, use `IconButton` directly at `BrowserWindow.tsx:135` and `SavedLogin.tsx:118`, and drop the `glyph` alternative in `controls/IconButton.tsx:16`. Two files (~52 lines) disappear for eight added entries. Keep labels, button classes, tooltips and the restore/maximize switch. Check the viewer controls in both window states.

### MA11 · Give prepass status icons one SVG frame · 28–35 LOC saved

**Alongside.** Use one local SVG frame when changing prepass moods. The shared frame can prevent accessibility drift; geometry and animation stay local.

`source/ui/chat/prepass/PrepassRows.tsx:237–300` repeats nearly identical SVG markup four times in `RowStatusMood`. Render one local 16×16 SVG, choose its contents with a short switch on the five moods from `PrepassPresentation.ts:12`, keeping the warning stroke at 1.7 and the others at 1.8. Preserve both warning paths, the running class, the two different dash patterns and `aria-hidden`. This replaces ~64 lines with ~29–36, without folding a special-purpose spinner into the shared 24×24 icon library. Check all five moods, including the reduced-motion rule in `response-status.css:239`.

### PR1 · Extract OpenAI request markers once · 20–25 LOC saved

**Closed.** `d20fb8f9` already replaced the four extractors. `OpenAIInferenceClient.cs:34–40,107–112,253–254` now takes five markers from one private copy. It copies whenever properties exist, not only for matching keys. No evidence warrants another refactor.

*Original proposal:*

`source/backend/harness/providers/openai/OpenAIInferenceClient.cs:34–35,104–105,246–284` has four near-identical ten-line extractors. Replace them with a private `object? TakeOption(ref ChatOptions options, string key)` that returns the removed value. Keep the extraction sites in their current order and scopes. Preserve the no-clone absent path, copy before removal and remove even a wrongly typed value. Use `as Guid?` for session ID and `as` the relevant reference type for the other three. Avoid a class-constrained generic: `Guid` is a value type. Leave Anthropic’s non-removing read alone. Allow 14–19 lines for the replacement and casts. Check absent, malformed and shared options.

### UI5 · Share the accessible Background call indicator · 11–15 LOC saved

**Alongside.** Keep one accessible label and icon for background work when touching these rows. Visibility, sizing and placement belong to each surface.

Under `source/ui/chat`, `composer/ActivityRows.tsx:129–138`, `transcript/SubagentRow.tsx:306–315` and `transcript/tool-calls/ToolRow.tsx:270–279` repeat the same icon, `role="img"`, label and title. Share a small `BackgroundCallIcon` accepting the class name. Keep visibility at the call sites, including the completion exclusion at `ToolRow.tsx:182`. Preserve the activity grid’s 13px icon, the transcript’s 14px icon before the time and the narrow subagent rule hiding it (`subagent-row.css:344–346`). Replace 30 lines with 15–19 including imports and calls. Check `source/ui/tests/browser/TranscriptToolRows.cases.ts:30–37`, `SubagentTitle.browser.ts:183–208` and nested Activity rows.

### UI6 · Share the optional-read 404 policy · 9–13 LOC saved

**Alongside.** Use a named, opt-in 404 handler for the four optional reads. Queue-receipt tests expect `null` but close must still reject 404. Keep malformed successes and timeouts distinct.

`source/ui/sessions/SessionClient.ts:87–98,199–204,258–263,377–387` repeats four identical error decisions. Use a local rejection handler that returns `null` only for `RequestError` 404 and rethrows everything else. Opt in on those four reads only; keep typed results, signals and the prompt receipt deadline. Validate successful preparation responses **before** mapping failures so a 200 with JSON `null` still fails `checkPreparationReceipt` at 569. Check 404, other failures, malformed success and cancellation. Do not change the transport default: `tests/sessions/SessionClient.test.ts:80–109` requires close to reject 404. Estimate allows for the handler and typed call sites.

### TL1 · Inline the one-use invocation base · 8–10 LOC saved

**Skip.** The one consumer is intentional. `docs/architecture/execution.md:133–141` names the per-call `AgentTool` design and read pilot. Revisit after the pilot, not for a small reduction.

*Original proposal:*

`source/backend/harness/tools/runtime/AgentToolCall.cs:3-10`, `tools/ReadCall.cs:5-6,10-28`, `tools/ReadTool.cs:34-35` — baseline references show `ToolRuntime` and `AgentTool<TArguments>` serve only `ReadCall`. `ReadTool.CreateCall` already parses arguments and allocates a fresh invocation. Pass parsed `ReadInput`, `ToolContext`, and cancellation directly to `ReadCall`; remove the generic base/runtime record, but keep the per-call object and shared mutation queue so concurrent reads retain isolated context and read-after-mutation ordering. Keep a read-only context property for the existing `ReadToolCallTests.ConcurrentReadsShareMutationOrderButNotCallState` and update its three `.Runtime.Context` accesses.

### UI3 · Render model identity once for visible and hidden results · 7–9 LOC saved

**Alongside.** Share the identity and ID-only search display when editing the picker. A visible option and a hidden button must retain different keyboard and selection semantics.

`source/ui/providers/models/ModelPicker.tsx:324–328,344–351,520–526,543–556` repeats the ID-only search match, checkmark, model label, optional ID and provider. Move just these contents into a local `rowContents(model)` fragment and use an expression for the hidden results map. Keep the outer listbox option and hidden button distinct: selected versus pressed, active-row refs, focus, details and context actions differ. About 32 lines become 23–25 including both calls. Check ID-only and label matches in both groups, including unhide and restored focus (`source/ui/tests/browser/ModelPicker.cases.ts:82–128`).

### WS2 · Centralize command-state record updates · 6–10 LOC saved

**Skip.** The setters are short and typed. A generic deletion convention adds translation for boolean flags without removing the operation-specific setters or their guards.

*Original proposal:*

`source/ui/workspace/WorkspaceCommands.ts:1171–1215` repeats copying a readonly record, setting/deleting one key, then publishing across six typed setters; `clearQueueStart` (1153–1157) repeats deletion for `startInterrupts`. Add a small `withRecordValue(record, key, value)` helper where `null` deletes, retain the named setters as typed wrappers, and allow `setStartInterrupt` to accept null and route that direct clear through `setStartInterrupt(id, null)`. Preserve the field-specific API and `checking: false`-means-absent behavior; do not replace these with a broader state framework. Net estimate accounts for the helper and wrappers. Later, check set/clear paths and confirm flags are removed, not stored as `false`.

### WS1 · Reuse the existing validation and error helpers · 4–5 LOC saved

**Alongside.** Reuse the two existing helpers where their fallback behaviour matches. Do not create another validation module or change saved-state acceptance.

`source/ui/workspace/WorkspacePersistence.ts:1,188–190` defines `isRecord` with the same non-null, non-array object check as `chat/ChatState.ts:341–343`; it already imports `isUserImage` from that module, so reuse the guard and remove the local copy. `source/ui/sessions/SessionEvents.ts:708–710` likewise duplicates `http/ErrorMessages.ts:5–8`; its three call sites (212, 557, 655) use the same one-argument formatting. Keep draft-field/version validation and event error handling intact. Net estimate includes the new `SessionEvents` import. Later, grep for remaining duplicate definitions and confirm non-Error fallbacks match.

### UI4 · Share the uncertain Send and Continue recovery buttons · 4–6 LOC saved

**Skip.** Two adjacent action pairs remain readable. Abstracting three arguments now entangles separate recovery paths before D6 settles which direct-Send UI is needed.

*Original proposal:*

`source/ui/chat/ChatStatusDisplay.tsx:181–193,203–215` repeats the same two controls. A local `receiptActions(checking, check, retry)` can read `canPersist` and `executionSettingsSaving` from the enclosing scope. Disable Check only while checking; also disable Retry when persistence is unavailable or settings are saving. Keep each operation’s status text, checking flag and callbacks separate. Leave edit recovery (`218–230`) and queue recovery (`Chat.tsx:687–716`) alone: their gates and labels differ. Allow 20–22 lines for the typed helper and both conditional calls in place of 26. Check independent in-flight and disabled states.

### UI2 · Reuse the shared request-error formatter in preferences · 2 LOC saved

**Alongside.** Delegate HTTP errors to the existing formatter on the next preferences edit. The request constructor supplies the same fallback; unrelated failures still need preference-specific wording.

`source/ui/preferences/usePreferences.ts:313–318` duplicates the `RequestError` body extraction and HTTP fallback already implemented by `requestErrorDescription` in `source/ui/http/ErrorMessages.ts:11–18` (also used in `build-management/useBuilds.ts:322` and `mcp/McpSettingsController.ts:186`). Keep the preference-specific fallback for non-`RequestError` causes, but delegate HTTP formatting to the shared helper. `RequestError.ts:7` constructs the same HTTP fallback; both use a nonblank `body.error` string when present. The six-line local implementation becomes a three-line wrapper, offset by one import: about 2 net LOC. Check server error envelopes and generic failures.

## Readability and data flow

### MA12 · Stop fabricating a session snapshot for a child view · neutral to 5 LOC added

**Alongside.** The visible live child polls every second (`SubagentView.tsx:29,77`). Avoiding dummy snapshots and unrelated background-tool reads is worthwhile when changing metrics. Reuse the live fence calculation.

Under `source/backend/harness/sessions`, `SessionBase.cs:530–544` fills a `SessionSnapshot` with dummy arguments just to call `SessionStatus.WithLiveState`, which copies it and computes unused background-tool and retry fields. Give `state/SessionStatus.cs:40–82` a small `WithLiveSubagentView` using the existing `LiveState` and `ReadWorkingTime` directly. Preserve `paused: false` (the dummy snapshot has empty pauses), ownership, revision and stopping checks. Share the estimate-or-stored choice with `WithLiveMetrics` and the snapshot at `SessionBase.cs:284`, not the different compaction eligibility check. Keep the child lock and retained-child fallback in `SessionManager.Transcript.cs:77–80`. Compare fenced, stopping, compacting and retained views. Worth a few lines to remove two unnecessary snapshot objects per live poll.

### XR2 · Stop threading working directories through transcript route callbacks · neutral

**Alongside.** Narrow the HTTP callback on the next route change. All six ignore the directory; the core return value is independently tested and should stay.

`source/hosting/server/SessionTranscriptRoutes.cs:38–44` deconstructs `GetTranscriptAsync` solely to forward both values; every callback discards the directory (lines 21, 54, 67, 86, plus adjacent `SessionPrepassRoutes.cs:29` and `SessionUserImageRoutes.cs:17`). Change the delegate to `Func<SessionTranscript, Task<IResult>>`, pass only the result’s `Transcript`, and take one argument everywhere. Keep `source/backend/harness/sessions/SessionManager.Transcript.cs:7` returning both: `source/tests/Urd.Backend.Tests/sessions/agents/SubagentRunTests.cs:82,118` explicitly verifies directory resolution for live and retained children. This narrows the HTTP adapter without weakening that contract. Check all six routes including retained-child reads.

## Tests and mockups

### FX1 · Share the streaming and handoff transcript seed · 35–44 test LOC saved

**Alongside.** With D9, extract only the identical seed records if they impede the test change. The two fixtures model different handoffs; do not combine their controls or transitions.

`source/ui/tests/browser/BashStreamingFixture.tsx:85–118,152–177` and `ToolHandoffFixture.tsx:62–95,105–129` independently construct the same prompt row/Markdown block and tail `TranscriptWindow` metadata. Put those exact shared records plus a small window builder in a data-only browser-fixture helper; pass each fixture's rows, blocks and position version. Keep their tool-row builders and stage controls separate: Bash exercises chunking, label mismatches and closure; handoff exercises movement, reduced motion and simultaneous promotions. Keep Bash’s label-dependent block stamp, but drop the redundant inner `closed-labeled` check at 129–132. Allow for new imports and builder calls. Later check the seed stays first and both fixtures retain their distinct transitions.

### FX2 · Reuse the synthetic text-history records · 34–42 test LOC saved

**Alongside.** Share the text records at the next transcript schema change. Row revisions and append behaviour are part of what these tests exercise.

`source/ui/tests/browser/TranscriptViewportFixture.tsx:13–69` and `UserQuestionsFixture.tsx:26–83` duplicate the text `TranscriptRow`/Markdown `TranscriptBlock` construction and identical window envelope. Add narrow `textRowAndBlock(index, text, rowRevision)` and `textWindow(count, rows, blocks)` helpers, rather than merging fixture components. Keep TranscriptViewport’s 320 precomputed revision-1 rows and slice-on-append behavior, and pass `count` as the row revision for UserQuestions; its counts and message text remain fixture-specific. Estimated net test-only reduction includes helpers and call sites, with no assertions or scenarios removed. Later check append anchors and question paging/older-history cases.

### FT2 · Reuse the command client contract in tests · 34–37 test LOC saved

**Alongside.** With D6, use the existing client type or derive it from the constructor instead of copying the same 17 members twice. Keep throwing defaults so unexpected calls still fail the tests.

`source/ui/tests/workspace/WorkspaceCommandsFixture.ts:118–140,189–208` repeats the same 17-member `Pick<SessionClient, …>` for `commands` and `emptyClient`. `source/ui/workspace/WorkspaceCommands.ts:104–122,150` already names exactly those 15 methods plus the two from `PromptQueueClient`. Export that existing `WorkspaceCommandClient` type and import it in the fixture instead of declaring a third list. Keep `SessionClient` for individual method signatures and retain the throwing defaults that catch unexpected calls. Check the fixture against the real constructor after replacing both lists; no runtime change.

### MA6 · Remove unused test fixtures and an orphan mockup helper · 27–30 test LOC and 52 mockup LOC saved

**Alongside.** Remove the unreferenced fixture exports and unmounted fold helper with fixture cleanup. Do not trim active frame assertions or the demo entry point.

Under `source/ui/tests`, `sessions/SessionClientFixtures.ts:104–116` exports unused `promptRef` and `positionSummary`. `browser/TranscriptFrames.ts:187` exports `assertStableAnchor` but no test invokes it. Remove those declarations and any now-unused type imports; keep `assertStableRows`, frame recording and marker readers. Separately, `mockups/session-fold/main.tsx` mounts `mountFoldPreview` without ever importing `holdWorkPosition.ts`. Its 52-line observer helper has no tracked consumer or registration side effect. Delete just that file. Browser discovery loads `*.browser.ts`, not arbitrary helpers (`support/BrowserTests.ts:14`). Check type resolution and the fold demo. No executed assertions removed.

### BT2 · Share the two HTTP test peers for remote tool probes · 20–35 test LOC saved

**Skip.** The two test servers simulate different protocol decisions. A configurable peer would hide redirect, discovery and failure behaviour behind more setup than the shared hosting code warrants.

*Original proposal:*

Under `source/tests/Urd.Backend.Tests/tools`, `RemoteMcpProbeOperationsTests.cs:104–180` and `RemoteMcpProbeTests.cs:89–166` each start an ephemeral Kestrel host, resolve `/mcp/`, parse JSON-RPC, handle notifications and discovery, write JSON and dispose the host. Use one peer recording both headers and cloned parameters. Share the transport and allow test-specific responses, not a scenario switchboard. Preserve redirect handling before normal replies, optional tool capability, paging, failed calls, credentials, cancellation and startup-failure disposal. Keep assertions local and the OAuth peer (`hosting/McpRoutesTests.cs:592`) separate. Net estimate allows for a combined peer, imports and caller changes.

### FX3 · Default repeated model-catalog fixture metadata · 20–30 test LOC saved

**Skip.** Keep the small model catalog explicit. Pricing, missing fields and image capability are test inputs; defaulting them makes unintended changes harder to spot.

*Original proposal:*

`source/ui/tests/browser/ModelPickerFixture.tsx:8–108` repeats option identity fields (`key` is always `connectionId/modelId`), fixture price source/capture time, and price/image defaults across the four base models, two history models and generated extras. Introduce a local `modelOption` helper with named price and image overrides. Derive the key and supply only their common metadata; keep explicit overrides for null-priced Model A, cache pricing, image support, custom rates and release dates. Leave query modes and picker controls intact, including modes not referenced by `ModelPicker.cases.ts`; this is data setup only, not a reduction in UI coverage. Net estimate is test-only after helper/call sites. Later compare each option's effective fields.

### FT3 · Reuse the existing deferred test helper · 20–25 test LOC saved

**Alongside.** Share deferred promises on the next fixture edit. Reject support is reusable; the longer SSE flush has different timing and must remain separate.

`source/ui/tests/support/Deferred.ts:1-7` already provides the shared resolver-only primitive, while `tests/mcp/McpSettingsFixtures.ts:19-31`, `tests/providers/settings/ProviderSettingsFixtures.ts:36-48`, and `tests/workspace/WorkspaceCommandsFixture.ts:242-250` each reimplement deferred promises with rejection; MCP and provider fixtures also duplicate the same one-turn `setImmediate` flush. Extend the support helper to expose `reject` and a one-turn flush, then re-export the needed helpers from the three fixtures to preserve their existing callers. Keep `SessionEventFixtures.flush()`'s intentional eight-turn SSE drain separate. Test-only refactor, with scenarios and assertions unchanged; net savings should be about 20–25 LOC including the added shared helper.

### DX1 · Combine viewer cancellation with the existing drain helper · 16–17 test LOC saved

**Alongside.** Make cancellation before draining explicit in one helper when updating viewer tests. All 19 pairs agree. Keep per-test gate releases and lifetime assertions outside it.

`source/tests/Urd.Backend.Tests/hosting/BrowserViewerStreamsTests.cs:85–762` has 19 identical `end.CancelAsync()` then `DrainAsync(…)` pairs. Every call to the private helper at 766 has that prefix. Change it to `CancelAndDrainAsync(CancellationTokenSource end, params Task[] watching)` and await cancellation first. This saves one line per site less two or three extra helper lines. No new lifetime object or task registration needed. Keep socket creation, gate and dialog releases, `finally` blocks, explicit lifecycle assertions, timeout and suppressed cleanup failures in their existing order. Check single viewer, three viewers and reopen after retirement.

### MA8 · Keep polling deadlines in TestAsync · 15–19 test LOC saved

**Alongside.** Consolidate the five matching polling loops when changing test deadlines. Preserve the immediate probe and cancellation semantics; do not absorb custom deadlines.

Under `source/tests/Urd.Backend.Tests`, five local `WaitUntilAsync` implementations already import `support/TestAsync.cs` statically. `execution/{LiveTreeInterruptionTests:388,PausedExecutionRecoveryTests:496,RateLimitSessionExecutionTests:598}.cs` use async predicates; `execution/AgentWaitCycleTests.cs:267` and `hosting/ToolHostCrashTests.cs:165` use synchronous ones. Same `TestTimeout`, immediate first probe and 10 ms cancellation-aware delay. Replace five loops with one async loop and a synchronous overload, then drop `Task.FromResult` at synchronous call sites such as `LiveTreeInterruptionTests.cs:282`. Preserve exceptions and timeouts; don’t fold in `LinuxChatProcessesTests` with its own deadline. Check both predicate types and timeout cleanup.

### FX4 · Share the workspace fixture event-stream setup · 15–20 test LOC saved

**Skip.** A shared fetch override adds coupling for two fixtures. `setIdleFixtureStreamAvailable` has no tracked caller: close/reject/reopen is a fixture capability, not tested behaviour. Revisit if adding a reconnect case.

*Original proposal:*

`source/ui/tests/browser/IdleWorkspaceFixture.tsx:7–47` and `PausedRunFixture.tsx:7–47` duplicate the fake `/api/events`, transcript-watch and open-registration routes, `FixtureTranscript` wiring and snapshot passthrough. Put only that workspace event harness in a test helper; parameterize the initial status (`idle` vs `running`) and return `notify(session, status)` plus `setStreamAvailable`. Keep their global test hooks and `Workspace` mount local: IdleWorkspace must close/reject/reopen a stream, while PausedRun publishes a status change and transcript refresh. Net test-only estimate includes helper and call sites. Later check 503/reconnect behavior and the paused-run refresh; no browser cases should be removed.

### FX5 · Reuse composer fixture state and defaults · 11–15 test LOC and 23–25 mockup LOC saved

**Skip.** Avoid coupling a locked, no-op mockup to an interactive test composer. The local state spread is harmless if already editing that fixture, not a reason to change both.

*Original proposal:*

Under `source/ui/tests`, `browser/ComposerActionsFixture.tsx:90–132` passes all 21 fields of its controlled `State` straight through under the same names. Spread that state first instead, keeping explicit model lookup, activity client and callbacks (20 lines saved). Separately, `mockups/transcript-fold/ChatFrame.tsx:29–31,87–117` duplicates `browser/FixtureComposer.tsx:5–39`, including local text and input state. Allow 5–9 added fixture lines for narrow typed overrides. Replace the mockup’s two hooks and 31-line composer with an 8–10 line fixture call preserving the GPT-5.5 label, locked selection, disabled Send, no-op submission, busy and background flags. Check sizing, browser launcher, held-action gestures and the fold previews.

### BT3 · Start and release a held parent execution once · 10–14 test LOC saved

**Alongside.** Share parent startup and release when changing context tests. The fenced case must still assert failure twice: at settlement and in `support/ExecutionFixture.cs:68–75`, which also checks the admission fence.

Under `source/tests/Urd.Backend.Tests/context`, `StartingContextPreparationTests.cs:324–343` and `StartingResourcePrunerTests.cs:559–581` repeat the same two signals, paused client, execution start, timeout and asynchronous cleanup. Move the latter version to one `RunningParent` fixture with a `StartAsync` factory. Preserve the fenced case at `StartingResourcePrunerTests.cs:165`: only that path expects an `AggregateException` at settlement. Keep release before waiting, disposal and per-scenario catalog and child assertions. Estimate includes a separate file and imports.

### BT4 · Share only the synthetic ChatGPT sign-in step · 8–10 test LOC saved

**Alongside.** There are now seven sign-ins, including `ProviderSessionExecutionTests.cs:821–824`. Share the sequence when editing these tests; retain the pending assertion, fresh identities and completion timeout.

`source/tests/Urd.Backend.Tests/execution/ProviderSessionExecutionTests.cs:223–227,357–360,415–418,502–505,663–666,744–747` repeats the same connection, sign-in, fake callback and completion sequence. Pass the configured manager and fake identity to a local helper returning the connection. Keep the pending-state assertion at 225 and the completion timeout. Leave socket injection, clocks, stalled and healthy streams, diagnostics, cleanup and their assertions separate. About 25 lines become six calls plus a 9–11 line helper.

### BT1 · Remove unreferenced fold-schema teardown · 5 test LOC saved

**Alongside.** Drop the unused teardown when updating the database fixture. Do not touch independent historical schema setup.

`source/tests/Urd.Backend.Tests/support/TemporaryDatabase.cs:115–120` — `RemoveFoldSchema` has no baseline caller; `git grep` finds only its declaration. Its drops of `transcript_folds`, `transcript_fold_positions`, and `execution_runs.working_ms` are not needed by current fixtures, which use narrower schema-removal helpers or direct SQL to preserve the fold data under test. Delete the unused helper, keeping those distinct reconstruction paths intact. Net saving is its five-line body/declaration with no replacement; no scenario or isolation changes. Recheck callers if a later legacy-schema fixture is added.

## Conditional changes

### FX6 · Establish whether the setup preview still regenerates the design images · not counted

**Hold.** Confirm how the screenshots are regenerated first. The prototype may be their only editable source, and deleting it saves no shipped code.

`docs/mockups/setup-sources/SourceIgnorePreview.tsx:66` exports a component with no tracked mount, importer or instructions. But `7f234090` added it alongside revised screenshots, replacing the earlier SVGs. It may be the editable design source. The live UI uses `source/ui/setup/SourceIgnorePicker.tsx:11` from `SetupDialog.tsx:352` and `settings/SourceSettings.tsx:15`; its tests mount that picker, not the prototype. If the preview is still used, document how to render it. Otherwise retire only the TSX after confirming the screenshots suffice. Keep these **159 mockup lines** outside the estimate.

### EX1 · Stop building a fallback title once its prefix is fixed · resource use, not counted

**Hold.** Only failed or cancelled title generation uses this fallback. HTTP submissions are bounded at 128 KiB. Measure allocation pressure before complicating Unicode handling; blank prefixes can still require a full scan.

Under `source/backend/harness/execution`, `SessionExecution.cs:280–299` falls back to the prompt after failed or cancelled title generation. `TitleGenerator.cs:22–44` reserves `prompt.Length`, normalizes every rune and materializes the result before keeping just 30 scalars. Bound the builder and stop at 30 normalized scalars, counting a collapsed space as one. Preserve trailing-space trimming, null for whitespace/control-only prompts and surrogate pairs. A long blank prefix may still require a full scan. Extend `execution/TitleGeneratorTests.cs:24–29` with a space in position 30 and a long unused suffix. This targets temporary allocations, not a measured speedup.

### LG1 · Retire the legacy position-window API only after proving coverage · not counted

**Hold.** Require both an external API decision and independent equivalents for raw offsets, weights and snapshot checks. A projected window is not an interchangeable oracle.

At `3f83415d`, all 75 `Positions` calls to `Summary`, `Locate`, `LocateFraction` and `LocateEntry` are in 14 test files. Under `source/backend/harness/storage/transcript`, `TranscriptProjectionStorage.cs:20–37` instead uses `State`, `AnchorSql`, `Position` and `ReadRows`. About 125–135 production lines could go from `TranscriptPositionReader.cs:10–129,150–154`, `FoldedTranscriptPositionReader.cs:39–46` and the public window types in `source/backend/harness/sessions/transcript/TranscriptPositions.cs:19–26`, retaining those shared pieces. Check external API use first.

This is not a direct substitution. `source/tests/Urd.Backend.Tests/storage/transcript/FoldedTranscriptPositionTests.cs:26–54` distinguishes raw, collapsed and expanded entries; opening a fold does not restore the raw weights. `TranscriptPositionQueryTests.cs:65–102` checks absolute offsets and window edges. Port mixed-fold and writer-snapshot assertions to projected reads where equivalent, retaining an independent expected model. Preserve raw checks, active query-plan assertions and `TranscriptHistoryReader.Read` for descriptors and settlements. Reject the change if this just moves a second reader into tests. Test replacement cost and net savings remain unproven.

### XR3 · Review the parallel tool-draft SSE event · compatibility check, not counted

**Hold.** `SessionEventRoutesTests.cs:205,224` explicitly checks replay of `tool-draft`. The current UI ignoring a callback does not retire that wire contract. Check older clients and frame validation first.

`source/ui/workspace/useSessionEvents.ts:90` creates the only production `SessionEvents` and supplies no `toolDraft` callback. The UI gets drafts via `source/hosting/server/transcript-sync/TranscriptSyncPublisher.cs:315` → `source/ui/sessions/transcript/TranscriptSync.ts:702`. Only retire the parallel event if older and external clients need no such contract. Remove the callback and dispatch in `source/ui/sessions/SessionEvents.ts:62,415–428`, not the `ToolDraft` type. `sessions/transcript/TranscriptProtocol.ts:258` does not validate nested drafts. Transfer the checks at `SessionEvents.ts:668–681` there and require each draft to match its frame’s session.

In `source/hosting/server/SessionEventPage.cs:226`, return on watched drafts rather than falling through to a generic change. Remove draft counters and their allowance in `SessionEventQueue.cs:12–14`; keep non-draft headroom, attention coalescing (`SessionEventHub.cs:68`) and backend draft notifications. Check parser, replay, concurrent drafts, reconnect and terminal removal through transcript frames before retiring event-specific tests.

### FT1 · Remove the unused alternate Chromium global setup · external runner check, not counted

**Hold.** Check for out-of-tree runner use before removing environment handoff. The declared browser suite does not need it, but deletion could break a separate invocation.

`source/ui/tests/support/BrowserSuite.ts:6-20`, `tests/support/ChromiumFixture.ts:6-7`, and `tests/support/ViteBrowserFixture.ts:15-23` — tracked-reference search finds no import, CLI setup option, package script, or documentation invoking `globalSetup`/`globalTeardown`; only this file publishes the two `URD_UI_TEST_*` values. The declared `test:browser` runs `BrowserTests.ts`, which imports `ViteBrowserFixture` and owns its lazy local server/browser hooks directly. Remove the unused setup and its environment-variable branches, unless an out-of-tree runner is intentionally supported (then document and wire that entrypoint). Current declared browser coverage remains unchanged; confirm no external runner before deleting.

## Correctness findings

### UI7 · Stop reporting an edit as loading after the read fails · incorrect status

**Do.** Fix the failed edit read. The controller is gone but the editor still says “Loading message…” next to the error. Keep Save disabled until a complete read.

Under `source/ui/chat/message-editing`, open a user message with text facts (`EditableMessage.tsx:59–65`). If a content request rejects or a page repeats its cursor, `MessageEditing.ts:60–121` sets `error` but leaves `status` at `loading` and removes the read controller. `EditableMessage.tsx:138–155,218–247` then shows **Loading message…** alongside the error with no read in progress. The user can cancel and reopen the editor; the Save retry is unrelated (`chat/Chat.tsx:748–751`). Suppress the loading text on failure. Keep incomplete text read-only, Save disabled and the incomplete draft discarded on reload (`workspace/WorkspaceState.ts:89–97`). Check a failed second page, cancel/reopen and the existing abort case (`tests/chat/message-editing/MessageEditing.test.ts:183–200`).

### MA3 · Enforce the documented raw SQL rule beyond literal strings · bug

**Hold.** Reconcile existing exceptions before tightening the hook. A plain search for `.Scalar(` without a same-line justification finds 17 lines in nine test files, not 17 proven violations. Broadening grep alone would block unrelated edits.

`docs/development/backend.md:209–211` requires a same-line justification for raw `Scalar(...)` in tests. For staged `*Tests.cs` files, `.githooks/pre-commit:13` looks for a double quote immediately after `(`. It would miss the unjustified interpolated call in `source/tests/Urd.Backend.Tests/hosting/ToolCallDisplayRoutesTests.cs:126` and multiline calls such as `execution/ToolExecutionTests.cs:538`. The subsequent secret scan does not validate SQL evidence. Match the call opening independent of argument syntax. First reconcile existing calls with shared readers or justified exceptions, including comments currently on closing lines, so unrelated future edits aren’t blocked. Check staged literal, interpolated, variable and multiline forms, with and without comments.

### PK1 · Relative XDG data paths break Linux default startup · standards mismatch

**Do.** Correct the three Linux default paths together. A relative environment value currently prevents startup or discovery. Keep explicit relative roots invalid and test only disposable profiles.

With an absolute `HOME`, `XDG_DATA_HOME=relative` and no explicit root, `Start.sh:52–55,92` passes a relative profile. `source/hosting/server/ServerOptions.cs:15–16` rejects it and `source/hosting/server/Program.cs:33–39` exits 2. `Host.sh:12,49` exits at its own guard; `source/hosting/server/cli/ProfileCommand.cs:8–18,59–60` gets null and prints usage. The [XDG Base Directory specification, §3](https://specifications.freedesktop.org/basedir-spec/latest/) says to ignore relative environment paths. Apply the existing unset-variable fallback consistently to all three defaults; still reject an explicit relative `--data-root`. Check unset, absolute, relative and isolated cases on disposable profiles. This changes profile selection; review separately, not as a cleanup.

## Coverage and limits

**Complete file coverage within the stated scope, not proof that every issue was found.** The follow-up split the baseline into 45 review groups and 34 excluded files. Reviewers read the numbered contents in each group, including file continuations. A separate check compared the text of all 391 review pages against the Git blobs (ignoring UTF-8 BOM and line endings). Each included path appeared in one group; no missing, duplicated or blocked files. The comparison verifies the material reviewed, not the quality of every judgement.

| Baseline paths, most specific first | Files | Physical lines |
| --- | ---: | ---: |
| `source/backend/` | 493 | 47,201 |
| `source/hosting/` | 97 | 11,040 |
| `source/tests/` | 338 | 59,850 |
| `source/ui/tests/browser/` | 98 | 11,530 |
| `source/ui/tests/mockups/` | 69 | 6,757 |
| Other `source/ui/tests/` | 121 | 19,477 |
| Rest of `source/ui/` | 403 | 55,401 |
| Root and `docs/` Markdown, including historical plans | 32 | 6,417 |
| Remaining paths, including release scripts, build definitions, hooks, VS Code and standalone mockups | 71 | 5,701 |
| **Reviewed** | **1,722** | **223,374** |

The [code inventory used for estimates](#estimated-net-reduction) is narrower: 1,668 files and 216,417 lines. The extra 54 files include prose, embedded skills, configuration, manifests, `source/vendor/fd/{fd.targets,README.md}` and the VS Code SVG. Of **1,756** tracked paths, the **34 excluded** from the line inventory were 14 dependency locks, six third-party `fd` executables, eight raster images/icons, five licenses/notices and one historical pruning CSV. Some screenshots and asset references were checked separately; no visual or binary completeness claim is made.

Reproduce the reviewed path list from the repository root (omit the last pipe and `sha256sum` to see the paths):

```sh
git ls-tree -r --name-only 3f83415d |
  grep -Ev '(\.lock\.json|/package-lock\.json|\.ico|\.png|\.csv|LICENSE|LICENSE\.txt|NOTICES\.txt|/LICENSE-(MIT|APACHE)|/fd(\.exe)?)$' |
  sha256sum
# bdfe4b4877672bbc1f37763112d415881d3a05d840d62fba1d8f908af5cb04c2
```

Cross-checks used repeated blocks, declaration and caller searches, import paths, CSS producers, history and tests. A match or missing reference was a lead, not a verdict:

- Keep framework callbacks such as `ToolHandoffBoundary.tsx:15`, `ITokenCache.StoreTokensAsync` in `McpConnections.cs:222–224` and the registered JSON converter’s `WriteAsPropertyName` in `TranscriptFrameEncoding.cs:11,127–139`. They need no direct application calls.
- Keep `ToolDraftRow.tsx:71`’s dynamically generated added/removed styles and the browser fixtures discovered by `BrowserFixtureServer.ts:23,48–59`. Do not infer dead files from a static import graph alone.
- Keep the schema-36 SQL fixture independent of current schema writers. Conversely, the manual `source/ui/tests/support/transcript-baseline/DatabaseFixture.ts:11–15` requires schema 16 after `TranscriptBaselineRun.ts:67–76` initializes the current database (74 at `DatabaseSchema.cs:7`). As `docs/development/ui.md:561` warns, this cannot supply current performance evidence. Requalify the seed, not just its guard.

The review did not exercise the app, build, run tests or inspect live profiles. It cannot establish rendered parity across states and platforms, absence of dynamic or external callers, runtime correctness or actual savings. The checks in each finding are for implementation. Recheck any post-baseline changes separately.
