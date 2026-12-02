# Reviewing a turn in Urd

This [interactive study](../../../source/ui/tests/mockups/turn-review/) uses Urd’s tabs, response headers, transcript styling and composer. The footer controls playback; it’s not part of the proposed chat UI. The conversation and checks are scripted. No session, model or backend is used.

From `source/ui` with its pinned dependencies installed:

```sh
npm exec -- vite tests/mockups/turn-review --host 127.0.0.1
```

Open the printed address to watch the turn. For a still view, append `#work`, `#answer`, `#pass` or `#fail`. Reduced-motion users start paused. The composer accepts an unsent draft and keeps it through replays.

- **Follow the turn:** User-facing work is visible as it happens. As the first answer text appears, the work collapses into one **Show work** control. Open it to see the same chronological rows. Only the test output has its own disclosure; a text-only reply doesn’t get an empty work section.
- **Inspect without losing your place:** Choose **Working**, then **Play**. Open the command output, select some activity text, or scroll back in a short viewport. The answer should arrive without closing the activity you’re reading.
- **Compare late results:** **Answer** freezes the turn with the final check still running. **Late pass** updates the work summary and its command output. **Late fail** also leaves a visible correction beneath the original answer. Neither result rewrites the original message.

These are proposals for Urd. The [Codex reference study](codex-turn.md) is separate; in particular its behavior is not the basis for the late-result rules.
