# Transcript

The transcript is the readable history of a chat. It opens at your saved reading position, or at the latest exchange. When switching chats, the existing transcript and composer stay together until the destination is ready. A failed read reports the problem and offers Retry when available. Large replies still render as Markdown, though formatting a new long reply can take longer.

## Read and navigate

- Scroll with a mouse, keyboard, touch, or the indexed history control. **Jump to latest** returns to the end and follows new output. Sending also returns you to the end. Resizing or receiving new output does not deliberately change the place you were reading.
- Reading position, active tab and drafts stay with the browser tab. Shared tab order and pins follow the host. Right-click or press Shift+F10 on a tab to pin or unpin it. Closing the selected tab does not open a working chat hidden in the dropdown.
- Select and copy rendered text normally. Browser Find can search only what is mounted; there is no full-history search. Links open only when activated. Inline Markdown includes code, tables and lists; standard GFM table pipe escaping applies.

## Work and replies

A completed run with tool work before its final answer shows **Worked for …**, or **Finished work** when duration is unknown. Activate the disclosure with click, Enter or Space. Opening it reveals rows inline in the same scrollport, with the disclosure reachable while reading the group. The choice survives switching away and back. Active, failed and cancelled runs are not folded as completed work.

Tool rows keep provider-observed order and distinguish draft arguments, calls and results. Open a row to see its input and the model-facing result. Long details first show a bounded preview; **Show more** loads the rest and **Copy** copies it. File rows expose their context actions. Selecting a subagent title opens its conversation; breadcrumbs return to the parent. Its elapsed-time control can show its report without opening the child. The transcript does not reconstruct provider data that was never recorded.

A compaction marker opens the supplied summary; earlier entries remain readable. Pending questions can be answered from their choices or with custom text without clearing the composer draft. The original question and answer remain inspectable in the transcript. Pending input appears separately until it is placed in history. Retry, stop and failure remove provisional output without treating draft arguments as durable tool calls.

Click a user message or activate **Edit message** to open its editor. Enter/Save replaces the message and later history and starts the response; Shift+Enter adds a line and Escape/Cancel leaves the history alone. A link, text selection or image action does not open editing. An uncertain save can be checked or retried with the original operation. There is no undo for a committed edit.

## Images

Pasted attachments support preview and editing before Send. The transcript reserves room for managed and pasted images where dimensions are known. It loads them near the viewport, without moving the row when the bytes arrive. Image loading and unavailability are indicated within the reserved box. Tool-returned images load on demand in inspection.

Assistant Markdown can show a supported local raster image using the session working directory for relative paths. Urd retains an owned copy during capture; reopening does not reread the original file. This applies to Markdown image nodes in assistant text, not paths in code, user text or tool output. Missing images keep an alt-text fallback. External URLs are not fetched automatically.

See [transcript architecture](../architecture/transcript.md) for the delivery, cache and watch behavior.

## Qualification status

The v4 transcript is the default; there is no query switch. Reload tabs running the old
client after an upgrade. Browser parity passed before the cutover. The owner approved the
default switch despite the measured 4× latency miss. A physical-phone trial is still
required before deployment staging.

The following loopback results are from the pre-cutover reuse pilot, not the final build.
The 24,000-entry fixture used 1280×800 headless Chromium on Windows with a 656 px
transcript viewport. Throttling applied only to the browser.

A Release run recovered both cold
markers in all 120 trials (20 per cell). Only the 1× valid-disk cell passed the 100 ms p95 target.
The misses above 100 ms at 1× were not attributed; no task over 50 ms was observed in those trials.

| Browser CPU / derived cache | Cold p50 / p95 / max (ms) | Longest observed task over 50 ms |
| --- | ---: | ---: |
| 1× / valid disk | 56.7 / 88.4 / 89.1 | None |
| 1× / ordinary miss | 72.3 / 137.4 / 163.3 | None |
| 4× / valid disk | 151.5 / 173.7 / 182.9 | None |
| 4× / ordinary miss | 175.0 / 186.2 / 190.1 | None |
| 6× / valid disk | 264.4 / 289.8 / 293.9 | 68 ms |
| 6× / ordinary miss | 301.2 / 331.9 / 336.6 | 69 ms |

Warm return to a saved marker took p50/p95 of 13.1/14.8 ms at 1×, 75.8/89.3 ms at 4× and
156.0/206.1 ms at 6× (20 per rate). The longest observed warm task was 78 ms at 6×. These are
times to visible content in the selected tab, not current Send readiness. In a separate held-watch
check the saved marker appeared before reconciliation at every rate, so waiting for the fresh
watch cannot explain that check's slower throttled reveals.

All nine audited warm watches used 24 exact references and sent no unchanged bodies or retries.
The uncompressed SSE event was 28,653 bytes instead of 46,038 bytes on first open; the returning
watch also sent 4,557 bytes of JSON. This verifies reuse in the exercised wire case. It does not
qualify the 33 ms return target, resident memory, or a physical phone.
