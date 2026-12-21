# Conversation polish — working plan

**Resume here: 1a · Typeface.** The owner likes the direction of the [first study](proposed.png). No production changes yet. Compare **Inter and Geist Sans** in the existing [style lab](../style-lab.md), holding size, colour, layout and content constant. Keep Current available. Recommend one face and stop for that decision.

**Aim:** the calm of a writing app with the density and responsiveness of a developer tool. Keep tabs, conversation and composer. Make the answer easy to read, decisions easy to spot and work easy to inspect without permanently displaying it. Refine Urd, don't turn it into an IDE.

## One decision at a time

1. Pick up from **Resume here**. Carry forward settled choices. Don't ask the owner to review the backlog again.
2. Show the current treatment and at most two alternatives in context. Explain the main trade-off, recommend one, ask one question, then pause. Don't bundle the next case.
3. Once authorised, implement and verify just that slice. Record the choice and reason in its row, distinguishing previewed, agreed and shipped. Commit verified work separately.
4. Update **Resume here** with the next action. If interrupted, include the open question, what was checked and a durable reference. Don't rely on a running preview, temporary files or chat history.

## First study · 21 December 2026

[Current at capture](current.png) · [Proposed direction](proposed.png) — same 1200 × 765 Chromium workspace, scripted replies and four running agents. The CSS experiment combines Inter, larger prose, a 900px column, a dark prompt, quieter tabs and tighter rows. It shows a direction, not which change helped. Separate those decisions below. Narrow screens and interactions weren't tested in this study.

## Cases · all open

| Case | What to try | What to judge |
| --- | --- | --- |
| **1a · Typeface** | Inter vs Geist Sans. Consider IBM Plex Sans only if neither fits. Use local assets with licences. | Read a paragraph; scan filenames, `0/O`, `1/l/I`, models and costs. Check fallback glyphs. Today's 13px `system-ui` resolves to DejaVu Sans on the Linux test host. |
| **1b · Type scale** | Start with 15px/1.55 prose and desktop input, 17px semibold headings, 13px controls and titles, 12px secondary text and tabular metrics, 13–14px monospace code. | Distinguish reading from operating. Compare a denser reading size if needed. Use named text roles, not a blanket root-size increase. Preserve hit targets and mobile input size. |
| **2 · Reading width** | Compare a shared 900–1000px conversation/composer column with constraining prose alone. Aim for ~75–100 characters per line. Keep tabs full width. | Try long text, wide code, tables, diffs and images. Let technical content breathe. Avoid wasted margins on phones and in the VS Code sidebar. |
| **3 · Surfaces** | Compare the `#a8a8a8` prompt with charcoal `#242424`. Try page `#0b0b0b`, controls `#141414`, text `#e5e5e5`, secondary `#a3a3a3`. | The speaker is clear without outshining the answer. Check focus, hover, disabled, pending, warning and failure states. Reserve colour for meaning. |
| **4 · Composer** | Refine input insets, model/effort alignment, accounting and Send/Stop. | Can you find the next action with a multiline draft, attachments, busy input or narrow overflow? |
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
