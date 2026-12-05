# Transcript architecture

Durable source and execution facts live in SQLite. The transcript renders that history at the reader’s saved position, or at the latest exchange. The render cache, watches and browser state are disposable. A cache miss never changes history, grants access or reruns a tool.

The browser uses one transcript watch per page. The disposable cache is versioned independently of the durable database.

## Formatting and storage

The server reads an indexed range of committed entries and batches the row facts needed for that range. It releases database reads before formatting or encoding replies. Tool labels, child titles/model/cost, work disclosure metadata and managed image dimensions travel with the row. Detailed tool output, compaction summaries and image bytes are read only on demand. Metrics use their own usage summaries and lightweight events; formatting is not on the execution or metrics write path.

Markdig parses each committed message as a whole, so references, fences and list/table structure are resolved before slicing. The server emits independently renderable Markdown blocks with stable IDs, content stamps, source ranges and container context. Blocks are limited to 16 KiB encoded. Large structures split on meaningful content boundaries. Exceptional link and presentation metadata are bounded; a giant reply still renders as Markdown. An unformattable reply reports a specific failure instead of flashing source text.

Ordinary misses share two scheduling slots. A long message is formatted on a separate, serialized background lane so it does not block ordinary viewports; intermediate revisions can be coalesced. The final format follows the same path. A huge whole-message parse can exceed ordinary CPU and temporary-memory targets; there is no hard heap ceiling. Reads and publication are fenced against edits, retractions and closure.

The host opens one projection reader over the store's bounded source reads and drains it before closing the store. The projection owns the optional profile-local cache, which stores compressed packs and a source/offset index in a separate versioned SQLite database. The formatter version and committed source identity fence reuse. Incomplete generations and invalid data are misses. Storage reports committed history retractions after edits, provisional response removal and closure, including each removed descendant. The projection evicts derived data and queues disk cleanup; the publisher fences affected watches. These notices carry no render instructions and do not perform cache I/O. The cache is bounded and expendable: corruption or disk pressure does not require changing the durable schema or deleting history. Derived files can contain private transcript data and are not an archive or a secure-erasure boundary.

## Watch and reveal

An admitted page opens `/api/events` and registers its open primary chats. `POST /api/events/{streamId}/transcript` sets its transcript watch. It selects a primary chat or a child whose registered root owns it. A child can be inspected after its execution ends without recreating the execution. The page sends a tail, source anchor, indexed seek or adjacent cursor, along with viewport dimensions and fold choices. Increasing command numbers supersede older requests, including a clear command. Only the currently authorized watch publishes transcript frames to that page. The projection resolves the visible anchor and neighboring edges in the same bounded window; hosting encodes those edges as wire cursors. Live session notifications wake the watch for ordinary appends and control changes without claiming a history write occurred. Child summary updates (assignment, title and usage) can also wake the owning viewport.

The server sends a bounded snapshot and ordered splices for its exact preceding board. A multipart update carries its row/control facts together; application is atomic after all pieces arrive. Measured coverage is required before reveal, not merely receipt of a response. Frame/epoch gaps, reconnect, late invalidations and watermark mismatch trigger a fresh bounded watch. Slow subscribers are reset; there is no replay log or separately fetched Markdown dependency chain.

A tab change or subagent inspection is a held switch: the previously applied pane, selected tab and composer target stay together until the destination viewport is measured and ready. This switch behavior is distinct from local scrolling. Scrolling the displayed pane responds through the ordinary native scrollport; it is not held while a distant destination is sought. The scrollbar range represents loaded content only, not an estimate of the full transcript. The browser mounts a bounded band of rows and trims offscreen rows as the reader moves. Source identity, UTF-8 offset and pixel offset retain position across updates and resize. The viewport does the compensation itself with browser scroll anchoring disabled.

As the reader approaches a loaded edge, the page requests the next indexed window with overlap around the exact source anchor and pixel reading point. It reads ahead in the same pane while preserving that point; an arriving window must cover the current reading point. If the reader has moved outside the overlap, the next read starts from the new exact source anchor. Reaching an edge while a read is pending shows loading; a failed read can be retried. Home and End use native scrolling over the loaded extent and do not synthesize a seek through unloaded history. Jump to latest is an explicit placement at the true tail and restores follow. Work folding and Jump to latest target the displayed conversation and supersede a tab change that has not yet been revealed. Only reading intent detaches follow; Send also restores it.

