# Transcript architecture

This is the agreed target for replacing transcript loading and rendering, not a description of the delivered implementation. The [transcript feature guide](../features/transcript.md) describes current behavior and requirements that remain in force.

## Decision and scope

Render the saved reading position, or the latest exchange, as complete rows on first reveal. Keep the previous consistent view, its tab and composer target together until the replacement is ready. There is no transcript spinner, empty row shell or placeholder text; an image may show a small wheel inside its reserved box. On terminal failure, show a specific error and Retry. A retained view during reconnect is last known, not proof of freshness.

SQLite history and execution remain authoritative. Preserve compaction, edits, inspection, keyboard and touch access, whole-history navigation, existing provider Markdown and image security policies. Full-history search, browser Markdown parsing and browser disk caching are out of scope. Urd is a long-running background process; the derived server cache survives restarts but is never the source of truth or an authorization source.

Open chats and pins remain shared across devices. Reading position, follow, active tab and drafts belong to each device. Clients share immutable content but each keeps its own watch and reconciliation state. This work does not change working-session selection policy.

## Projection and cache

The server projects committed source and row facts into typed blocks; the browser renders one virtual list. Batch source ranges and row facts on separate read connections, release connections before formatting, compression or fan-out, and keep metrics independent of formatting. A single writer commits changes. Usage rollups and pushed metrics replace polling.

Format each message as a whole with the existing Markdig pipeline, regardless of size. Coalesce committed changes into latest-only, single-flight work, deduplicate across watchers, and fence publication against current source identity after edits, retractions and closure. Prioritize requested viewports and watched tails over warming. Huge parses run serially in the background below viewport priority; slower formatting can publish fewer intermediate revisions, but the final projection is cached. Formatting and cache writes must not backpressure execution. Whole-message parsing resolves late references without per-construct checkpoints or reference repair. Do not use isolated format workers.

Preserve the existing Markdown, link, HTML and image policies. Cap only exceptional optional link, image and code metadata to keep slices self-contained: for example, an overlong link destination leaves formatted link text without a hyperlink, and overlong titles or highlighting languages are omitted. Do not fetch deferred metadata or substitute plain text for the message body. Pathological depth or runaway formatting is an explicit formatted-view failure, not a raw-source fallback.

Every typed slice is independently mountable and at most 16 KiB encoded including metadata. A slice carries identity, representation version, order, kind, entry/message identity, applicable half-open absolute UTF-8 source span, geometry hints and render data. Slice large constructs by rows, items or lines, then word or Unicode boundaries as needed; preserve container context, table widths, numbering and source anchors. IDs derive from immutable entry identity and deterministic slice keys; content stamps support reuse. Saved anchors use entry identity, source offset and affinity plus pixel offset, not list rank or parser-local IDs. Index whole-history seeks; a distant jump need not load intervening bodies.

Tools, subagent calls and results are typed blocks. Batch-resolve labels, child identity, known title, model, cost and grouping rather than issuing row-by-row browser reads. A genuinely unnamed live child uses an honest stable identity followed by a real title-change delta. Scope provisional tool drafts to process epoch and provider attempt; promote by call identity or remove on retry, Stop, failure or settlement. A fresh snapshot replaces the draft set. Compaction is an inspectable marker; original history remains. Worked-for is a fold marker and group range in the same list, with existing eligibility and duration semantics. Load detailed tool results and child transcripts on demand.

Images use stored dimensions and footprint as row facts. Reserve their exact layout space before reveal; lazy-load near the viewport and release decoded resources liberally. Arrival must not resize the row. Preserve private image scoping, unavailable-image behavior and the existing external-image policy; do not silently fetch remote URLs.

Use one disposable, versioned profile-local render cache, with independently compressed pages in packs and an indexed manifest mapping source spans and block keys to offsets. Avoid a file per block or rewriting a whole transcript on append; initial pack target is 128–256 KiB compressed. Mutable row facts and streaming revisions remain separate from immutable payloads. Publish complete packs before atomically replacing the manifest pointer; validate versions, lengths and checksums and ignore partial or unreferenced files after a crash. Disk full, corruption, cache loss and formatter upgrades are misses, not history failures. Rebuild requested ranges first, then warm likely anchors and tails when idle; do not scan every transcript on startup.

Remove obsolete manifest references promptly and compact or sweep affected packs; a racing build must not expose discarded content after an edit or restart. Authorize reads against current facts, not cached files. Derived files contain private transcript data but are neither archives nor secure erasure. Formatter changes get a new cache version without a database migration.

## Watches and input

A fresh watch supplies a tail or stable source anchor, viewport size, approximate width and fold choices, and receives one coherent revision-fenced viewport over the existing `/api/events` connection without a preliminary snapshot/locate/pieces chain or dependency fetches. Include publisher epoch, history and formatter versions, sequence baseline, target and anchor, ordered self-contained blocks, coverage and coarse geometry, fold projection, authoritative pending input and drafts, status, compact metrics and visible row facts including known child titles and image footprints. Deliver bounded frames, initially at most 128 KiB decoded or 96 blocks per frame; reveal only after all required viewport coverage is complete. Overscan follows later.

