# Folded work in the transcript

Start with the [work dropdown](../../../source/ui/tests/mockups/work-dropdown/). Click **Worked for …** above the answer, then scroll the transcript. There is no inner scrollbar. The same trigger stays at the top while its work scrolls past. Click it there to fold the work and return to that answer; keep scrolling instead and the trigger leaves with the work.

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
