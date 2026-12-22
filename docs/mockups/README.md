# UI fixtures and design studies

For ongoing work, use the [conversation polish plan](conversation-polish/README.md) and
[style lab](style-lab.md). Earlier studies include [subagent rows](subagent-rows/README.md)
and [editable setup previews](setup-sources/README.md). Use synthetic chats and a dedicated
loopback port. These are visual comparisons, not implementation approval or evidence of
current behavior. See the [UI guide](../development/ui.md) for production behavior and
automated checks.

## Run a fixture

With [UI dependencies](../development/ui.md#toolchain-and-checks) installed, run from `source/ui/`:

```sh
npm exec -- vite tests/mockups/workspace-tabs --host 127.0.0.1 --port 5338 --strictPort
```

Replace `workspace-tabs` with a directory below. Open the printed address, appending the
query or fragment if needed. Stop Vite with Ctrl+C. These entry points live in
[tests/mockups](../../source/ui/tests/mockups/), outside the application bundle.

| Fixture | What to try |
| --- | --- |
| `workspace-tabs` | Current workspace tab movement and a fixture-backed close count. Reload to reset. |
| `session-close` | Compare alternative close and switch motion, e.g. `?close=tally-thud&switch=slide&glide=off`. Replay a close and check reduced motion. |
| `session-fold` | Expand a turn, scroll to a call, switch chats and return. Expansion is page-local. |
| `work-dropdown` | Scroll through 4,096 entries and fold from the sticky trigger. `#row` changes the hit area. |
| `work-openers` | Compare `?opener=original`, `link`, `plus` or `count`; `?set=contents` compares summaries of the work. |
| `dropdown-styles` | `?style=rule`, `capsule` or `ledger` changes the same inline dropdown. |
| `work-studies` | `?design=footnote&example=open`, `peek` or `sidecar` compares work details around an answer. |
| `turn-review` | `#inline`, `#outline` or `#inspector`. Find failure 3718 and inspect the end of its 50,000-line output. |
| `transcript-fold` | `#quiet` or `#updates` compares late results after a reply. |
| `codex-turn` | `#replay` steps through the transition from live work to a finished reply. |