Each watch owns one ordered board. Send consecutive, atomic splices against that watch's exact preceding board, with complete resulting row facts; do not apply a patch to a different anchor or fold window. Offscreen changes may omit bodies while advancing the sequence, but visible content must be complete before application. Bound subscriber queues and reset slow subscribers. Explicit seeks and fold changes open a fresh bounded snapshot at the target; ignore superseded results. A distant jump succeeds and clears Jump only after the requested destination is visible in applied layout, or fails explicitly.

Apply only contiguous batches and ignore duplicates. On a gap, changed epoch, reconnect, queue loss or inconsistent heartbeat, obtain a fresh bounded snapshot at the saved anchor or tail. Heartbeats advertise the latest sequence and durable source watermark, including after changes stop, so a lost final publication is detected. Durable mutations advance the watermark in their transaction; compare source and published watermarks and reconcile active watches without a second durable transcript log. Do not use replay, support retrieval or a metadata side channel on this path.

Sending acknowledges locally beside the composer on the next paint, restores follow and requests the tail even if it is not ready. During a held switch, Send targets the still-displayed chat, not the pending tab. Reconcile optimistic, accepted/queued and placed states by existing submission ID and receipt routes; only ordered application of placement promotes input into durable history. A lost response is reconciled by events or receipt lookup, never by automatically submitting a new ID. Refusal and uncertainty remain distinct and recoverable; do not clear a newer composer draft. Concurrent clients' sends follow the same ordering rules.

## Browser rendering and interaction

Use one staged live surface: stage only visible rows against actual width and resolved fonts in small time-sliced groups, then atomically reveal measured content, anchor, tab and composer target. Keep the old view until coverage is complete. Overscan and prefetch are lower priority. Whole-window staging caused long tasks in the prototype; moving parsing off the client alone does not meet the responsiveness gate.

Use one segmented virtual list with segment-local spacers and an indexed whole-history scrollbar, not an unlimited DOM height or nested Markdown windows. Estimate geometry only offscreen. Cache heights by block version, effective width, typography/zoom and layout policy. One manual source/pixel anchor correction path preserves the source point through resize, fold, retraction, eviction and append; a removed anchor falls back to the edited prompt or nearest surviving point.

Only user reading intent—wheel, touch, keyboard or scrollbar drag—detaches follow. Programmatic scroll, layout and resize observation cannot detach it. Send and Jump restore follow. Keep native selection over mounted content only; long-range copy is rare, so do not build range export or selection-pinning machinery. Preserve accessible disclosure, focus, keyboard and touch operation without a nested scrollport.

Drop hidden-page transcript subscriptions, DOM and unnecessary jobs, retaining only lightweight status as needed. A warm return may show a retained consistent view immediately while reconciling; it must not claim that view is current until checked.

## Budgets and acceptance

These are initial qualification budgets, not claims that the implementation meets them. Account for transient staging, queues, layout, images and GC as well as retained data; degrade speculative work before visible content.

| Layer | Initial budget or behavior |
| --- | --- |
| Server hot set | ≤24 MiB accounted; ≤1 MiB optional retained blocks per watched chat. Drop speculation under pressure. |
| Server work | ≤16 MiB extra for scratch, queues and serialization. Target ≤5 ms CPU per scheduling slice and ≤5 ms read-connection hold per viewport/metrics read at p95. No speculative formatting or polling without writes or watches. |
| Server disk | 256 MiB soft / 320 MiB hard, including temporary files; byte-LRU packs, favoring current tails and anchors. Never delete raw data for cache pressure. |
| Browser visible page | ≤12 MiB block/height data including staging across active and up to three recent chats; ≤24 MiB estimated decoded images, at most two decodes. Target ≤2,000 mounted transcript elements for an ordinary viewport and ≤8 ms per scheduled main-thread work slice. |
| Hidden page | No mounted hidden chat DOM beyond active transitions, image decodes or transcript jobs; trim retained transcript data to ≤4 MiB. Eviction may make a return cold. |

The ordinary server-work targets still apply. A serialized huge whole-message format may exceed the 16 MiB scratch and 5 ms CPU targets; measure format duration and observed peak memory separately from viewport latency, without claiming a hard memory ceiling. This exception does not relax viewport read holds or browser gates.

Qualify production builds on a laptop and the owner's phone over loopback and a few-millisecond LAN, with separately approved access and actual isolation for LAN or private fixtures. A handset pilot after desktop correctness is provisional, not latency qualification or approval to switch. For chat-open measurements use a ready workspace; separately report browser navigation, host startup and first-ever format. Cold means no target blocks in browser or server memory: test valid disk cache and ordinary cache misses at 1×, 4× and 6× browser CPU. First-ever formatting of an unseen huge reply, and the equivalent cold miss after cache loss, are exceptions to the cold-open latency target; report time to usable viewport rather than hiding it.

