# Conversation polish — working plan

**Review paused.** The owner chose [A · Current](#7--choosing-a-model) for the model picker. No open decision or implementation work. Keep the existing picker, conversation and composer.

**Aim:** the calm of a writing app with the density and responsiveness of a developer tool. Keep tabs, conversation and composer. Make the answer easy to read, decisions easy to spot and work easy to inspect without permanently displaying it. Refine Urd, don't turn it into an IDE.

## One meaningful decision at a time

1. A decision here is a visual direction, not a CSS property. Design related elements together, then compare complete screens. The cases below record decisions, not a backlog. Use design judgement for details. Keep routine usability fixes separate from the visual review.
2. Before proposing a change, inspect the [relevant references](#references-by-purpose) doing the same job. Link the actual screen, interaction or source. Say what to borrow, what differs in Urd and how that affects the proposal. A list of product names isn't research. Don't infer hit areas or exact CSS from a screenshot.
3. Show the current treatment and at most two alternatives in context. Explain the main trade-off, recommend one, ask one question, then pause. Don't bundle the next case.
4. Once authorised, implement and verify just that slice. Record the choice and reason in its row, distinguishing previewed, agreed and shipped. Commit verified work separately.
5. Update **Resume here** with the next action. If interrupted, include the open question, what was checked and a durable reference. Don't rely on a running preview, temporary files or chat history.

## First study · 21 December 2026

[Current at capture](current.png) · [Proposed direction](proposed.png) — same 1200 × 765 Chromium workspace, scripted replies and four running agents. The CSS experiment combines Inter, larger prose, a 900px column, a dark prompt, quieter tabs and tighter rows. It shows a direction, not which change helped. Narrow screens and interactions weren't tested in this study.

## Visual direction · 22 December 2026

[Today in source](today.png) · [Same scene beside the first experiment](composition.png). Replayed the scripted conversation with the same four tasks at 1200 × 765. The owner found typography and spacing made a visible difference. Fixes like keeping numbers together in a table are worthwhile but don’t deliver the original visual goal.

**Agreed: the hierarchy changes with the job.** While agents run, their separate cards should dominate, even over progress messages. On successful completion, [work folds away](../../features/transcript.md#work-and-replies) and the final answer leads. Don’t make the cards quieter to solve a reading problem. The owner wants a stronger type system and is open to art that serves a purpose. The [moving backgrounds](../style-lab.md#background-only) didn’t earn their space.

### Thread · keep current

**Rejected.** Keep A in full, including the typography, position of the model and work details, questions, agent cards and activity indicator. The owner did not select the restyling without the drawing either. The study below is a record, not a proposal to implement.

[A · Current and B · Thread](thread-reply.png) · [Short replies](thread-ordinary.png) · [Narrow technical answer](thread-tech.png) · [Four agents](thread-agents.png) · [Pending question](thread-question.png) · [Same run completed](thread-done.png)

In A a [section heading](../../../source/ui/src/chat/transcript/markdown/markdown.css#L6-L9) is 17px at weight 600. A [subheading](../../../source/ui/src/markdown-rendering/markdown-renderer.css#L12-L26) is 16.5px at 650. Bold prose is heavier than both. Following [Primer’s distinction between titles, body and captions](https://primer.style/product/primitives/typography/), B gives each a role rather than scaling all text up. Sections are 24px (21px narrow), subheadings and pending questions 17px. Prose stays 15px Inter. Agent names use the reading size where there’s room. Work opens from the left; model, effort and time sit together beneath the prompt on the right. This clears the start of a short answer, but a long model name could need another line. The example phone question wraps to two lines.

[Things’ progress pies](https://culturedcode.com/things/features/) make a small drawing do a job. Urd can’t tell how much work is left, but [it knows when it’s waiting on a specific number of agents](../../../source/ui/src/chat/activity/RunActivity.ts#L21-L33). In [these four states](thread-states.png), the number of incoming threads follows the count. A closed loop marks folded work, not the number of agents that ran. Keep the text and chevron. No drawing on plain replies, no background, no new action. A trial with a mark and rule on every response made short chats look busier.

Static Chromium study. A uses the built UI with scripted local providers and an isolated host. B restyles the same rendered content at the same sizes (390, 774 and 1200px wide). This doesn’t test interaction. Before shipping, check long labels, warnings, mixed waits, sticky work controls, split transcript windows, focus, reading position and reduced motion. Don’t fetch hidden work to draw the mark.

## 1a · Typeface · 21 December 2026

[Same conversation at 13px](typeface.png) · [Enlarged details](typeface-detail.png). The style lab changed only the face. Current resolved to DejaVu Sans on this Linux host. Geist Sans was the tightest and gave the lowercase `l` a foot. Inter sat between the two in width. The difference at 13px was subtle.

[Linear](https://linear.app/now/how-we-redesigned-the-linear-ui) uses Inter for most text. [T3 Code](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/appearanceFonts.ts#L13-L15) puts Apple system fonts before [bundled Inter](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/main.tsx#L5). The owner chose Inter first on all platforms rather than varying the default by OS.

The production stylesheet carries the same 48 KB Latin variable font as the preview, with the [licence and source](../../../source/ui/public/THIRD-PARTY-NOTICES.txt) in the build. A separate slow font request held up the transcript's first layout in a Chromium fixture. Embedding the font avoids that wait, including for clients loading Urd over LAN. System fonts cover missing glyphs. Code stays monospace.

Verified the production bundle, UI checks and unit tests. Isolated Chromium checks covered 335–1200px viewports, a 2× display scale, drafts, keyboard focus, reduced motion, reading position through appends and resize, Japanese fallback and a broken font. The initial separate-file prototype had a timing-test failure that passed on rerun; the final embedded build passed the full focused browser set. No physical phone, remote network or other OS was tested.

## 1b · Type scale · 21 December 2026

[Before · 13px](scale-before.png) · [After · 15px](scale-after.png). Same 772px-wide workspace and draft. The owner chose the larger of the two alternatives for readability. The paragraph after the code takes two lines instead of one. The 15px implementation matched the approved preview pixel for pixel in Chromium at 772px and 390px. Touch input stays at 16px.

The larger rows exposed a fixture assumption: after a resize, the latest row need not still be mounted. The viewport fixture now answers a tail seek instead of ignoring it, as the real session does. No navigation behaviour changed. UI checks, unit tests, the production bundle and focused Chromium checks passed, including Jump to latest and reading-anchor tests with an isolated server.

Separate follow-up: at 390px with a coarse pointer, **Edit message** can cover the reply time at all three sizes, including the previous default. Not changed here.

## 2 · Reading width · 22 December 2026

[Full width, shared column and prose only](reading-width.png). At 1280px, the first line of the sample paragraph held about 165, 127 and 99 characters respectively. The 920px column also narrowed the composer, while the 720px prose limit left a wide gap between prompts and replies. At 390px all three layouts matched.

The owner chose to keep full width. Long lines are possible in a wide browser, but a fixed limit offered little benefit on phones or in a resizable sidebar. No layout change was needed.

## 3a · User messages · 22 December 2026

[Original grey and charcoal](user-messages.png). The owner preferred dark text on light grey. Charcoal (`#242424`) was close to the active tab (`#262626`) and used the same text colour as replies.

[Original grey and softer grey](user-message-grey.png). The owner approved the softer option. We chose `#989898` over `#a8a8a8` to make long messages less prominent while keeping short questions easy to find. The `#171717` text has 6.2:1 contrast. The inline editor uses the existing dark focus colour for 6.4:1 contrast against the softer grey. A 2px gap separates the outline from the text and button borders.

The transcript matched the softer preview pixel for pixel in Chromium at 390px, 456px and 840px. Checked keyboard focus, forced colours, cancelling an edit and retaining the composer draft. UI checks, unit tests, focused editor browser tests and the production UI build passed.

The touch overlap noted in 1b also obscured the first line of a reply at 390px with both greys. Addressed separately below.

## Message editing · 22 December 2026

1. **Opening an edit · agreed and shipped in source.** [Before and after](edit-label.png). The floating **Edit message** label covered the next reply on phones and on hover in narrow windows. The owner chose to remove it on both desktop and touch rather than add a pencil beside each message. Click or tap the message as before. Tab outlines it; Enter or Space opens the editor. No change to saving. The transcript matched the [style lab](../style-lab.md) preview in Chromium at 335px and 390px with simulated touch and at 455px and 1200px with a mouse. Checked focus return, forced colours, drag selection and composer draft preservation. UI checks, unit tests, focused browser tests and the production UI build passed.
2. **Submitting an edit · agreed and shipped in source.** The owner rejected the [confirmation preview](edit-submit.png). Use [Cancel and Send](edit-send.png) without a warning or extra step. Send or a fresh Enter press stops active work, replaces the edited message and all later history, and starts another reply. There is no undo. A held Enter could open the editor and submit the unchanged text. The editor now ignores repeated Enter keydowns. Verified the failure and fix with intercepted submissions in Chromium, including deliberate resubmission of unchanged text. Checked the controls and cancellation at 335–1200px. UI checks, unit tests, focused browser tests and the production UI build passed. See [current behaviour](../../features/transcript.md#work-and-replies) and [history replacement](../../../source/backend/harness/storage/messages/MessageEditStorage.cs).
3. **Editor styling · agreed and shipped in source.** [Before and after](edit-style.png) at 390px. The editor used 13px control text and looked like a form inside a message. The owner chose the lower design: 15px desktop and 16px touch text, focus around the message, a quiet Cancel and a filled Send. The field grows and then scrolls. Browsers without automatic field sizing keep the manual resize grip. The implementation matched the preview pixel for pixel in Chromium at 335px, 390px, 456px and 1200px. Checked keyboard focus, forced colours, long edits, cancellation and composer draft preservation. UI checks, unit tests, focused browser tests and the production UI build passed.
4. **Editor width · agreed and shipped in source.** The owner chose the [wider box](edit-box.png). At 390px, [shortening the question](edit-width.png) used to shrink the text field from 301px to 146px. It now stays at 301px so the text doesn't jump sideways. Only the editor uses the full message width limit. The implementation matched the preview pixel for pixel in Chromium at 335px, 390px, 456px and 1200px. Checked long edits, keyboard focus and restoration of the original message and composer draft on Cancel. UI checks, unit tests, focused browser tests and the production UI build passed.
5. **Editor spacing · agreed and shipped in source.** The owner chose [B](edit-spacing.png). The wide editor left a spare line above the buttons but no gap before the reply. The auto-sized field now starts at one line, with 12px top and bottom padding around the editor contents, 10px above the buttons and 12px before the reply. At 390px the editor is 100px tall instead of 120px. The implementation matched the preview pixel for pixel in Chromium at six widths from 320px to 1200px. Checked growth on the second line, scrolling for long edits, the manual resize fallback, keyboard focus, forced colours and composer draft preservation. UI checks, unit tests, the full browser suite and the production UI build passed.

## 3b · Other surfaces · 22 December 2026

[Current and slightly lighter](conversation-colours.png). A uses `#050505` for the page, `#e3e3e3` for text and `#a0a0a0` for secondary text. B uses `#0b0b0b`, `#e5e5e5` and `#a3a3a3`. The composer is already `#141414` in A. Its fill and the grey user messages stay the same in both. The lighter background makes the composer less distinct. Reply contrast is 15.9:1 in A and 15.6:1 in B. Secondary text on the page is 7.8:1 in both.

The owner chose A. The current page separates the composer from the conversation a little better, with no loss of readability. No production change was needed.

Switched between the two palettes in the [style lab](../style-lab.md) at 335px, 390px, 772px and 1200px in Chromium. The layout, scroll position, inline edit and composer draft stayed intact. Checked keyboard focus, Send hover and disabled Send on desktop. Pending, warning and failure states were not exercised in this comparison.

## 4 · Composer · 22 December 2026

1. **Draft spacing · first preview.** [Same two-line draft](composer-spacing.png). B moves 4px of padding from above the text to below it. The draft sits closer to the top edge but further from the controls. The composer height and button positions stay fixed. Checked empty, short, multiline and scrolling drafts at 335px, 390px, 456px and 1200px, plus the height cap in a short window.

   With B’s padding alone, the first line box could briefly start 2px above the border while growing. The interactive preview limits [the top edge’s travel](../../../source/ui/src/chat/composer/useComposerSizing.ts) to 8px instead of 12px without attachments. The first line then starts 2px inside the composer, as in A. With attachments, travel stays at 4px.

2. **Gaps around the controls · first preview, not approved.** [A, B and C](composer-gaps.png). The owner liked the draft’s position in B but questioned the gaps above and below the controls. C was proposed before checking the references. It kept B’s first line 10px from the outer edge **without attachments**, but not by keeping B’s textarea padding: B used a 1px border + 4px composer padding + 5px textarea padding, C used 1 + 0 + 9. C restored A’s gap above the controls and cut 4px below them. It was 8px shorter than B, with unchanged button sizes and outside margin. Checked at 335px, 390px, 456px and 1200px in Chromium. With B’s shorter resize motion the first line stayed inside the border during growth. A simulated image paste exposed a difference: the first line started 18px below the image in C, against 14px in B.

### Composer references

- [Codex app launch video](https://openai.com/index/introducing-the-codex-app/) ([00:46](https://player.vimeo.com/video/1161130375?h=2470243d0c#t=46s)): the one-line draft and model label sit about equally far from their respective edges, with more room between the two rows. Compare the label, not the filled Send circle: Urd uses an unfilled arrow. This is visible spacing in a desktop video, not CSS or a measurement of button targets.
- T3 Code’s expanded [draft](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/components/chat/ChatComposer.tsx#L5195-L5209) and [controls](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/components/chat/ChatComposer.tsx#L5425-L5441) each have their own bottom padding. The [two-line minimum](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/components/ComposerPromptEditorTiptap.tsx#L1548-L1559) also leaves a blank line below a short draft. A [single-line mobile draft can collapse](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/components/chat/ChatComposer.tsx#L1447-L1457). Borrow the separate spacing, not the reserved line or the switch on focus.
- [Zed’s agent panel](https://zed.dev/img/agentic/posters/follow-poster.webp) separates a draft from the controls. The [editor](https://github.com/zed-industries/zed/blob/424843ec7fd80495be12ed3d7daaa4f4dbc4dacf/crates/agent_ui/src/conversation_view/thread_view.rs#L1083-L1095) reserves [four lines by default](https://github.com/zed-industries/zed/blob/424843ec7fd80495be12ed3d7daaa4f4dbc4dacf/assets/settings/default.json#L1434-L1437). Most of the space under a one-line draft is writing room, not an appropriate gap for Urd’s growing field.
- [ChatGPT on iPhone](https://is1-ssl.mzstatic.com/image/thumb/PurpleSource221/v4/a9/cc/ed/a9ccedaa-b241-de9c-b7ab-f7c48f2a924b/3_iPhone.jpg/460x996bb-60.jpg) shows the empty field and actions on one row. It leaves room for reading, but doesn’t tell us how far a second row should sit below a draft.

### Draft and control spacing · agreed and shipped in source

The owner chose [D · closer](composer-closer.png) to keep B’s top inset and tighten both gaps. Compared with B, the controls sit 6px closer to the draft with 3px less padding below them. At 390px the example shrinks from 116px to 107px. There’s about 16px of visible space at each outer edge and 25px between the last line and the controls. The rows stay distinct without reserving an empty line. Button sizes, the outside margin and the five-line cap are unchanged.

The implementation matched D pixel for pixel in Chromium at 335px, 390px, 456px and 1200px with empty, short, five-line and scrolling drafts and a simulated image paste and removal. The gap below an image matches B’s 14px. A browser test caught the first line starting 2px outside the border with the old resize motion. Limiting travel to 8px keeps it 2px inside. Checked keyboard focus, forced colours, reduced motion and the short-window height cap. UI checks, unit tests, the full browser suite and the production UI build passed.

### Model and effort alignment · agreed, keep current

[Codex at 00:46](https://player.vimeo.com/video/1161130375?h=2470243d0c#t=46s) shows similarly sized model and effort labels with separate chevrons. [T3 Code](https://raw.githubusercontent.com/pingdotgg/t3code/8f37b79b83b989f5ccd16c069031a387119c9620/.github/readme/hero.webp) shows “Opus 5.5 Medium” in [one trigger](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/components/chat/ComposerControlsBar.tsx#L35-L41). Its [effort suffix](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/components/chat/ComposerModelEffort.tsx#L151-L165) uses muted text without reducing the word’s font size. Urd has two independent pickers. Keep the separator and test the type alone.

[A · current, B · matched type](composer-effort.png). A already aligns the baselines, but “high” is smaller, thinner and dimmer than the model. B uses 13px regular instead of 12px light for effort, keeping its lowercase and colour. It takes 3px more width for “high”. The approved composer padding stays the same. In Chromium at 335px, 390px, 456px and 1200px, both pickers opened and dismissed, the draft survived, Send stayed in place and the visible accounting controls didn’t change. With a simulated long model and “Extra high”, the model truncated first on narrow screens. Child chats were not tested in this comparison.

The owner chose A. The lighter weight is intentional: model selection matters more than reasoning effort. Preserve that hierarchy rather than matching the two labels. No production change was needed.

### Accounting · context details · agreed, keep current

[Zed](https://github.com/zed-industries/zed/blob/424843ec7fd80495be12ed3d7daaa4f4dbc4dacf/crates/agent_ui/src/conversation_view/thread_view.rs#L7470-L7525) puts the context percentage and token counts before optional cost in its tooltip. Its [timer](https://github.com/zed-industries/zed/blob/424843ec7fd80495be12ed3d7daaa4f4dbc4dacf/crates/agent_ui/src/conversation_view/thread_view.rs#L9052-L9061) measures the current turn. Urd shows session working time and API-equivalent cost with separate breakdowns. Keep both. [T3 Code’s thread details](https://github.com/pingdotgg/t3code/blob/8f37b79b83b989f5ccd16c069031a387119c9620/apps/web/src/components/chat/ThreadDetailsUsage.tsx#L348-L414) show used tokens and capacity together, with percentage and full counts first in the tooltip. Borrow that order without adding a bar to the composer.

[At rest, A and B](composer-context.png). When Compact replaces `48.3k/400k` on hover, A shows cache reuse but no longer shows the context count. B restores the count and adds `12% used` above the cache figures. The tooltip covers more of the conversation but the composer is identical at rest. Checked the same draft and simulated usage at 528px in Chromium, including hover, keyboard focus and Escape. Both tooltips also fit at 335px (inside More options), 390px, 456px and 1200px with a mouse. Touch and compaction actions weren’t tested.

The owner chose A. Keep the smaller, cache-only tooltip rather than adding context totals and a percentage. Time, cost and the inline context count stay as they are. No production change was needed.

## 6 · Reading a busy conversation · 22 December 2026 · agreed, keep separate cards

[Claude Code’s Agent view](https://code.claude.com/docs/en/agent-view#monitor-sessions-with-agent-view) pairs each session’s name, latest activity and age in a row. It separates work from requests for input. Urd’s agents share a conversation: preserve chronology instead of sorting by state. [Only the primary agent can ask the user](../../../source/ui/tests/sessions/AgentCommunication.integration.ts#L625-L655). In this example the Share dialog agent is asking the API agent about timestamps. The person only needs to choose a default expiry.

At the bottom of the same 924 × 626 workspace, [A](parallel-cards.png) uses 316px for four cards, pushing the prompt above the viewport. [B](parallel-grouped.png) uses 174px including outer gaps. The request, all four tasks, progress update and question fit together. Activity has less room for long text. At [390px](parallel-narrow.png) B keeps activity on a second line (258px total). At 335px two sample titles still truncate. Both keep the title link, inspection control and metrics. See the [earlier row study](../subagent-rows/README.md).

Used the real workspace in the [style lab](../style-lab.md) with simulated activity and a fixed clock. Checked one, four and eight agents at selected widths from 335px to 1180px in Chromium. At 390px and 924px, checked cost and context details, opening a child by keyboard and returning, draft retention and a simulated answer. No live streaming, folded work or physical touch tests in this comparison.

The owner chose A. Keep a separate card for each agent. B’s more compact layout was a preview only. No production changes.

## Returning after a question · 22 December 2026 · agreed, keep current

While you’re checking which old links must stay open, Urd asks how long **new** ones should last. [The question arriving](../../../source/ui/tests/chat/ask-user/UserQuestions.browser.ts#L357-L379) doesn’t move the conversation. Following the **?** on [Jump to latest](../../../source/ui/src/chat/transcript/viewport/TranscriptViewport.tsx#L1216-L1229) [replaces the saved reading position](../../../source/ui/src/sessions/transcript/TranscriptSync.ts#L312-L319). Answering preserves the draft, but finding the passage again means scrolling back through history.

Telegram Desktop [remembers the origin of a message jump](https://github.com/telegramdesktop/tdesktop/blob/84e9aba253d77a0db5bef6a09279dc71c17ae337/Telegram/SourceFiles/history/view/history_view_corner_buttons.cpp#L726-L739) and can [use the down arrow to return](https://github.com/telegramdesktop/tdesktop/blob/84e9aba253d77a0db5bef6a09279dc71c17ae337/Telegram/SourceFiles/history/view/history_view_corner_buttons.cpp#L307-L313). In Urd the trip is the other way around. Keep the arrow’s meaning. Borrow one return point, explicitly labelled like [Back after Go to Definition](https://code.visualstudio.com/docs/getstarted/tips-and-tricks#_go-to-definition), not a history stack.

[A · Current and B · With return](reading-return.png) · [Reading, answering and returning in B](reading-trip.png). Only a jump with the **?** badge offers **Back to reading**. It stays available before and after answering. Return restores the passage; dismissing stays at the latest reply. Nothing automatically moves you back. At 390px B takes 34px more space while the question is open. It doesn’t cover text or move the composer.

In two runs with the unmodified viewport at 390 × 710px, it took four Page Ups after answering to bring the earlier prompt back into view. That’s specific to this 16-turn [style lab](../style-lab.md) chat, not a benchmark. B used the [source position and pixel offset](../../../source/ui/src/chat/transcript/viewport/SourceGeometry.ts#L77-L119) to restore the passage to within 1px at unchanged widths, even after the row left the DOM.

Checked question arrival, answering, draft retention and return in Chromium at 335px, 390px, 924px and 1280px. Also checked keyboard access, simulated touch, dismissal, a plain jump, a mid-paragraph return, a custom answer draft and returning after a resize. The fixture used synthetic questions and supplied the full history. Live streaming, remote reads, replaced history and physical phones weren’t tested.

The owner rejected B. Readers can scroll back when they want to. A separate return action and saved position add too much complexity for too little benefit. No production changes.

## Comparing values in a reply

**22 December 2026 · agreed and shipped in source.** At 390px, Urd used to break `56,728` into `56,7` and `28`, and `58ms` into `58m` and `s`. The [table could already scroll](../../../source/ui/src/markdown-rendering/markdown-renderer.css#L119-L141), but equal column widths and mid-word wrapping squeezed every column into view instead.

[T3 Code](https://github.com/pingdotgg/t3code/blob/083e47ff9779a861a0c8797768a338b654ed6f34/apps/web/src/index.css#L2196-L2241) lets ordinary words set a minimum width and limits long unbroken content. Borrow that sizing, not its smaller type or border changes. Keep [sideways scrolling inside the table](https://www.w3.org/WAI/WCAG22/Understanding/reflow.html#tabular-data-and-grid-based-ui). Urd [splits long tables into separate blocks](../../../source/backend/transcript-projection/TranscriptMarkdownSlicer.cs#L69-L82). Keep equal columns across those blocks so rows still align.

[A · Current and B · Fit columns to content](table-comparison.png). B also reduces side padding in narrow windows. At 390px all six columns fit, with the same 15px text. The table takes 152px instead of 245px. In [a three-column reply](table-notes.png) more room for notes brings the question back into view at the bottom of the chat. [At 335px](table-scroll.png), the six-column example needs 48px of horizontal travel in desktop Chromium. Scrolling to Errors moves the job names out of view. A faded edge indicates more content where supported.

The owner chose B. A [browser test](../../../source/ui/tests/chat/transcript/markdown/TranscriptTables.browser.ts) caught the broken number before the fix. The production table matched the preview pixel for pixel at 390px and both ends of the scroll at 335px. Checked six examples at seven widths from 320px to 1200px with [scripted replies](../../../source/ui/tests/chat/transcript/TranscriptHost.ts) in Chromium, including a long filename, a streaming 45-row split table, draft retention, keyboard scrolling and no sideways overflow in the surrounding chat. Simulated touch at 335px reached the last column and returned without moving the chat. Checked forced colours. UI checks, unit tests, the full browser suite and the production UI build passed. No physical phone test.

## 7 · Choosing a model

**Agreed: keep A · Current.** Retain the existing picker, its floating details and its provider labels. B was a preview only. No production change.

[390px sidebar](picker.png) · [900px window](picker-wide.png). Same conversation and opening scroll position in the style lab at `a60148e0`, using a synthetic catalogue and illustrative rates. GPT-5.4 is selected. The highlight and prices follow Claude Opus 4.5 without changing that selection.

In A the [price card](../../../source/ui/src/providers/models/ModelDetails.tsx) sits beside the list where there’s room. At 390px it covers the names of GPT-5.3 and DeepSeek V3.2. B borrows [Raycast’s stable detail area](https://developers.raycast.com/api-reference/user-interface/list#list.item.detail), but puts it below the list, not to the right. Moving Hidden to the search row leaves room for ten full rows in both examples. The trade-off is a larger open picker (362 × 432px instead of 340 × 400px) even when prices aren’t needed.

[Zed distinguishes providers for the same model](https://zed.dev/docs/ai/agent-panel#changing-models) with logos. A logo alone wouldn’t distinguish the two [OpenAI routes](../../../source/ui/src/providers/ProviderLabel.ts). B keeps provider names in a right-aligned column and qualifies the conflicting GPT-5.4 rows as **OpenAI API** and **OpenAI · ChatGPT**. The check stays on the selection as the highlight moves. No changes to model ordering or the closed composer.

Checked the preview in Chromium at 335, 390, 456 and 900px. Hover and arrow navigation kept focus in search. Tried filtering, no results, hidden choices and Escape. Simulated touch at 335 and 390px dismissed the picker and selected a different model on tap. No physical phone, live provider, saved preferences or settings-page test.

## Cases

| Case | What to try | What to judge |
| --- | --- | --- |
| **1a · Typeface** | Previewed system UI, Inter and Geist Sans. **Agreed and shipped in source: Inter** for UI and prose, including tool details. | Consistent letter widths and weights across platforms. No changes to size, spacing or code fonts. |
| **1b · Type scale** | Previewed 13px, 14px and 15px. **Agreed and shipped in source: 15px/1.55** for conversation prose and desktop drafts, 17px semibold H2, 13px monospace code. | Tab titles and composer model 13px; reasoning and session metrics 12px. No root-size or hit-target change. |
| **2 · Reading width** | Previewed full width, a 920px shared column and a 720px prose limit. **Agreed: keep full width.** Already shipped. | Keep the usable width of the browser or sidebar. No new width limit or setting. |
| **3a · User messages** | Previewed the original grey, charcoal and a softer grey. **Agreed and shipped in source: `#989898`** with `#171717` text. | Keep dark text on light grey to distinguish the speakers. |
| **3b · Other surfaces** | [Current and slightly lighter](conversation-colours.png). **Agreed: keep the current colours.** Already shipped. | Keep the composer distinct from the page. Reserve colour for meaning. |
| **4 · Composer** | **Agreed and shipped in source:** [D · closer](composer-closer.png) for draft and control spacing. **Agreed: keep [A](composer-effort.png)** so effort stays secondary to the model. **Agreed: keep [A’s cache-only tooltip](composer-context.png).** **Send/Stop: keep current.** The owner was happy with it. No alternatives previewed or changes made. | Can you find the next action with a multiline draft, attachments, busy input or narrow overflow? |
| **5 · Tabs** | **Agreed: keep current.** No production changes. | The owner is happy with the existing tabs. |
| **6 · Subagents** | **Agreed: keep [A · separate cards](parallel-cards.png).** [Grouped rows](parallel-grouped.png) were previewed only. | Can you read the request, progress and pending question together? Keep activity inspectable, preserve reading position and distinguish work from questions for the user. |
| **Reading after an interruption** | **Agreed: keep [A · current](reading-return.png).** Back to reading was a preview only. | Readers can scroll back after answering. |
| **Comparing values in replies** | **Agreed and shipped in source: [B · Fit columns to content](table-comparison.png).** | Keep numbers readable even if the [table needs to scroll sideways](table-scroll.png). |
| **Hierarchy and identity** | **Agreed: keep A · Current.** [Thread](#thread--keep-current) rejected. | No production changes. |
| **7 · Secondary surfaces** | [Model picker](#7--choosing-a-model) · **agreed: keep A · Current.** | Can you compare connection, rates and image support without covering other choices? |

## Preview and verification

- Extend the [style lab's real workspace](../../../source/ui/mockups/style-lab/main.tsx), not a second UI. Add only the sample needed. Use [browser fixtures](../../../source/ui/tests/) or the [isolated transcript host](../../../source/ui/tests/chat/transcript/TranscriptHost.ts) for live states. Never use a real profile for tests.
- Compare the same content, viewport and scroll position. Before shipping, check desktop and narrow widths, zoom, contrast, keyboard focus and reduced motion as relevant. Preserve drafts, reading position and responsiveness during streaming, resizing and font load. Run [focused local checks](../../development/ui.md#toolchain-and-checks); record gaps.

## References by purpose

- [Linear](https://linear.app/) and [Zed](https://zed.dev/): hierarchy and scannable technical density.
- [ChatGPT](https://chatgpt.com/) and [Things](https://culturedcode.com/things/): reading rhythm and when detail can disappear.
- [Raycast](https://www.raycast.com/) and [Arc](https://arc.net/): keyboard feedback, menus, tab movement and continuity.
- [T3 Code](https://t3.codes/) and [Codex](https://openai.com/codex/): compare the same task. What needs attention, what's running, what changed? Borrow useful cues, not permanent side panels.
