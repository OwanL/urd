# Urd maintenance plan

**All 49 findings are closed.** The 13 scheduled fixes, 24 related changes and two fixture cleanups are complete. The ten decisions below include explicit choices to retain compatible behaviour.

| Finding | Decision |
| --- | --- |
| D2 | The compact child row and full meter warn at 70% and become critical at 85%. Missing capacity has no severity. |
| D4 | Hide reasoning effort without an effective model. Keep paused and queued selections distinct. |
| D7 | Direct Send still accepts empty or whitespace-only text. The queue and browser require text or images. |
| D10 | Deduplicate editable choices. Never replay a malformed preparation or submit duplicate choices. If the host already prepared the chat, keep its ID and check live settings on a fresh Send. After possible dispatch, keep exact receipt checks and explicit retries independent of provider settings. |
| MA4 | Retain the public label lookup and its deduplication test. The browser uses projected labels and matching drafts, not a dictionary. |
| MA7 | Keep the public `MessagePreview` record. Remove only the unused internal exception wrapper. |
| LG1 | Retain the public position records and raw reader. Independent tests need absolute offsets, raw versus folded weights, query plans and atomic reads during writes. |
| XR3 | Retain standalone `tool-draft` events. Validate drafts in frames against the same shape and the containing session. |
| FX6 | Keep the editable setup previews and [mounting instructions](../mockups/setup-sources/README.md). |
| FT1 | Keep the optional shared Chromium runner. The standard browser command remains the default. |

**Assembly compatibility (MA4, MA7, LG1).** All four tags from `v0.1.0-preview.1` to `.4` declare `ToolCallLabelSet`, `MessagePreview`, `TranscriptPositionedEntry` and `TranscriptPositionWindow` public. The server references `Urd.Core` directly (`source/hosting/server/Urd.Server.csproj:8`); `scripts/package-target.mjs` publishes a portable application, not a standalone SDK. These are previews, not supported desktop releases (`docs/releases/guide.md:3`). This shows exposure in tagged code, not a support promise or a census of clients. The decisions above preserve those public types.