| Check | Target |
| --- | --- |
| Input and Send acknowledgement | Next paint, without layout or network dependency. |
| Streaming while following | Committed text to visible paint ≤100 ms, including formatter queue and wire; measure provider chunk to commit separately. |
| Warm tab return | Next paint, ≤33 ms, with saved anchor, usable controls and no unchanged block-body downloads. |
| Cold chat open | ≤100 ms from interaction to complete in-view paint on the worst-case profile, subject to the stated huge-format exception. |
| Rendering | No transcript-attributable main-thread task over 50 ms; no visible shift after settled viewport reveal. Check pixel anchors and exact row presentation across frames, not CLS alone. |
| Correctness | No missing or duplicate input, stale terminal draft or covered-looking gap. Each seek reaches the requested destination or fails explicitly. Send during a held switch targets the displayed chat. |

Latency gates are p95 under the stated conditions; long tasks, settled stability and correctness are per-trial gates. Report p50/p95/max and trace breaches, viewport, refresh rate, fonts, RTT and throughput. Exercise 5 MiB mixed Markdown and single huge constructs, RT37 ×10 across switchable chats, 200 subagents, 20 workspace chats, concurrent writers and multiple actual browser tabs. Measure requests, bytes, CPU, database hold and wait, live lag, managed and JS heap, DOM and process working sets through repeated switches and idle recovery. Hot-layer growth must not scale with whole history. Use owned test profiles, not live data.

## Delivery and migration

The legacy transcript remains the default. The earlier v3 projected preview (`?transcript=projected`) is removed; its removal does not authorize a default switch or removal of legacy. Simplified projection remains opt-in with `?transcript=simple`, v4 watches and a separate disposable cache version. No durable migration is required for the render cache. Quantitative qualification remains incomplete, and neither the pilot nor v3 removal is acceptance of v4.

The simplified pilot stages real rows in the destination pane, measures the remaining viewport coverage, and sizes the next growth pass from that measurement. The tab switch adopts the measured surface. Overscan waits for idle time unless the reader moves. Slicing growth does not eliminate the cost of promotion: separate 6× traces still show long tasks during commit and reveal. The [desktop pilot](../features/transcript.md#simplified-desktop-pilot) does not qualify a default switch.

A revisit opens a fresh watch. A retained board can be measured and revealed at the saved position while the watch reconciles. The board is last known, not authoritative: it does not settle input or enable actions that require current session facts. A held switch still leaves the displayed chat's composer in control. If the retained board cannot cover the viewport, keep displaying the previous chat until the new board is measured.

The v4 browser retains only applied transcript data for the active chat and at most three recent chats, not hidden transcript DOM. Retained data participates in the existing 12 MiB accounting for active and in-flight boards; evict optional boards least-recently-used first. A hidden page stops its watch and trims cached boards to 4 MiB. Accounting estimates retained objects and transport staging; this does not establish a measured heap limit. Closed or invalidated boards are dropped.

A v4 fresh watch may advertise up to 96 block ID/stamp pairs from one retained board. They apply only to that session, history revision and formatter version. The server authorizes and projects the current viewport, returning references for matching blocks and bodies for misses. Ordered row and control facts still come from the server. The browser reconstructs and accounts for the complete board before accepting it; concurrent boards sharing a body do not add a second copy of that body to the estimate. An unchanged layout can be confirmed without restaging. A missing or inconsistent reference triggers one fresh watch without hints, not a partial update.

1. **Database and metrics.** Concurrent read connections with one writer, transactional usage rollups and pushed summaries replace serialized reads and polling. Derive rollups from old/new attempt contributions, including retries, estimates, interruptions, edits and closure, without double counting; detailed and time-window reporting remains on demand. Push batched dropdown and subagent summaries, with local elapsed-time display instead of per-row fetches. Schema changes require a version bump and automatic migration from the previous supported version, backfill and failure recovery on owned profiles; preserve recoverable prior data and never reset or downgrade. Measure startup backfill separately.
2. **Simplified opt-in projection.** Prove whole-message format parity, self-contained slices, live coalescing, image facts, cache loss, edit fencing and crash recovery. Check huge formatting separately and preserve explicit formatted-view failures.
3. **Watches and list.** Integrate bounded snapshots, ordered splices and time-sliced rendering. Inject stale reads, dropped final deltas, duplicates, queue overflow, restarts, history replacement, title changes and retry-draft loss. Qualify slow reads, input placement, Send during a held switch, tail, multiple clients and phone use. Roll back UI only in a build that still understands the migrated database.
4. **Accepted switch and consolidation.** The v3 projected path is removed independently of acceptance. Default to v4 only after all production desktop correctness and performance gates pass and the owner approves. Until then preserve the legacy path and its dependencies. After an accepted switch, consolidate the remaining legacy plumbing, duplicate staging, Markdown locate/pieces/context chains, nested virtualizer, row polling and loading shells as applicable. Retain indexed navigation and raw/detail reads where needed; audit consumers before retiring them. Any durable table removal requires a new migration. Repeat qualification with old paths absent.

Keep gross new production code to approximately 4,000 lines or less and tests to approximately 1,500 lines; ask before requiring extra budget. Reuse existing helpers rather than cloning paths. Track gross additions separately from estimated deletion, and finish with negative net lines after consolidation.
