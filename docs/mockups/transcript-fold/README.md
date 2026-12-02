# Folded work in the transcript

## Content-led openers

In the [work openers preview](../../../source/ui/tests/mockups/work-openers/), use `/?set=contents` to compare the unmodified reference with **Activity mix** (what kinds of calls ran) and **First step** (a preview of the first call). Each label uses the actual fixture turn. Switch to the longer chat to see the same two treatments summarize a different set of calls. The disclosures, native rows, animation and hover behavior are shared, not recreated for each choice.

## Compare inline openers

The [work openers preview](../../../source/ui/tests/mockups/work-openers/) changes only the label inside the native transcript dropdown button. Compare the original muted **Worked for …** and chevron with an explicit **Show work / Hide work** link, a duration with a **plus/minus**, and a **tool-call count**. Switch with the dropdown open or closed: the same button, tool rows, and answer stay in place. Pointer hover does not open anything.

From `source/ui`, run `npm exec -- vite tests/mockups/work-openers --host 127.0.0.1` on a dedicated port. The `?opener=` choices are `original`, `link`, `plus`, and `count`.

## Earlier dropdown styles

The [dropdown style preview](../../../source/ui/tests/mockups/dropdown-styles/) compares three treatments of the same **Worked for …** dropdown: **A · Rule**, **B · Capsule** and **C · Ledger**. It uses the same animated dropdown and workspace fixture as the switching-chats preview. Open the dropdown, then switch styles to compare the same tool rows in place. Only the CSS changes.

From `source/ui`, run `npm exec -- vite tests/mockups/dropdown-styles --host 127.0.0.1` on a dedicated port. Link to a style with `?style=rule`, `?style=capsule` or `?style=ledger`.

## Earlier layout alternatives (not dropdown styles)

The [work design studio](../../../source/ui/tests/mockups/work-studies/) puts the same finished reply in three layouts. Use **A Footnote** for numbered work notes below the answer, **B Peek** to step through calls in one compact card, or **C Sidecar** to inspect calls in a separate pane without moving the transcript. Switching designs keeps the same chat, draft and inspected turn. On a narrow screen the pane becomes a bottom sheet.

From `source/ui`, run `npm exec -- vite tests/mockups/work-studies --host 127.0.0.1` on a dedicated port. Start with `/?design=footnote&example=open` to see the short release review already open. Use `peek` or `sidecar` to link directly to the other examples; omit `example=open` to start folded. The other chat has a 26-call turn for trying longer work. The studio reuses the offline fixture transport below. All designs are mockups, not settings in the app.

## Switching chats

In [switching chats in the workspace](../../../source/ui/tests/mockups/session-fold/), open **Worked for …**, scroll to a tool call, switch to the other chat, then come back. The first turn should still be open at the same call. Close it yourself and repeat: it stays closed. Each turn starts folded. Opening reveals the tool rows downward from the button and pushes the answer below them; the button and the text above it stay in place. With reduced motion, the same change is immediate. Moving the pointer over the disclosure or its tool icons does not highlight a box or open details. Click a tool icon or activate it from the keyboard to inspect the call.

This preview mounts Urd’s `Workspace`, `Chat`, virtual transcript, tool rows and composer. The conversations, backend responses and folded message bodies are fixtures. Expansion lasts for the preview page’s lifetime, not across a reload and not across devices. Run `npm exec -- vite tests/mockups/session-fold --host 127.0.0.1` from `source/ui` on its own loopback port; it does not use a running Urd backend.

## Large inline dropdown

In the [4,096-entry dropdown](../../../source/ui/tests/mockups/work-dropdown/), click **Worked for …** above the answer, then scroll the transcript. There is no inner scrollbar. The same trigger stays at the top while its work scrolls past. Click it there to fold the work and return to that answer; keep scrolling instead and the trigger leaves with the work.

The default trigger is plain text with a chevron; `#row` gives it a full-width row without changing the interaction. From `source/ui`, run `npm exec -- vite tests/mockups/work-dropdown --host 127.0.0.1`.

Earlier explorations: [Work disclosures at scale](turn-review.md) compares an inline log, phase outline and inspector. [A turn, live and finished](codex-turn.md) covers the Codex VS Code reference.

## Earlier live-turn mockup

Two projections of the same simulated Urd conversation. **Fold all work** keeps each prompt and answer adjacent to one disclosure. **Keep updates** can also show a discovery in the conversation, with the surrounding work folded in chronological order.

The preview starts just after the answer, with the cold-reopen check still running. Choose **Pass** or **Fail** to deliver its result. The disclosure updates in place. A success adds nothing below the answer; a contradictory result adds an assistant correction, not a raw tool return. Expand the disclosure to see when the check returned. Switch variants at any point to compare the same moment, or choose **Replay turn** to watch inspection, testing and the answer appear in sequence.

The preview mounts Urd’s `ChatTabs` and `Composer` and uses the production message, tool and workspace styles. Only the transcript presentation and scenario controls are prototyped. The example is synthetic, not a finding about scroll restoration. The composer accepts a local draft but cannot send. There is no backend, storage, model traffic or change to the live transcript.

## Run locally

From `source\ui` with its pinned toolchain and dependencies installed:

```powershell
npm exec -- vite tests/mockups/transcript-fold --host 127.0.0.1
```

Open the printed loopback address. Append `#quiet` or `#updates` to link directly to a design. Ctrl+C stops the preview. The [source](../../../source/ui/tests/mockups/transcript-fold/) is a separate entry point, not part of the application bundle.
