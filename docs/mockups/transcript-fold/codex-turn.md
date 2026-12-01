# A turn, live and finished

A second transcript study, based on the **Codex VS Code extension**, not the Codex CLI. It reuses Urd’s chat frame at a sidebar-like width. The earlier [two folded-work proposals](README.md) are unchanged.

## Reference behavior

- In the installed `openai.chatgpt` 26.1120.50957 webview, `local-conversation-turn` distinguishes pre-answer activity, the final assistant message, and post-answer items. A tool finishing is not the same event as an answer starting.
- `timeline-activity-presentation` contains a turn-level collapse decision. In the ordinary collapsible path, the activity can be visible before the final response; once the final assistant response starts, eligible activity collapses by default. An explicit disclosure choice, a cancelled turn, persistent items, and different presentation modes can change that. This is one concrete path, not a claim that every Codex surface or turn looks identical.
- `collapsed-turn-disclosure` uses a subdued **Worked for {time}** control with a trailing chevron. Expanding it reveals activity inside the turn; the final answer remains separate. The smaller group or command disclosures *inside* the work are a different level of detail. A text-only reply doesn’t need an empty work control.
- As a secondary reference, [VS Code’s Copilot tool inspector](https://code.visualstudio.com/docs/agents/run/tools#_review-tool-calls-and-results) lets the reader expand a tool to inspect its inputs and output. The once-per-turn transition here is based on Codex, not inferred from that inspector.

## Try it

From `source\ui` with the pinned dependencies installed, run `npm exec -- vite tests/mockups/codex-turn --host 127.0.0.1`. Open the printed address to inspect the finished answer, or append `#replay` on first load to see the transition. Use **Pause** or **Step** to stop at a particular moment. Keyboard or pointer focus on an activity control pauses playback for inspection.

**Late check** is the Urd-specific experiment. Success updates the originating call without adding a return below the answer. Failure also updates the call; the simulated assistant then posts a correction because the result contradicts its answer. Codex has a separate post-answer rendering path; this policy is not attributed to it.

The conversation, elapsed work time, and returns are scripted. Replay is accelerated, not a latency test. This mockup does not run a model or use a session database.