IDs are stable across revisions. The [original audit and triage](#coverage-and-limits) explain the baseline; `21d42c85` retains the full historical list. The targeted evidence below is from `b256fedc`. The entries below retain the original findings and recommendations as historical context, not current behaviour or open work. Line savings are historical estimates, not targets; do not add them across overlapping proposals. Paths are repository-relative or share the nearest stated directory.

## Duplication and drift

### D1 · Give both composers one visual definition · confirmed drift

**Completed** (`01b7aa10`). Original recommendation: Align the idle glyph and styling for known effort values. Keep the child visibly read-only; it has a model ID, not necessarily a display label. Never invent an effort when none is reported.

Before `8e6160ab`, both composers rendered `IconButton` with `icon="send"` and `class="composer-send"`. That change introduced the main play/stop control but left the child on the paper plane. `f3a4cfcf` then refined model and effort styling for the interactive pickers. At `3f83415d`, the same effort `high` renders as lowercase 11px text after a dot in the main composer, but as `High` at 12px without the separator in the child.

- Main: `source/ui/chat/composer/Composer.tsx:218–267`, `ComposerAction.tsx:67–68,188–195`, `composer.css:86–109,285–324`. Child: `source/ui/chat/subagents/SubagentComposer.tsx:31–70`, `subagent-view.css:14–30`. Both already use `ComposerControls` for overflow and focus transfer.
- Share the idle glyph, disabled appearance and model/effort presentation, not the interactive form. The child deliberately has native disabled controls, static labels, panel focus fallback and its own metrics (`docs/development/ui.md:391–394`). Only the main form should submit, stop work or open pickers.
- Put the shared glyph inside a disabled child button without relying on `IconButton.glyph` (MA1). Keep the SVG fallback and CSS animation in sync; set `data-state="idle"` explicitly because the non-idle selector also matches a missing state. Include native `:disabled` as well as `[aria-disabled="true"]` in the disabled and hover rules.
- Compare both with identical model and effort at wide and narrow widths, and with effort absent. `source/ui/tests/browser/SubagentView.cases.ts:73–104` checks disabled controls, child metrics and overflow focus, not parity with `ChromeControls.browser.ts:163–179`. Keep those checks and add a paired presentation check. If unifying the buttons, retire `.composer-send`.

### D2 · Compare the child’s context warning before and after opening it · policy divergence

**Completed** (`0f551544`). Original question: Should a compact row and the full meter use the same severity? The 75% versus 70%/85% difference is real; no contract establishes which policy to apply.

Under `source/ui/chat`, `transcript/SubagentRow.tsx:386–409` and `composer/SessionIndicators.tsx:58–65,100–108,158` independently derive the token label, usage qualifier and warning level. At a fixed **72%** the parent’s child row is neutral but the opened child composer warns. At **90%** the row warns while the composer is critical. The row uses one 75% cutoff; the composer uses 70% and 85%. See `transcript/tool-calls/subagent-row.css:199–201`, `composer/composer.css:160–165` and `subagents/SubagentComposer.tsx:58–69`.

Share the calculation from usage and capacity, not the popovers or polling. Decide whether the row intentionally has fewer levels. If so, map a shared severity to that compact display explicitly. Compare the same snapshot at each boundary, including estimated, last-measured and missing data. This is a presentation discrepancy, not evidence that either token count is wrong.

### D3 · Keep text composition guards consistent across editors · input guard divergence

**Completed** (`ea25a68b`). Original recommendation: Guard edit Enter and Escape during composition. A local Chromium probe mounted `InlineMessageEditor` with a valid draft and recorded Save and Cancel callbacks. After synthetic `compositionstart`, an unmarked Enter called Save and an unmarked Escape called Cancel. Key code 229 blocked Enter but not Escape. `isComposing` blocked both. Shift+Enter did not save; Enter after `compositionend` did. This reproduces the event-handling gap, not a specific OS input method failure.

Under `source/ui/chat`, `composer/Composer.tsx:172–183,211–216` and `ask-user/QuestionPrompt.tsx:118–134` both track composition start/end and also check `isComposing` and key code 229. `message-editing/EditableMessage.tsx:196–201,224–230` uses only the event checks for Enter and only `isComposing` for Escape. With a valid edit, an Enter between composition start and end that lacks both event markers can reach `save()` where the other fields would ignore it. `source/ui/tests/browser/ChromeControls.browser.ts:227–233` already models that sequence for the main composer.

Use the same composition guard in all three fields, keeping each field’s send, answer, save and cancel actions local. Check Enter, Shift+Enter, Escape and post-composition submission; preserve draft text and avoid submitting twice.

### D4 · Resolve composer model and reasoning choices once · duplicated policy

**Completed** (`689708e0`, `f4f739de`). Original question: Should either composer show effort when no model is selected? A disabled picker is not proof either fallback is wrong. Paused and frozen selections must remain distinct.

`source/ui/workspace/NewChat.tsx:82–92,160–178` and `source/ui/chat/Chat.tsx:590–603,906–917,990–995` both build the model key, search the catalog, check API identity, select reasoning options, apply the Copilot fallback and wire model changes. They differ when there is no selection: New chat supplies no efforts; an existing chat with no selection and no unavailable-provider flag falls back to the legacy effort list. With providers present, `chat/composer/Composer.tsx:248–259` can then show a disabled effort picker without a model.

Extract one pure presentation function taking the effective selection, catalog and whether to offer reasoning. Decide the no-selection display once. Keep saved, queued, paused and unavailable selection rules in their owners: a paused run can still show its original model. Check a missing model, an empty advertised list, a changed API on the same connection, and the paused-provider case. Do not fold the read-only child into selection logic.

### D6 · Test the Send path the composer actually uses · retired UI paths still under test

**Completed** (`0c607b1e`, `f6c6861b`). Original recommendation: Cover existing-chat enqueue first, especially a failed journal write, deferred images and uncertain retry. The browser test checks a successful journal write, not those failures. Keep first Send and receipt recovery. Correct the stale browser resend claim at `docs/development/server.md:742–744`.

**Observed with `WorkspaceCommandsFixture` and a fake client:** `setWritable(false)` on an idle enqueue left the draft and queue error, cleared `pendingPrompt` and `queueStart`, and called neither the journal callback nor the client. With writable storage, two captured image IDs reached the client in order; nine IDs or one with a text-only model did not. These are behaviours to preserve, not evidence of a queue bug. This probe bypassed upload timing and the browser button.

In `source/ui`, `a36cb63a` switched existing chats from direct Send to the prompt queue, including when idle. `chat/Chat.tsx:372–380,524–539,920,951–971` passes `canQueue` as the composer’s `canSend` prop, then calls `enqueuePrompt`, not `WorkspaceCommands.send`. Earlier, `d9f29b9a` removed the not-sent input panel that called `resendNotSent`. Only tests still consume either command or the `ChatStatus.canSend` and `canResendNotSent` results.

This matters more than the size of the code. `tests/chat/ChatStatus.test.ts:396–408` says an admission fence blocks direct Send. `tests/workspace/WorkspacePromptQueue.test.ts:20–44` correctly accepts a queued prompt during fenced Stop drain. Making those gates agree would break queueing. Assertions on the old flags do not protect the current button. One browser test does cover the live path: `tests/browser/WorkspaceMembership.browser.ts:224–251` presses Enter and checks the queue journal against the outgoing POST.

Use this map before retiring any assertions. Test files are relative to `source/ui/tests/workspace` unless otherwise noted; production paths are relative to `source/ui`.

| Existing coverage | Live path and remaining checks |
| --- | --- |
| `ImageSubmissionLimit.test.ts:12–30`, `WorkspaceCommandsSend.test.ts:71–178` | `WorkspacePromptQueue.test.ts:46–80` checks one captured upload and newer edits. Exercise ordered multiple images, the ninth-image rejection, a text-only model and a selection change during upload through `chat/ChatStatus.ts:46–67` and `workspace/PromptQueueCommands.ts:37–86`. Check `pendingPrompt`, not just `pending`. |
| `WorkspaceCommandsSend.test.ts:179–198` | Force the actual enqueue journal write to fail (`WorkspaceCommandsFixture.ts:84–89,98–113`). Expect no POST, a retained draft, a queue error and no pending prompt or matching start. Direct Send instead expects an uncertain in-memory journal. The failed **Resume** write at `WorkspacePromptQueue.test.ts:277` is a different operation. |
| `WorkspaceCommandsCompaction.test.ts:137–199`, `WorkspaceCommandsProviders.test.ts:15–35` and the status flags | Check admission and deferred dispatch separately in `chat/Chat.tsx:369–380,546–575,951–971`. Preserve Continue and compaction assertions; waiting for a settings write is not the same as rejecting the prompt. |
| `SubmissionRejection.test.ts:15–73`, `SubmissionRejectionAdditional.test.ts:6–22`, `WorkspaceCommandsSend.test.ts:200–271` | Separate first refusal, uncertain retry and an already accepted receipt. `WorkspacePromptQueue.test.ts:82–116` checks both 500/reload outcomes and exact replay. Keep direct receipt tests too. New chat calls `NewChatDraft.send`, **not** `WorkspaceCommands.send` (`workspace/WorkspaceNewChat.tsx:100`, `workspace/NewChatDraft.ts:456`); see `NewChatDraft.test.ts:125–183,271–310,386–404`. |
| `WorkspaceCommandsSend.test.ts:272–401` | A fresh not-sent resend ID is **not** an exact-ID retry. Decide whether to retain this command separately. Keep the read API (`docs/development/server.md:387`), but correct lines 742–744: the browser no longer offers this action (`docs/development/ui.md:592–593`). Only a test calls `getNotSent` (`sessions/SessionClient.ts:236`). |

Review `chat/ChatStatus.ts:38,41,127–151,185–186`, `chat/ChatCommands.ts:136–143`, `workspace/WorkspaceCommands.ts:73–76,346–356,468–475` and `workspace/SubmissionCommands.ts:67–126,194–238` together. These span **165 gross lines**, not a net saving. Keep journal reads, `preserveDraft`, exact-ID retry and receipt reconciliation (`chat/Chat.tsx:757–758`, `chat/ChatState.ts:300–305,612`, `workspace/SubmissionCommands.ts:374–428`). Do not infer that the server API is dead.

### D7 · Decide whether direct Send permits blank user messages · API contract difference

**Completed** (`ef6d0538`). Original question: Should the public direct-Send route accept blank text without images? Neither UI path sends one, and the storage test deliberately covers zero-text weight.

An otherwise valid new `POST /api/sessions/{sessionId}/message-submissions` with `text: " "` and no images can obtain an accepted receipt and start work in an idle, accepting session at the current revision. The route rejects null, not blank text (`source/hosting/server/SessionRoutes.cs:40–42,175–189`). Under `source/backend/harness`, `sessions/inputs/SessionInputs.cs:286–312` calls `storage/messages/SessionInputStorage.cs:17–36`. `UserMessageStorage.cs:38–51,65–99,189–196,249–284` checks UTF-8 and attachments but does not require content. By contrast, `PromptQueueStorage.cs:36–39`, `MessageEditStorage.cs:91–92` and the actual first-send UI (`source/ui/workspace/NewChatDraft.ts:221–230`) require text or images.

This is not a demonstrated UI bug. Under `source/tests/Urd.Backend.Tests`, `hosting/SubmissionRoutesTests.cs:53–54` explicitly tests blank rejection only on the queue, and `storage/transcript/TranscriptPositionWriterTests.cs:19–27` **relies on** admitting an empty input to check position weight. Confirm the intended public contract before tightening it. If changed, apply the rule to new human submissions after checking retained receipts; keep exact replay, image-only input, internal context and zero-text position coverage. Otherwise document the difference and test both routes.

### D8 · Test model-bucket readiness where setup uses it · stale test target

**Completed** (`4829aaf9`). Original recommendation: Test the setup gate with missing preferences and each bucket empty. The test and `docs/development/ui.md:113–114` still describe a removed empty-chat notice. Replace the stale assertion and wording; do not introduce a helper solely to make the test easier.

Under `source/ui`, `tests/preferences/ModelBucketSelection.test.ts:38–45` claims to check an empty-chat notice. `afbb1ee0` removed that caller. Only the test uses `missingModelBuckets` (`preferences/ModelBucketSelection.ts:48–53`); changing it cannot break the actual setup gate. `setup/SetupDialog.tsx:42,307–312` checks three nonempty buckets independently, and `settings/ModelPreferencesSettings.tsx:20,212,329,359` lists the same keys. Share the ordered keys and test the readiness predicate setup actually calls. Keep missing preferences blocked, each empty-bucket case, all assigned, the separate `describeBucket` assertion and server validation. Do not restore the old notice just to satisfy the test name.

### D9 · Exercise the two mismatched handoffs already in the fixture · untested branches

**Completed** (`45d27bd5`). Original recommendation: Use both existing mismatch buttons. Each isolates a different condition that stops the wrong command appearing on a row; the unrelated-row assertion can pass with either guard missing.

`source/ui/chat/transcript/TranscriptRows.tsx:64–78,90` borrows a draft label only when entry, execution, request, call and tool name all match. Under `source/ui/tests/browser`, `BashStreaming.browser.ts:39–61` checks a match and an unrelated row that differs in several fields. That would not catch dropping just the request or execution comparison. `BashStreamingFixture.tsx:37–62,184–199,216–225` already has buttons that change just one ID on a promoted draft. Neither is exercised. Start each case separately, wait for the applied promotion and assert the open, unlabeled `entry` did not inherit the command. Keep the positive match. The fixture’s `?write` draft is not a matching control: the durable row still says `bash`.

### D10 · Check the provider set restored for first Send · malformed saved state

**Completed** (`11818592`, `f103420e`, `79d76b40`). Original question: How should a malformed provider list be repaired before a new Send without locking out receipt recovery? In a local `NewChatDraft` probe with a fake client, reloading a confirmed `preparing` attempt and invoking Retry sent without updating `[A,B]` for requested `[A,A]`. Reordering to `[B,A]` correctly skipped the write; `[A]`, `null` and `[]` each caused a write. With the same duplicate list in `submitting`, Check recovered a matching accepted receipt without a second Send. Rejecting the whole journal at load would block that check (`NewChatDraft.ts:270–317,511–526`).

Under `source/ui/workspace`, `NewChatState.ts:49–78,85–103` checks image ID uniqueness but accepts duplicate provider IDs, including in preparation and attempt settings. `WorkspaceNewChat.tsx:49–53,100` passes these through. With a confirmed preparation, `NewChatDraft.ts:382–387,437–444,558–565` treats existing `[A,B]` and requested `[A,A]` as equal: both lists have two items and each requested ID appears in the existing set. That skips the update. Fresh preparation instead rejects duplicates (`source/backend/harness/sessions/SessionManager.Preparation.cs:12`, `preferences/PreferenceManager.cs:226–235`).

This needs malformed saved state; the normal toggle avoids duplicates (`source/ui/providers/subagents/SubagentProviderSelection.ts:8–17`). Validate uniqueness before comparing or sending. Do not silently widen a selection to `null` (all connected), conflate it with `[]` (none), discard an uncertain journal or rewrite its frozen request. Check duplicates, order-only changes and both empty cases.

### D11 · Document the live pending-message preview · missing HTTP contract

**Completed** (`669a38d5`). Original recommendation: Document the preview endpoint alongside receipts. A caller must distinguish missing preview (404) from missing receipt (200 with `null`); no endpoint change.

`docs/development/server.md:356–357` lists the submission and receipt but not `GET /api/sessions/{sessionId}/message-submissions/{submissionId}/presentation`. `source/ui/chat/transcript/ClaimedUserMessage.tsx:23–41` requests it through `sessions/SessionClient.ts:433–440`. Document the bounded Markdown, images and truncation flag, not a second authoritative transcript. A missing receipt returns JSON `null`. The preview returns 404 for both missing and refused submissions. See `source/hosting/server/SessionRoutes.cs:43–46,312–330`, `source/backend/harness/sessions/inputs/UserMessagePresentation.cs:7–33` and `source/tests/Urd.Backend.Tests/hosting/SessionRoutesTests.cs:25–56`. No route change needed.

### D12 · Record the 73 → 74 fold-position rebuild · missing migration note

**Completed** (`669a38d5`). Original recommendation: Record the selective schema-74 rebuild and recovery coverage. Otherwise the guide omits why some position versions advance. No new migration.

`docs/development/backend.md:7–17` starts its recent migration notes at 73. `source/backend/harness/storage/DatabaseSchema.cs:7,435` already upgrades to 74. `transcript/TranscriptFoldPositions.cs:61–80` rebuilds fold positions and advances `position_version` for sessions with agent questions inside current-history folds. Document that selective invalidation and point to `source/tests/Urd.Backend.Tests/storage/transcript/TranscriptFoldPositionMigrationTests.cs:120–168` for failure recovery. This is a gap in the guide, not a missing migration or a reason to bump the schema.

### D13 · Check the same runtime files in local packages and releases · validation gap

**Completed** (`37a699ce`). Original recommendation: Align local build validation only. Both package wrappers already use `scripts/package.mjs` → `package-target.mjs:58–61`. Under `scripts`, Windows `portable.ps1:44–52` omits `e_sqlite3.dll`, `libSkiaSharp.dll` and `agent-bin/urd`. Unix `build.sh:42–47` checks the CLI but omits `Urd.Server.dll`, `Urd.Server.runtimeconfig.json` and `.playwright/package/browsers.json`.

Check these files before staging. Preserve executable checks, target-specific paths, VSIX packaging and archive formats. Use missing-file cases alongside `package-target.test.mjs:8–11,34–37`. This is inconsistent validation, not evidence of incomplete packages.

## Remove unreachable or obsolete code

### MA2 · Delete selectors for the former transcript row wrappers · 55–62 LOC saved

**Completed** (`97979d29`). Original recommendation: Remove only the obsolete app selectors. The wrappers are gone, but `.agent-exchange`, `.subagent-preview` and the independent mockup selector at `source/ui/tests/mockups/work-studies/sidecar.css:229` must stay.

Under `source/ui/chat`, `transcript/BlockContent.tsx:96,219` renders `.transcript-block-content`; neither current wrappers nor dynamically assigned classes create `.transcript-entry`, `.transcript-tool-entry`, `.agent-exchange-entry` or `.transcript-work-content`. Remove the orphan rules in `message-editing/message-editing.css:29`, `transcript/work-disclosure.css:41–54` and `transcript/tool-calls/{agent-exchange.css:5–22,tool-row.css:347–353,subagent-row.css:1–9}`. `transcript/SubagentRow.tsx:266,334` uses a title and preview, not `.subagent-preview-toggle`; trim just that selector at lines 120, 125, 136 and its disabled rule at 295. Keep shared focus rules and dynamically generated draft styles. Check folded work, adjacent exchanges and keyboard focus.

### PR2 · Remove the disconnected socket opener and its private wrapper · 40–41 LOC saved

**Completed** (`e238745e`). Original recommendation: Remove the unreferenced real socket opener and its ownership wrapper. Production deliberately uses HTTPS. Keeping a second real connection path suggests support that no production caller provides. Keep the injected test adapter.

Under `source/backend/harness/providers`, `ProviderManager.cs:36–44` deliberately uses HTTPS; `ee6cc3a8` removed the production method-group binding. No baseline caller or test uses `openai/ChatGptSocketRun.cs:30–45` (`ConnectAsync`). Its only `OwnedSocket` construction is at 39, so the private forwarding class at 184–207 also goes. Keep `OpenTurnAsync`, injected sockets, continuation, recovery and tests: `openai/OpenAIInferenceClient.cs:114` still exercises the adapter when supplied a connector. Check HTTPS inference and the scripted socket suite; this is not a proposal to retire a transport contract.

### MA4 · Review the old tool-label dictionary separately from projected rows

**Completed** (`c75ea03b`). Original question: Is the public `ToolCallLabelSet.CreateLookup` contract still supported? The prior route consumer is gone (`6e2da2e3`). Keep the lookup and its deduplication test if supported. Retiring the private UI lookup need not depend on the assembly decision.

`source/backend/transcript-projection/TranscriptWindowBuilder.cs:100,147–152` creates per-row labels. `source/ui/chat/transcript/BlockContent.tsx:242–263` uses those labels or a matching nonempty draft title. Only tests call the old dictionary helpers. Before deleting either:

- `source/tests/Urd.Backend.Tests/tool-call-display/ToolCallLabelsTests.cs:295–312` asserts a single entry per request/call, title and absolute path. `transcript-projection/TranscriptProjectionTests.cs:239–250` checks only the `fake` title. Project `read` with a relative path and assert matching start and completion titles and resolved paths. This preserves row behaviour, not dictionary deduplication.
- Replace the dictionary assertion in `source/ui/tests/chat/transcript/tool-calls/ToolRowPresentation.test.ts:101` with row-label and missing-label coverage, including the draft precedence cases in D9. Remove only `source/ui/chat/transcript/tool-calls/ToolRowPresentation.ts:38–47` and, if approved, `source/backend/tool-call-display/ToolCallLabelSet.cs`. Keep formatting tests and the wire shape.

### MA5 · Drop unused scroll and blob helpers · 22–24 LOC saved

**Completed** (`ec18915a`). Original recommendation: Remove the two unused UI exports without waiting for CH1. The live image loader has its own read path; `StoredUserImage.tsx:120` needs the refresh helper, not scroll adjustment.

Under `source/ui`, neither `chat/TranscriptWarmth.ts:59` (`adjustTranscriptWarmthScroll`) nor `http/Requests.ts:20` (`requestBlob`) has any importer, direct call or string-key reference in the tracked tree. The former is the sole caller of the private viewport class’s `adjustScroll` at 114; keep `refreshTranscriptWarmth` and normal scroll tracking. The latter is the only caller overriding `request`’s Accept header: keep `application/json` directly for both remaining callers. `chat/transcript/TranscriptImageLoading.ts:237` independently handles the image read, retry and type checks. Check scrolling, media and JSON/204 requests.

### MA7 · Review the public preview record separately from the internal exception helper

**Completed** (`6441c2a6`). Original question: Can the public `MessagePreview` record be retired? Slim snapshots replaced the old preview path (`315b5d2f`). In `source/backend/harness`, `sessions/state/SessionState.cs:21` has a first-user string and pending inputs. No tracked construction, reference or serializer registration for the record remains. If approved, drop the record and its execution import in `sessions/transcript/Messages.cs:12–17`, not the content cursor/page used by `SessionTranscriptRoutes.cs:85`.

Independently, remove the uncalled internal `IsContextWindowExceeded(ClientResultException)` wrapper at `providers/ProviderOperationException.cs:235` during provider cleanup. Keep `IsContextWindowExceededCode`: `FromProviderError` already reads the details once and checks that predicate. Check snapshot/content contracts and overflow classification separately.

### SE1 · Require the execution timer for tool tracking · 6–8 LOC saved

**Completed** (`5f6f652b`). Original recommendation: Make the timer required at the existing construction site. Remove the fallback counter, not the cancellation registry. Do not extend the change to every nullable `WorkingTime` read.

`source/backend/harness/execution/SessionToolExecution.cs:21-28,45,152-159,199-203` and `source/backend/harness/execution/SessionExecution.cs:56-59` — the nullable timer and `runningBackgroundTools` fallback duplicate the timer’s own background-call map. The sole tracked construction creates `WorkingTime` unconditionally and passes it, so require the timer and use its `HasBackgroundTools`, `StartBackground` and `FinishBackground` directly. Keep `PendingToolCalls`: it owns cancellation and joins, unlike timing. The estimate removes the fallback field and conditional branches without replacement code. Before implementation, recheck tests or reflective construction beyond tracked callers.

### MA10 · Remove the obsolete provider group heading selector · 5 LOC saved

**Completed** (`492b0e98`). Original recommendation: Drop the stale heading selector next time provider styles change. The shared action layout is still active.

`source/ui/providers/settings/provider-settings.css:84–95` groups `.provider-settings-group-heading` with `.provider-settings-actions`, then separately justifies the heading. No tracked component or dynamic class builder emits that heading class. `ProviderChooser.tsx:86` and `ProviderBucketSuggestions.tsx:32` use a plain `h4` in `.provider-settings-group`. Drop the heading branch and its standalone rule, not the shared action layout. Check the unfinished and suggested-provider groups and their action rows.

### MA14 · Remove the former Reveal menu’s client method · 4 LOC saved

**Completed** (`bc42c43c`). Original recommendation: Remove the unused browser wrapper on the next client edit. The documented Windows HTTP operation is a separate contract.

`f5365924` removed the tool menu’s call to `client.revealPath`. The private UI package has no remaining reference to `source/ui/sessions/SessionClient.ts:266–269`, including tests. Remove only that method and its separator; `requestEmpty` still has callers at 391 and 400. Keep `source/hosting/server/FileRoutes.cs:8–14,68–79`, the documented Windows operation (`docs/development/server.md:512`) and `ToolCallDisplayRoutesTests.cs:233–238`. A vanished menu does not retire an HTTP endpoint.

## Consolidate duplicated production code

### CH1 · Share transcript and image geometry without sharing scroll history

**Completed** (`11c4999e`, `842e0391`). Original recommendation: Share geometry, not scroll history. In a temporary Node probe, detaching the last image observer reset its direction. On remount, an image 200 px ahead was **retained** while the still-live warmth observer reported **warm**. Sharing that observer would start image work earlier. Keep independent lifetimes, direction and cleanup. Do not merge request or decode budgets.

The probe imported `observeTranscriptWarmth` and `observeImage` from `source/ui/chat/TranscriptWarmth.ts:32–163` and `transcript/TranscriptImageLoading.ts:340–432`. With matching scroll history they agreed on both sides of the viewport:

| Distance from viewport | Image / warmth |
| --- | --- |
| 143, 144, 145 px at rest with no direction or against travel | near / warm through 144; retained at 145 |
| 319, 320, 321 px ahead | near / warm through 320; retained at 321 |
| 447, 448, 449 px either side | retained at 447; outside from 448 |

At 200 px, reversing direction switched the extended lead on the next measurement. Zero viewport height suppressed callbacks until reveal. A non-intersecting departure at 448 px produced outside, then waited for re-entry. Turn these into regression cases before refactoring. The probe controlled geometry, observers and animation frames; verify browser layout and timing separately. No speedup is assumed.

### XR1 · Bind simple preference updates once on each side · 48–65 LOC saved

**Completed** (`0b48c109`). Original recommendation: Share the six identical read/check/update/respond steps when adding a preference. Keep specialized validators explicit; a client helper need not be coupled to the server refactor.

`source/hosting/server/PreferencesRoutes.cs:20–28,57–127` repeats POST registration, abortable JSON read, null check, manager call and `Read()` for six straightforward setters (compaction, choice, bucket, depth, providers, protected items). Replace those handlers with a local `MapUpdate<T>(path, Action<T>)` capturing the group and manager. Keep typed request records, filters and fallback-aware `Read()` (`source/backend/harness/preferences/PreferenceManager.cs:15`). Reject a null body, not every null field: `ConnectionIds` is required but nullable (`PreferencesRoutes.cs:198`, `PreferenceManager.cs:146`). Leave special guards, warming and source operations explicit. In `source/ui/preferences/PreferencesClient.ts:139–225` use a private `post(path, body): Promise<Preferences>` behind existing methods, preserving hidden-model projection. Roughly 36–43 server lines plus 12–22 client lines net. Check missing/null fields, strict numbers and response defaults.

### MA1 · Put four viewer glyphs in the shared icon set · 40–44 LOC saved

**Completed** (`8d90009b`). Original recommendation: Move viewer glyphs into the existing icon set when editing those controls. This removes a second renderer. Retain the four-name restriction where viewer controls select a glyph; role tests alone cannot verify its shape.

Under `source/ui`, `chat/browser/BrowserIcon.tsx:11` duplicates the SVG renderer in `controls/Icon.tsx:88` down to its accessibility attributes. `BrowserIconButton.tsx:14` wraps `IconButton` and is its only `glyph` caller. Add the four names and paths to `Icon`, use `IconButton` directly at `BrowserWindow.tsx:135` and `SavedLogin.tsx:118`, and drop the `glyph` alternative in `controls/IconButton.tsx:16`. Two files (~52 lines) disappear for eight added entries. Keep labels, button classes, tooltips and the restore/maximize switch. Check the viewer controls in both window states.

### MA11 · Give prepass status icons one SVG frame · 28–35 LOC saved

**Completed** (`143f2b41`). Original recommendation: Use one local SVG frame when changing prepass moods. The shared frame can prevent accessibility drift; geometry and animation stay local.

`source/ui/chat/prepass/PrepassRows.tsx:237–300` repeats nearly identical SVG markup four times in `RowStatusMood`. Render one local 16×16 SVG, choose its contents with a short switch on the five moods from `PrepassPresentation.ts:12`, keeping the warning stroke at 1.7 and the others at 1.8. Preserve both warning paths, the running class, the two different dash patterns and `aria-hidden`. This replaces ~64 lines with ~29–36, without folding a special-purpose spinner into the shared 24×24 icon library. Check all five moods, including the reduced-motion rule in `response-status.css:239`.

### UI5 · Share the accessible Background call indicator · 11–15 LOC saved

**Completed** (`7a56106d`). Original recommendation: Keep one accessible label and icon for background work when touching these rows. Visibility, sizing and placement belong to each surface.

Under `source/ui/chat`, `composer/ActivityRows.tsx:129–138`, `transcript/SubagentRow.tsx:306–315` and `transcript/tool-calls/ToolRow.tsx:270–279` repeat the same icon, `role="img"`, label and title. Share a small `BackgroundCallIcon` accepting the class name. Keep visibility at the call sites, including the completion exclusion at `ToolRow.tsx:182`. Preserve the activity grid’s 13px icon, the transcript’s 14px icon before the time and the narrow subagent rule hiding it (`subagent-row.css:344–346`). Replace 30 lines with 15–19 including imports and calls. Check `source/ui/tests/browser/TranscriptToolRows.cases.ts:30–37`, `SubagentTitle.browser.ts:183–208` and nested Activity rows.

### UI6 · Share the optional-read 404 policy · 9–13 LOC saved

**Completed** (`bc42c43c`). Original recommendation: Use a named, opt-in 404 handler for the four optional reads. Queue-receipt tests expect `null` but close must still reject 404. Keep malformed successes and timeouts distinct.

`source/ui/sessions/SessionClient.ts:87–98,199–204,258–263,377–387` repeats four identical error decisions. Use a local rejection handler that returns `null` only for `RequestError` 404 and rethrows everything else. Opt in on those four reads only; keep typed results, signals and the prompt receipt deadline. Validate successful preparation responses **before** mapping failures so a 200 with JSON `null` still fails `checkPreparationReceipt` at 569. Check 404, other failures, malformed success and cancellation. Do not change the transport default: `tests/sessions/SessionClient.test.ts:80–109` requires close to reject 404. Estimate allows for the handler and typed call sites.

### UI3 · Render model identity once for visible and hidden results · 7–9 LOC saved

**Completed** (`492b0e98`). Original recommendation: Share the identity and ID-only search display when editing the picker. A visible option and a hidden button must retain different keyboard and selection semantics.

`source/ui/providers/models/ModelPicker.tsx:324–328,344–351,520–526,543–556` repeats the ID-only search match, checkmark, model label, optional ID and provider. Move just these contents into a local `rowContents(model)` fragment and use an expression for the hidden results map. Keep the outer listbox option and hidden button distinct: selected versus pressed, active-row refs, focus, details and context actions differ. About 32 lines become 23–25 including both calls. Check ID-only and label matches in both groups, including unhide and restored focus (`source/ui/tests/browser/ModelPicker.cases.ts:82–128`).

### WS1 · Reuse the existing validation and error helpers · 4–5 LOC saved

**Completed** (`c5d4f3d2`). Original recommendation: Reuse the two existing helpers where their fallback behaviour matches. Do not create another validation module or change saved-state acceptance.

`source/ui/workspace/WorkspacePersistence.ts:1,188–190` defines `isRecord` with the same non-null, non-array object check as `chat/ChatState.ts:341–343`; it already imports `isUserImage` from that module, so reuse the guard and remove the local copy. `source/ui/sessions/SessionEvents.ts:708–710` likewise duplicates `http/ErrorMessages.ts:5–8`; its three call sites (212, 557, 655) use the same one-argument formatting. Keep draft-field/version validation and event error handling intact. Net estimate includes the new `SessionEvents` import. Later, grep for remaining duplicate definitions and confirm non-Error fallbacks match.

### UI2 · Reuse the shared request-error formatter in preferences · 2 LOC saved

**Completed** (`0b48c109`). Original recommendation: Delegate HTTP errors to the existing formatter on the next preferences edit. The request constructor supplies the same fallback; unrelated failures still need preference-specific wording.

`source/ui/preferences/usePreferences.ts:313–318` duplicates the `RequestError` body extraction and HTTP fallback already implemented by `requestErrorDescription` in `source/ui/http/ErrorMessages.ts:11–18` (also used in `build-management/useBuilds.ts:322` and `mcp/McpSettingsController.ts:186`). Keep the preference-specific fallback for non-`RequestError` causes, but delegate HTTP formatting to the shared helper. `RequestError.ts:7` constructs the same HTTP fallback; both use a nonblank `body.error` string when present. The six-line local implementation becomes a three-line wrapper, offset by one import: about 2 net LOC. Check server error envelopes and generic failures.

## Readability and data flow

### MA12 · Stop fabricating a session snapshot for a child view · neutral to 5 LOC added

**Completed** (`dc9c0fd3`). Original recommendation: The visible live child polls every second (`SubagentView.tsx:29,77`). Avoiding dummy snapshots and unrelated background-tool reads is worthwhile when changing metrics. Reuse the live fence calculation.

Under `source/backend/harness/sessions`, `SessionBase.cs:530–544` fills a `SessionSnapshot` with dummy arguments just to call `SessionStatus.WithLiveState`, which copies it and computes unused background-tool and retry fields. Give `state/SessionStatus.cs:40–82` a small `WithLiveSubagentView` using the existing `LiveState` and `ReadWorkingTime` directly. Preserve `paused: false` (the dummy snapshot has empty pauses), ownership, revision and stopping checks. Share the estimate-or-stored choice with `WithLiveMetrics` and the snapshot at `SessionBase.cs:284`, not the different compaction eligibility check. Keep the child lock and retained-child fallback in `SessionManager.Transcript.cs:77–80`. Compare fenced, stopping, compacting and retained views. Worth a few lines to remove two unnecessary snapshot objects per live poll.

### XR2 · Stop threading working directories through transcript route callbacks · neutral

**Completed** (`0b48c109`). Original recommendation: Narrow the HTTP callback on the next route change. All six ignore the directory; the core return value is independently tested and should stay.

`source/hosting/server/SessionTranscriptRoutes.cs:38–44` deconstructs `GetTranscriptAsync` solely to forward both values; every callback discards the directory (lines 21, 54, 67, 86, plus adjacent `SessionPrepassRoutes.cs:29` and `SessionUserImageRoutes.cs:17`). Change the delegate to `Func<SessionTranscript, Task<IResult>>`, pass only the result’s `Transcript`, and take one argument everywhere. Keep `source/backend/harness/sessions/SessionManager.Transcript.cs:7` returning both: `source/tests/Urd.Backend.Tests/sessions/agents/SubagentRunTests.cs:82,118` explicitly verifies directory resolution for live and retained children. This narrows the HTTP adapter without weakening that contract. Check all six routes including retained-child reads.

## Tests and mockups

### FX1 · Share the streaming and handoff transcript seed · 35–44 test LOC saved

**Completed** (`115ce7c2`, `f4f739de`). Original recommendation: Extract only the identical seed records if they impede a future fixture change. The two fixtures model different handoffs; do not combine their controls or transitions.

`source/ui/tests/browser/BashStreamingFixture.tsx:85–118,152–177` and `ToolHandoffFixture.tsx:62–95,105–129` independently construct the same prompt row/Markdown block and tail `TranscriptWindow` metadata. Put those exact shared records plus a small window builder in a data-only browser-fixture helper; pass each fixture's rows, blocks and position version. Keep their tool-row builders and stage controls separate: Bash exercises chunking, label mismatches and closure; handoff exercises movement, reduced motion and simultaneous promotions. Keep Bash’s label-dependent block stamp, but drop the redundant inner `closed-labeled` check at 129–132. Allow for new imports and builder calls. Later check the seed stays first and both fixtures retain their distinct transitions.

### FX2 · Reuse the synthetic text-history records · 34–42 test LOC saved

**Completed** (`115ce7c2`). Original recommendation: Share the text records at the next transcript schema change. Row revisions and append behaviour are part of what these tests exercise.

`source/ui/tests/browser/TranscriptViewportFixture.tsx:13–69` and `UserQuestionsFixture.tsx:26–83` duplicate the text `TranscriptRow`/Markdown `TranscriptBlock` construction and identical window envelope. Add narrow `textRowAndBlock(index, text, rowRevision)` and `textWindow(count, rows, blocks)` helpers, rather than merging fixture components. Keep TranscriptViewport’s 320 precomputed revision-1 rows and slice-on-append behavior, and pass `count` as the row revision for UserQuestions; its counts and message text remain fixture-specific. Estimated net test-only reduction includes helpers and call sites, with no assertions or scenarios removed. Later check append anchors and question paging/older-history cases.

### FT2 · Reuse the command client contract in tests · 34–37 test LOC saved

**Completed** (`b08df468`). Original recommendation: With D6, use the existing client type or derive it from the constructor instead of copying the same 17 members twice. Keep throwing defaults so unexpected calls still fail the tests.

`source/ui/tests/workspace/WorkspaceCommandsFixture.ts:118–140,189–208` repeats the same 17-member `Pick<SessionClient, …>` for `commands` and `emptyClient`. `source/ui/workspace/WorkspaceCommands.ts:104–122,150` already names exactly those 15 methods plus the two from `PromptQueueClient`. Export that existing `WorkspaceCommandClient` type and import it in the fixture instead of declaring a third list. Keep `SessionClient` for individual method signatures and retain the throwing defaults that catch unexpected calls. Check the fixture against the real constructor after replacing both lists; no runtime change.

### MA6 · Remove unused test fixtures and an orphan mockup helper · 27–30 test LOC and 52 mockup LOC saved

**Completed** (`115ce7c2`). Original recommendation: Remove the unreferenced fixture exports and unmounted fold helper with fixture cleanup. Do not trim active frame assertions or the demo entry point.

Under `source/ui/tests`, `sessions/SessionClientFixtures.ts:104–116` exports unused `promptRef` and `positionSummary`. `browser/TranscriptFrames.ts:187` exports `assertStableAnchor` but no test invokes it. Remove those declarations and any now-unused type imports; keep `assertStableRows`, frame recording and marker readers. Separately, `mockups/session-fold/main.tsx` mounts `mountFoldPreview` without ever importing `holdWorkPosition.ts`. Its 52-line observer helper has no tracked consumer or registration side effect. Delete just that file. Browser discovery loads `*.browser.ts`, not arbitrary helpers (`support/BrowserTests.ts:14`). Check type resolution and the fold demo. No executed assertions removed.

### FT3 · Reuse the existing deferred test helper · 20–25 test LOC saved

**Completed** (`b08df468`). Original recommendation: Share deferred promises on the next fixture edit. Reject support is reusable; the longer SSE flush has different timing and must remain separate.

`source/ui/tests/support/Deferred.ts:1-7` already provides the shared resolver-only primitive, while `tests/mcp/McpSettingsFixtures.ts:19-31`, `tests/providers/settings/ProviderSettingsFixtures.ts:36-48`, and `tests/workspace/WorkspaceCommandsFixture.ts:242-250` each reimplement deferred promises with rejection; MCP and provider fixtures also duplicate the same one-turn `setImmediate` flush. Extend the support helper to expose `reject` and a one-turn flush, then re-export the needed helpers from the three fixtures to preserve their existing callers. Keep `SessionEventFixtures.flush()`'s intentional eight-turn SSE drain separate. Test-only refactor, with scenarios and assertions unchanged; net savings should be about 20–25 LOC including the added shared helper.

### DX1 · Combine viewer cancellation with the existing drain helper · 16–17 test LOC saved

**Completed** (`fc040e61`). Original recommendation: Make cancellation before draining explicit in one helper when updating viewer tests. All 19 pairs agree. Keep per-test gate releases and lifetime assertions outside it.

`source/tests/Urd.Backend.Tests/hosting/BrowserViewerStreamsTests.cs:85–762` has 19 identical `end.CancelAsync()` then `DrainAsync(…)` pairs. Every call to the private helper at 766 has that prefix. Change it to `CancelAndDrainAsync(CancellationTokenSource end, params Task[] watching)` and await cancellation first. This saves one line per site less two or three extra helper lines. No new lifetime object or task registration needed. Keep socket creation, gate and dialog releases, `finally` blocks, explicit lifecycle assertions, timeout and suppressed cleanup failures in their existing order. Check single viewer, three viewers and reopen after retirement.

### MA8 · Keep polling deadlines in TestAsync · 15–19 test LOC saved

**Completed** (`6f8c98fa`). Original recommendation: Consolidate the five matching polling loops when changing test deadlines. Preserve the immediate probe and cancellation semantics; do not absorb custom deadlines.

Under `source/tests/Urd.Backend.Tests`, five local `WaitUntilAsync` implementations already import `support/TestAsync.cs` statically. `execution/{LiveTreeInterruptionTests:388,PausedExecutionRecoveryTests:496,RateLimitSessionExecutionTests:598}.cs` use async predicates; `execution/AgentWaitCycleTests.cs:267` and `hosting/ToolHostCrashTests.cs:165` use synchronous ones. Same `TestTimeout`, immediate first probe and 10 ms cancellation-aware delay. Replace five loops with one async loop and a synchronous overload, then drop `Task.FromResult` at synchronous call sites such as `LiveTreeInterruptionTests.cs:282`. Preserve exceptions and timeouts; don’t fold in `LinuxChatProcessesTests` with its own deadline. Check both predicate types and timeout cleanup.

### BT3 · Start and release a held parent execution once · 10–14 test LOC saved

**Completed** (`135aaec8`). Original recommendation: Share parent startup and release when changing context tests. The fenced case must still assert failure twice: at settlement and in `support/ExecutionFixture.cs:68–75`, which also checks the admission fence.

Under `source/tests/Urd.Backend.Tests/context`, `StartingContextPreparationTests.cs:324–343` and `StartingResourcePrunerTests.cs:559–581` repeat the same two signals, paused client, execution start, timeout and asynchronous cleanup. Move the latter version to one `RunningParent` fixture with a `StartAsync` factory. Preserve the fenced case at `StartingResourcePrunerTests.cs:165`: only that path expects an `AggregateException` at settlement. Keep release before waiting, disposal and per-scenario catalog and child assertions. Estimate includes a separate file and imports.

### BT4 · Share only the synthetic ChatGPT sign-in step · 8–10 test LOC saved

**Completed** (`80d941bf`). Original recommendation: There are now seven sign-ins, including `ProviderSessionExecutionTests.cs:821–824`. Share the sequence when editing these tests; retain the pending assertion, fresh identities and completion timeout.

`source/tests/Urd.Backend.Tests/execution/ProviderSessionExecutionTests.cs:223–227,357–360,415–418,502–505,663–666,744–747` repeats the same connection, sign-in, fake callback and completion sequence. Pass the configured manager and fake identity to a local helper returning the connection. Keep the pending-state assertion at 225 and the completion timeout. Leave socket injection, clocks, stalled and healthy streams, diagnostics, cleanup and their assertions separate. About 25 lines become six calls plus a 9–11 line helper.

### BT1 · Remove unreferenced fold-schema teardown · 5 test LOC saved

**Completed** (`6441c2a6`). Original recommendation: Drop the unused teardown when updating the database fixture. Do not touch independent historical schema setup.

`source/tests/Urd.Backend.Tests/support/TemporaryDatabase.cs:115–120` — `RemoveFoldSchema` has no baseline caller; `git grep` finds only its declaration. Its drops of `transcript_folds`, `transcript_fold_positions`, and `execution_runs.working_ms` are not needed by current fixtures, which use narrower schema-removal helpers or direct SQL to preserve the fold data under test. Delete the unused helper, keeping those distinct reconstruction paths intact. Net saving is its five-line body/declaration with no replacement; no scenario or isolation changes. Recheck callers if a later legacy-schema fixture is added.

## Resource use and compatibility

### FX6 · Decide whether to preserve the editable setup previews

**Completed** (`f2f963c4`). Original question: Should the setup screenshots remain editable? `7f234090` replaced the SVGs with PNGs and added `docs/mockups/setup-sources/SourceIgnorePreview.tsx`. No tracked command mounts it. Rendering its `instructions` and `skills` variants in a temporary Preact host reproduced the tree content and estimates in `project-instructions.png` (12.4k → 9.4k, 7/10 eligible) and `skills.png` (1.4k → 1.2k, 5/6). The component supplies the body, not the surrounding setup dialog. This is evidence for preserving the source, not a pixel-identical regeneration recipe.

If editable, document mounting each variant inside the matching setup step and capturing at 1440×1080. If the PNGs alone are the intended historical record, retire only the prototype. The live picker is `source/ui/setup/SourceIgnorePicker.tsx`, used by `SetupDialog.tsx` and `settings/SourceSettings.tsx`.

### EX1 · Bound fallback title allocation once the prefix is fixed

**Completed** (`b1e4f7ab`). Original recommendation: Bound fallback allocation when working on titles. The cost is measurable for long prompts but occurs only if a claimed first-run title attempt falls back (`PrepassStorage.cs:21–34`, `SessionExecution.cs:252–259,280–299`). The 128 KiB HTTP limit covers the entire encoded request, not just the text (`source/hosting/server/Program.cs:317`).

A temporary Release probe copied `CreateFallback` and `LimitScalars` unchanged from `source/backend/harness/execution/TitleGenerator.cs:22–44`. On .NET 10.0.16, `GC.GetAllocatedBytesForCurrentThread` after 10 warmups, three batches of 20 calls each, excluded prompt construction. Repeated ASCII `a` allocated **1,064 B at 30 characters, 29,872 B at 1 KiB, 459,952 B at 16 KiB and about 3.28 MiB at 120 KiB**, all for the same 30-character result. All spaces at 120 KiB returned null but still allocated 245,832 B. These are allocations per call, not retained memory, frequency or elapsed time.

Cap initial capacity and stop after 30 normalized Unicode scalars, counting a collapsed space as one. Keep trimming the trailing space: 29 letters followed by whitespace and more text produced just those letters; a supplementary character in position 30 survived intact. Keep null for whitespace/control-only prompts. Leading blanks may still require a full scan. Extend `execution/TitleGeneratorTests.cs:24–29` with those boundaries and a long suffix. Leave other `LimitScalars` callers alone.

### LG1 · Decide the future of raw position windows without losing independent checks

**Completed** (retained by design). Original question: Are the public window records still supported, and which raw navigation behaviours must remain testable? `6e2da2e3` removed the public navigation methods. `UrdStore.Positions` is internal. The 75 direct calls across 14 files at `b256fedc` are all in tests: 11 `Summary`, 19 `Locate`, 19 `LocateFraction`, 26 `LocateEntry`. **Do not replace them wholesale with projected reads.**

`source/backend/harness/storage/transcript/TranscriptProjectionStorage.cs:20–37` still needs `State`, `AnchorSql`, `Position` and folded `ReadRows`. It seeks by fraction or anchor in a visible sequence. Separate the following checks under `source/tests/Urd.Backend.Tests` before considering removal:

| Behaviour | Independent evidence to preserve |
| --- | --- |
| Raw offset and window edges | `storage/transcript/TranscriptPositionQueryTests.cs:44–108,170–202` checks weighted boundaries, tail clamping, a 60-entry window and indexed plans. A fraction is not an absolute offset. Keep plan checks for every surviving query, including `AnchorSql`. |
| Raw versus folded | `storage/transcript/FoldedTranscriptPositionTests.cs:26–56` and `transcript-projection/TranscriptFoldProjectionTests.cs:188–202` distinguish hidden tools, targets and weights. Even opening a fold adds marker weight. Keep the independent visible sequence calculation in `storage/transcript/MixedFoldWindowTests.cs:22–43`. It still needs raw inputs; do not derive them from the projection under test. |
| Atomic reads during writes | `storage/transcript/TranscriptPositionWriterTests.cs:178–211` appends 128 one-byte chunks and checks the descriptor cursor against version `chunks + 1`, weight `256 + chunks` and prefixes in **one snapshot**. Separate reads cannot establish that invariant. |

Keep migration, history, settlement and rollback coverage. If equivalent checks require rebuilding the reader in tests, keep the reader. Any later deletion must separate the internal helpers in `TranscriptPositionReader.cs` and `FoldedTranscriptPositionReader.cs` from the public types in `sessions/transcript/TranscriptPositions.cs:19–26`.

### XR3 · Set the support boundary for the parallel tool-draft SSE event

**Completed** (`ef6d0538`, `c5d4f3d2`). Original question: Must the server still support clients that consume `tool-draft` separately from transcript frames? `333c63dc^:source/ui/workspace/useSessionEvents.ts:154` applied drafts directly. `333c63dc` removed that consumer. All four tagged previews and the current UI still parse the event but supply no callback. They use `frame.drafts` instead. Current `useSessionEvents.ts:164–172` also passes `[]` as the watched list, so this UI does not request the parallel draft stream. Do not assume bandwidth savings. `docs/development/server.md:527–545` describes registration but not this payload; `SessionEventRoutesTests.cs:205,224` explicitly checks SSE replay.

**Validation is a separate issue.** A local `sessionEventStream` probe sent the same five cases separately and nested in `transcriptDelta` for a watched session. Only the valid standalone draft reached the callback. The frame callback received all five, including unknown state, negative order, numeric field and a draft for another session. This tests the parser, not rendering. Under `source/ui/sessions`, apply `SessionEvents.ts:668–681` checks to nested drafts in `transcript/TranscriptProtocol.ts:258` and require matching frame sessions. Preserve omitted/null versus empty arrays through multipart assembly and replacement (`TranscriptFrames.ts:78–89`, `TranscriptSync.ts:702`). The server encoding test generates draft and frame session IDs independently (`TranscriptFrameEncodingTests.cs:47–53`); it checks byte limits and order, not client acceptance.

If retirement is approved, remove the standalone callback and dispatch, not `ToolDraft`. Under `source/hosting/server`, keep `transcript-sync/TranscriptSyncPublisher.cs:315` and backend notifications. Return on watched drafts at `SessionEventPage.cs:226` rather than falling through to a generic change. Remove only draft counters and allowance from `SessionEventQueue.cs:12–14`; preserve other headroom and attention coalescing. Prove replay, concurrent drafts, reconnect and terminal removal via frames before retiring event-specific tests.

### FT1 · Decide whether to support the alternate Chromium runner

**Completed** (`f2f963c4`). Original question: Should the alternate Node runner remain supported? A temporary Node 24.16.0 test opened `EditableMessageFixture` and read the prompt via `viteBrowserFixture` in both modes. From `source/ui`, `node --test --test-global-setup=./tests/support/BrowserSuite.ts <probe>` passed both `URD_UI_TEST_*` values to the worker. Without global setup or environment overrides, the fixture started its own resources.

`06a0b169` added the optional setup without selecting it in `test:browser`. No tracked command or guide selects it. `scripts/test.sh:87` invokes `source/ui/package.json`’s browser script, which runs `tests/support/BrowserTests.ts` and separate FirstSend files. If external test invocations are supported, document the handoff. Otherwise retire `tests/support/BrowserSuite.ts` and just the environment branches in `ChromiumFixture.ts:6–7` and `ViteBrowserFixture.ts:15–23`. Keep standalone setup and teardown. The smoke probe cannot identify private runners.

## Correctness findings

### UI7 · Stop reporting an edit as loading after the read fails · incorrect status

**Completed** (`8181ea4f`). Original recommendation: Fix the failed edit read. The controller is gone but the editor still says “Loading message…” next to the error. Keep Save disabled until a complete read.

A temporary `MessageEditing` probe using the existing test fixture rejected page two or returned a non-advancing first cursor. Both left `status: "loading"`, empty text and an error after `open()` settled. Cancel and a successful reopen restored editing. Separately, Chromium rendered that failed state in `InlineMessageEditor` with both messages, a read-only textarea and disabled Save.

Under `source/ui/chat/message-editing`, open a user message with text facts (`EditableMessage.tsx:59–65`). If a content request rejects or a page repeats its cursor, `MessageEditing.ts:60–121` sets `error` but leaves `status` at `loading` and removes the read controller. `EditableMessage.tsx:138–155,218–247` then shows **Loading message…** alongside the error with no read in progress. The user can cancel and reopen the editor; the Save retry is unrelated (`chat/Chat.tsx:748–751`). Suppress the loading text on failure. Keep incomplete text read-only, Save disabled and the incomplete draft discarded on reload (`workspace/WorkspaceState.ts:89–97`). Check a failed second page, cancel/reopen and the existing abort case (`tests/chat/message-editing/MessageEditing.test.ts:183–200`).

### MA3 · Enforce the documented raw SQL rule beyond literal strings · bug

**Completed** (`9538ebe9`, `385616e3`). Original recommendation: Reconcile existing calls first, then enforce the opening-line `// raw-sql:` rule in staged `*Tests.cs` files. `docs/development/backend.md:202–214` requires shared readers for durable assertions. The filter at `.githooks/pre-commit:13` caught only the unmarked literal in a local sample with literal, interpolated, variable, multiline and marked literal arguments. It inspects the whole staged file, not just additions.

Of 199 `.Scalar(` calls in 42 test files at `b256fedc`, **17 in nine files** lacked a marker on the opening line. All 17 escape the current filter. Under `source/tests/Urd.Backend.Tests`:

- **Five already explained on closing lines:** `SessionLoopTests.cs:59,74,159`, `RequestPreparationTests.cs:199`, `ContinuationFlowTests.cs:96`. Move the reasons to the opening line.
- **Two straightforward reader substitutions:** use `StoredSessions.Read` for `DatabaseSchemaImageTests.cs:17` and `StoredExecutions.Read` for `SessionSnapshotStorageTests.cs:203` (match the execution, take `SubmissionId`).
- **Three assertions need precise links:** `ToolExecutionTests.cs:538` needs the outcome for the request owning the reserved tool message, not just any failed request. `ToolCallDisplayRoutesTests.cs:122,126` verifies the exact unpublished, unclaimed completion and absence of its message. Preserve the identities through a shared reader or justify the specific witness.
- **Two migration witnesses:** `DatabaseSchemaExecutionTests.cs:151,156` checks a saved reference across rollback and reopen. Preserve the exact relationship: the schema-50 branch checks `execution_inputs.run_id` for a specific input, not just whether the run survived.
- **Four history checks:** justify the invalid UTF-8 byte probes at `TranscriptHistoryTests.cs:175–176`. At 177, `StoredTools.Read` exposes both raw JSON fields. At 538, retain the tool message ID generated by the seed at 494 rather than reading the expected value back.
- **One compaction setup read:** `SessionSnapshotStorageTests.cs:271` needs a stored run ordinal, not its index in a sorted list. Expose it in the shared reader or justify the fixture-specific query.

Exercise the staged hook with marked and unmarked forms, including whitespace and multiline arguments. Keep the secret scan independent. Matching the call opening is a local guardrail, not a SQL parser.

### PK1 · Relative XDG data paths break Linux default startup · standards mismatch

**Completed** (`099fb059`). Original recommendation: Correct the three Linux default paths together. A relative environment value currently prevents startup or discovery. Keep explicit relative roots invalid and test only disposable profiles.

With an absolute `HOME`, `XDG_DATA_HOME=relative` and no explicit root, `Start.sh:52–55,92` passes a relative profile. `source/hosting/server/ServerOptions.cs:15–16` rejects it and `source/hosting/server/Program.cs:33–39` exits 2. `Host.sh:12,49` exits at its own guard; `source/hosting/server/cli/ProfileCommand.cs:8–22,57–67` gets null and prints usage for `status`. Preserve SQL’s separate `URD_SQL_ROOT` override and explicit `--data-root` precedence. The [XDG Base Directory specification, §3](https://specifications.freedesktop.org/basedir-spec/latest/) says to ignore relative environment paths. Apply the existing unset-variable fallback consistently to all three defaults; still reject an explicit relative `--data-root`. Check unset, absolute, relative and isolated cases on disposable profiles. This changes profile selection; review separately, not as a cleanup.

## Coverage and limits

**Historical scope.** The original review at `3f83415d` and triage at `1f6b41b6` were static. Unless updated above, source locations and estimates refer to those revisions. The original review split the baseline into 45 review groups and 34 excluded files. Reviewers read the numbered contents in each group, including file continuations. A separate check compared the text of all 391 review pages against the Git blobs (ignoring UTF-8 BOM and line endings). Each included path appeared in one group; no missing, duplicated or blocked files. The comparison verifies the material reviewed, not the quality of every judgement.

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

The code inventory used for the original estimates was narrower: 1,668 files and 216,417 lines. The extra 54 files include prose, embedded skills, configuration, manifests, `source/vendor/fd/{fd.targets,README.md}` and the VS Code SVG. Of **1,756** tracked paths, the **34 excluded** from the line inventory were 14 dependency locks, six third-party `fd` executables, eight raster images/icons, five licenses/notices and one historical pruning CSV. Some screenshots and asset references were checked separately; no visual or binary completeness claim is made.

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

The evidence pass at `b256fedc` checked specific findings, not the whole tree again. Temporary probes used isolated fixtures and synthetic inputs, not live profiles. They did not run the full suites, measure production frequency or establish external usage. Implementation checks were also focused: isolated Node and Chromium cases, UI type checking, script checks, and selected .NET tests and compiler checks against existing dependencies. These are not full builds, live-server checks or full-suite results.