Scrolling records and saves the exact source anchor and pixel reading point without notifying chat-wide subscribers. A seek that does not own the watch cannot change the saved position. Follow transitions and explicit placement still notify subscribers.

A same-chat reading seek retains confirmed indicators and execution controls while its destination is measured. Stop names the confirmed execution and expected action; the server rejects a stale target. Actions that depend on the applied viewport, including input placement, still require the current watch. Unconfirmed cached boards, disconnects and history invalidations do not supply those values.

A pending Ask User tray stays pinned above the composer. The native scrollport extends beside the tray and reserves matching space after the last row, keeping the scrollbar reachable down to the composer without changing the scroll range. Coverage and visibility use the message area above the tray.

When a bounded board contains the destination but does not fill the viewport, the page requests more coverage toward the measured shortfall and remeasures at the same destination. A short transcript at its real edges is already complete. The 192-block safety ceiling is separate from cache reuse; Markdown, frame bytes and client memory retain their existing bounds. Coverage that cannot fit those budgets reports a limit, does not publish a clipped offer as complete, and keeps any usable board already on screen.

On revisit the page may stage a known board at its saved anchor before the current watch is confirmed. It advertises up to 96 exact block IDs and stamps; the publisher sends block bodies only for misses. The board is last known until reconciled; it cannot enable current-only actions or settle input. If a reference is missing or invalid, one fresh watch omits the hints. Closed or invalidated boards are removed. The browser accounts for applied and in-flight data against a 12 MiB estimate, active plus at most three recent boards; hidden pages clear their watch and trim to 4 MiB. These are accounting constraints, not resident-memory guarantees. Pictures have separately bounded lazy decode work.

Send acknowledges locally and restores follow without waiting for formatting. During a held switch it goes to the displayed composer, then reconciles using the original submission ID and durable receipt. Pending, accepted and placed states stay distinct; only ordered placement makes input part of the transcript. A missing response is reconciled, not silently replayed with a new ID.

Open tabs, order and pins are host-wide. Reading positions, active tab, drafts and watch state are browser-local. Multiple pages can reuse immutable formatted content without sharing watches or selection. Closing a tab does not select a hidden working session.

## Qualification

The targets are next-paint input feedback, 100 ms p95 from committed output to visible text, a 33 ms warm return and a 100 ms cold open, with no transcript-attributable task over 50 ms or settled layout shift. Test warm, valid-disk and ordinary-miss opens separately, including throttled Chromium. A huge first format, host startup and page navigation are reported independently. Synthetic desktop runs are not a physical phone/LAN trial or a resident-memory qualification. See the [feature guide](../features/transcript.md) for what readers can do.

These are qualification goals, not measured system limits:

| Layer | Initial budget or behavior |
| --- | --- |
| Server hot set | ≤24 MiB accounted; ≤1 MiB optional retained blocks per watched chat. Drop speculation under pressure. |
| Server work | ≤16 MiB extra for scratch, queues and serialization. Target ≤5 ms CPU per scheduling slice and ≤5 ms read-connection hold per viewport/metrics read at p95. No speculative formatting or polling without writes or watches. |
| Server disk | 256 MiB soft / 320 MiB hard, including temporary files; byte-LRU packs, favoring current tails and anchors. Never delete raw data for cache pressure. |
| Browser visible page | ≤12 MiB block/height data including staging across active and up to three recent chats; ≤24 MiB estimated decoded images, at most two decodes. Target ≤2,000 mounted transcript elements for an ordinary viewport and ≤8 ms per scheduled main-thread work slice. |
| Hidden page | No mounted hidden chat DOM beyond active transitions, image decodes or transcript jobs; trim retained transcript data to ≤4 MiB. Eviction may make a return cold. |

Latency gates are p95 under the stated conditions; long tasks, settled stability and correctness are per-trial gates. Report p50/p95/max and trace breaches, viewport, refresh rate, fonts, RTT and throughput. Exercise 5 MiB mixed Markdown and single huge constructs, RT37 ×10 across switchable chats, 200 subagents, 20 workspace chats, concurrent writers and multiple actual browser tabs. Measure requests, bytes, CPU, database hold and wait, live lag, managed and JS heap, DOM and process working sets through repeated switches and idle recovery. Hot-layer growth must not scale with whole history. Use owned test profiles, not live data.
