# Conversation polish — working plan

**Resume here: 4 · Composer · Gaps around the controls.** [Current, previous preview and tighter gaps](composer-gaps.png). The owner liked B’s top spacing but questioned the gaps above and below the controls. Does C fix both? Preview only. Wait for the owner’s decision.

**Aim:** the calm of a writing app with the density and responsiveness of a developer tool. Keep tabs, conversation and composer. Make the answer easy to read, decisions easy to spot and work easy to inspect without permanently displaying it. Refine Urd, don't turn it into an IDE.

## One decision at a time

1. Pick up from **Resume here**. Carry forward settled choices. Don't ask the owner to review the backlog again.
2. Show the current treatment and at most two alternatives in context. Explain the main trade-off, recommend one, ask one question, then pause. Don't bundle the next case.
3. Once authorised, implement and verify just that slice. Record the choice and reason in its row, distinguishing previewed, agreed and shipped. Commit verified work separately.
4. Update **Resume here** with the next action. If interrupted, include the open question, what was checked and a durable reference. Don't rely on a running preview, temporary files or chat history.

## First study · 21 December 2026

[Current at capture](current.png) · [Proposed direction](proposed.png) — same 1200 × 765 Chromium workspace, scripted replies and four running agents. The CSS experiment combines Inter, larger prose, a 900px column, a dark prompt, quieter tabs and tighter rows. It shows a direction, not which change helped. Separate those decisions below. Narrow screens and interactions weren't tested in this study.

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

1. **Draft spacing · top inset agreed, not shipped.** [Same two-line draft](composer-spacing.png). B moves 4px of padding from above the text to below it. The draft sits closer to the top edge but further from the controls. The composer height and button positions stay fixed. Checked empty, short, multiline and scrolling drafts at 335px, 390px, 456px and 1200px, plus the height cap in a short window.

   With B’s padding alone, the first line box could briefly start 2px above the border while growing. The interactive preview limits [the top edge’s travel](../../../source/ui/chat/composer/useComposerSizing.ts) to 8px instead of 12px without attachments. The first line then starts 2px inside the composer, as in A. With attachments, travel stays at 4px.

2. **Gaps around the controls · preview only.** [A, B and C](composer-gaps.png). The owner liked the draft’s position relative to the top edge in B but found the gaps above and below the controls odd. C reduces each gap by 4px compared with B. The composer is 8px shorter. The buttons keep their hit areas and the outside margin is unchanged. The preview uses A’s textarea padding with `padding-block: 0 2px` on the composer and B’s shorter resize motion. Checked at 335px, 390px, 456px and 1200px in Chromium. After layout settled, the controls stayed put from an empty draft to a scrolling one. The first line stayed inside the border during growth. Attachments not tested yet.

## Cases

| Case | What to try | What to judge |
| --- | --- | --- |
| **1a · Typeface** | Previewed system UI, Inter and Geist Sans. **Agreed and shipped in source: Inter** for UI and prose, including tool details. | Consistent letter widths and weights across platforms. No changes to size, spacing or code fonts. |
| **1b · Type scale** | Previewed 13px, 14px and 15px. **Agreed and shipped in source: 15px/1.55** for conversation prose and desktop drafts, 17px semibold H2, 13px monospace code. | Tab titles and composer model 13px; reasoning and session metrics 12px. No root-size or hit-target change. |
| **2 · Reading width** | Previewed full width, a 920px shared column and a 720px prose limit. **Agreed: keep full width.** Already shipped. | Keep the usable width of the browser or sidebar. No new width limit or setting. |
| **3a · User messages** | Previewed the original grey, charcoal and a softer grey. **Agreed and shipped in source: `#989898`** with `#171717` text. | Keep dark text on light grey to distinguish the speakers. |
| **3b · Other surfaces** | [Current and slightly lighter](conversation-colours.png). **Agreed: keep the current colours.** Already shipped. | Keep the composer distinct from the page. Reserve colour for meaning. |
| **4 · Composer** | [Gaps around the controls · preview only](composer-gaps.png). Still to review: model/effort alignment, accounting and Send/Stop. | Can you find the next action with a multiline draft, attachments, busy input or narrow overflow? |
| **5 · Tabs** | Quiet inactive tabs. Align title, status and close controls. Distinguish focus from selection. | Switch away while work runs. A question should bring the tab back without stealing focus. Check pins, drag, overflow and completion. Leave close/delete and snooze behaviour alone. |
| **6 · Subagents** | Compare tighter cards with a grouped list. Pair task and latest activity; align model, elapsed time and cost. See the [earlier row study](../subagent-rows/README.md). | Try one, four and many agents. Find the blocked one, inspect a child, return and reopen folded work. Keep unavailable figures honest. |
| **7 · Secondary surfaces** | Apply the agreed rules to one picker and its popover first. Then review settings one section at a time. | Check keyboard access, hover travel into nested detail, touch dismissal and empty/error states. |
| **8 · Identity, optional** | Compare one restrained accent or signature detail against neutral. | Does it help recognition without competing with questions or warnings? Keeping neutral is valid. |

## Preview and verification

- Extend the [style lab's real workspace](../../../source/ui/tests/mockups/style-lab/main.tsx), not a second UI. Add only the sample needed. Use [browser fixtures](../../../source/ui/tests/browser/) or the [isolated transcript host](../../../source/ui/tests/browser/TranscriptHost.ts) for live states. Never use a real profile for tests.
- Compare the same content, viewport and scroll position. Before shipping, check desktop and narrow widths, zoom, contrast, keyboard focus and reduced motion as relevant. Preserve drafts, reading position and responsiveness during streaming, resizing and font load. Run [focused local checks](../../development/ui.md#toolchain-and-checks); record gaps.

## References by purpose

- [Linear](https://linear.app/) and [Zed](https://zed.dev/): hierarchy and scannable technical density.
- [ChatGPT](https://chatgpt.com/) and [Things](https://culturedcode.com/things/): reading rhythm and when detail can disappear.
- [Raycast](https://www.raycast.com/) and [Arc](https://arc.net/): keyboard feedback, menus, tab movement and continuity.
- [T3 Code](https://t3.codes/) and [Codex](https://openai.com/codex/): compare the same task. What needs attention, what's running, what changed? Borrow useful cues, not permanent side panels.
