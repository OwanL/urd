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
