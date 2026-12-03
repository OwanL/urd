# Transcript architecture

This is the agreed target for replacing transcript loading and rendering, not a description of the delivered implementation. Phase 0 is complete and phase 1 is in progress. The [transcript feature guide](../features/transcript.md) describes current behavior and the requirements that remain in force.

## Decision and scope

Render the saved reading position, or the latest exchange, as complete rows on first reveal. Keep the previous consistent view and its tab and composer target together until the replacement is ready. There is no transcript spinner, empty row shell or placeholder text; an image may show a small wheel inside its reserved box. On terminal failure, show a specific error and Retry. A retained view during reconnect is last known, not proof of freshness.

Replace the transcript path rather than adding temporary fixes. SQLite history and execution remain authoritative; preserve compaction, edits, inspection, keyboard and touch access, whole-history navigation, existing provider Markdown and image security policies. Full-history search, browser Markdown parsing and browser disk caching are out of scope. Urd is a long-running background process; derived server cache survives restarts but is never the source of truth.

Open chats and pins remain shared across devices. Reading position, follow, active tab and drafts belong to each device. Multiple clients share server publications and immutable content, but each keeps its own view and reconciliation state. This work does not change working-session selection policy.

Phase 0 tested switchable large transcripts, including RT37 replicas and RT37 ×10. The owner found the prototype snappy, but prototype results are not production qualification: at 4–6× CPU throttle cold-open main-thread tasks were roughly 160–370 ms because the client staged a whole window at once. Production must stage the viewport first in time slices. The prototype used synthetic checkpoints, not a general incremental Markdown parser; the owner will qualify the result on their own phone over LAN.

## Layers and ownership

The server projects committed transcript facts into bounded render blocks, and the browser renders one virtual list of those blocks. Derived state can be evicted or rebuilt without changing history or execution.

1. **Durable facts:** SQLite owns source text, entry order, execution, input receipts, image dimensions and other row facts. A single writer commits changes; concurrent reads use read connections. Usage rollups and pushed metrics replace polling.
2. **Projection:** An incremental server formatter consumes committed source and facts, produces versioned blocks and publishes ordered changes. Formatting, compression and fan-out run outside storage and session guards.
3. **Server cache:** A disposable disk cache holds settled render records; a bounded hot set shares blocks and replay among watchers. It is not an authorization source or backup.
4. **Transport:** A per-chat publisher sends a coherent viewport snapshot and ordered deltas over the existing event connection. Explicit seeks and neighboring reads return bounded windows.
5. **Browser:** A bounded memory cache and one virtual list own local layout, source anchors, follow intent and rendering. Hidden pages release work and revalidate when visible.

## Blocks and settlement

Every block is bounded, independently mountable and part of one ordered list. A short message may fit one block; adjacent syntax units should be grouped toward 2–4 KiB of source. Target at most 256 render records and 16 KiB encoded per slice, including metadata. Large constructs must not bypass these bounds.

A block carries an ID, representation version, order key, kind, entry/message identity, applicable half-open absolute UTF-8 source span, geometry hints and render data. IDs derive from immutable entry identity and a deterministic slice key; unchanged slices retain identity across edits. A content stamp permits reuse after rebuilding the cache. Saved anchors use entry identity, source offset and affinity, plus pixel offset, not list rank or parser-local IDs.

Oversized constructs are bounded slices that render as one continuous construct: code by line ranges, tables by row ranges with stable shared column widths, lists by item ranges and giant paragraphs at word boundaries. Carry the language, numbering, container ancestry, table schema and other context needed to render each slice alone. Also split pathological single lines, cells and literal runs as needed to honor the bound. The only accepted fidelity compromise is inline formatting spanning a forced cut in a pathological giant paragraph. Do not silently degrade other Markdown to meet a budget.

The formatter retains state for the open region and accepts committed ordered text. A checkpoint settles structure only when subsequent input cannot reinterpret it, except for explicitly tracked dependencies. Newlines and provider chunk boundaries alone are not checkpoints. Match the existing Markdig grammar, including GFM pipe rules, against a whole-message oracle:

- Hold ordinary undecided paragraph lines until setext and table lookahead is resolved. An open giant paragraph uses fixed UTF-8 source-budget cuts, preferring a word boundary (or a scalar boundary within a pathological word). The selected origin, budget and fixed lookahead do not depend on provider chunks, render record counts or packing. A cut does not end the paragraph. Keep the original container origins, whitespace and mapped breaks; do not parse the suffix as new block syntax. If a late underline or delimiter reinterprets already cut text, reread the affected paragraph from committed source and replace that settled range and the frontier together. A delimiter that only affects a still-mutable header line requires no change to the settled prefix. Establish table columns from the header and delimiter, then publish complete body-row slices; keep a partial row mutable.
- For fences, emit complete code lines after the opener and retain a possible closing line until its syntax and line end are known. Track HTML block type and its real terminator; render HTML literally, not as active markup.
- Preserve list and quote container state, lazy continuations, nesting and indentation across appends. Late list looseness changes the group descriptor and affected layout, not every item's inline parse.
- Track normalized reference labels, including unresolved uses. The first valid definition wins within a message. Replace dependent slices together when a definition resolves, including image semantics. If the affected range cannot be proven, rebuild that message outside the foreground lane and measure the exception.

Forced paragraph cuts change packing, not paragraph semantics. Inline constructs that span a cut may lose or change formatting, including the treatment of delimiters and inline syntax within that crossing construct. Inline structure wholly outside a crossing construct, source text and anchors, block structure, hard and soft breaks, and link/image policy otherwise match the whole-message oracle.

Publish the mutable frontier as a replaceable typed revision; each append may revise it and settle earlier slices atomically. Stored history opens at its final projection, not by replaying streaming revisions. EOF closes outstanding containers without an unconditional full reparse. Markdig has no drop-in resumable API, so phase 2 must prove checkpoint correctness and bounded handling of pathological constructs before the replacement ships.

Tools, subagent calls and results are typed blocks. Batch-resolve labels, child identity, known title, model, cost and grouping when projecting, rather than issuing row-by-row browser reads. A genuinely unnamed live child uses an honest stable identity followed by a real title-change delta. Scope provisional tool drafts to process epoch and provider attempt; promote by call identity or remove on retry, Stop, failure or settlement. A fresh snapshot replaces the draft set. Compaction is an inspectable marker; original history remains. Worked-for is a fold marker and group range in the same list, with existing eligibility and duration semantics. Load detailed tool results and child transcripts on demand.

Images use stored dimension and footprint metadata as row facts. Reserve their exact layout space before reveal; lazy-load near the viewport and release decoded resources liberally. An image may show a small loading wheel within that box, but its arrival must never resize its row. Preserve private image scoping, unavailable-image behavior and the existing external-image policy; do not silently fetch remote URLs.

## Server cache and scheduling

Use a disposable, versioned profile-local transcript cache for settled block render records. Store independently compressed pages in packs with an indexed manifest mapping source spans and block keys to offsets; do not create a file per block or rewrite a whole transcript on append. Initial pack target is 128–256 KiB compressed. Mutable row facts, image availability and streaming frontiers stay outside settled payloads.

After commit, queue source cursors or ranges rather than whole strings. Capture bounded inputs under storage guards, then parse, compress and publish outside them. Format writes even without a watcher, prioritizing a watched live tail and requested viewport over background warming. Deduplicate work across watchers. Under pressure coalesce or discard derived work and catch up from committed cursors; slow readers and cache writes must not backpressure execution.

Publish complete immutable packs before atomically replacing the manifest pointer. Validate versions, lengths and checksums; ignore partial or unreferenced files after a crash. Disk full, corruption, cache loss and formatter upgrades are misses, not history failures. Rebuild requested ranges first, then warm likely anchors and tails when idle; do not scan every transcript on startup. Index whole-history seeks without loading an entire manifest; an unseen huge message may require an incremental pass from a safe checkpoint.

Fence publication against current source identities after edits, retractions and closure. Remove obsolete manifest references promptly and compact or sweep affected packs; a racing build must not expose discarded content after an edit or restart. Authorize reads against current facts, not cached files. Derived files contain private transcript data but are neither archives nor secure erasure. Formatter changes get a new cache version without a database migration.

## Snapshot, replay and input

A fresh watch supplies the target viewport and receives a coherent snapshot without a preliminary snapshot/locate/pieces chain. Use one logical ordered stream per watched chat over the existing `/api/events` connection. A target is tail or a stable source anchor, with viewport size, approximate width and fold choices. Registration includes protocol version, bounded known block versions and an optional resume cursor.

The first usable `transcriptSnapshot` includes publisher epoch, history revision, formatter version, sequence baseline, target and anchor, ordered self-contained blocks or verified cached references, coverage and coarse geometry, fold projection, authoritative pending input and drafts, status and compact metrics. Include visible row facts such as child titles and image dimensions. Start with at most 128 KiB decoded or 96 blocks per frame. If the viewport needs several frames, deliver bounded parts at one sequence and reveal only when required coverage is complete; overscan follows later. Never reveal a partial window and fill its missing rows afterward.

Explicit viewport requests handle seeks, folds and adjacent reads using a target or opaque neighbor cursor, expected epoch and revision, applied sequence, fold generation and bounded known block versions. Replies identify unloaded neighbors and return bodies or exact references. Pin advertised references until application; if one is unavailable, obtain its body before publication. A distant jump does not fetch intervening bodies.

The publisher assigns consecutive sequences to atomic projection batches. Subscribe and capture a journal cursor before taking a versioned snapshot; copy references under a short publisher lock and prepare data outside it. Replay changes after the baseline, or reset if they expired. Never label arbitrary current database reads with an older sequence. Durable mutations advance a lightweight source watermark in their transaction. Compare source and published watermarks on watch and resume, and reconcile active watches on heartbeat to repair missed publication without a second durable transcript log.

Apply only contiguous batches and ignore duplicates. A viewport delta replaces one contiguous range of the immediately preceding received board and brings the complete resulting row facts. Its inserted blocks can reference exact versions on that preceding board; a snapshot instead resolves against versions pinned for its request. Shared tail replay must not depend on which pins were offered, and separate anchor/fold windows must not replay patches to a different board. Keep received sequence, applied sequence and pending seek intent separate. An older seek result must be brought forward through replay or reissued; it cannot claim success or move the previous view. Clear Jump only after verifying the requested destination in applied layout. Gaps, changed epoch, expired replay, invalid references or inconsistent heartbeat cause resynchronization at the saved anchor or tail. Reconnect from the last applied sequence where possible. Heartbeats advertise the latest sequence even after changes stop. Cap replay and per-subscriber queues; reset slow subscribers rather than accumulating unbounded data. Offscreen deltas may omit bodies but still advance sequence, and visible dependencies must arrive before application.

Sending always requests the latest view and restores follow immediately. Acknowledge locally in the next paint, even if the tail is not ready; keep that acknowledgement by the composer rather than inserting it into historical rows. Reconcile optimistic, accepted/queued and placed states by the existing submission ID and receipt routes. Only ordered application of placement promotes input into durable history. A lost response is reconciled by events or receipt lookup, never by automatically submitting a new ID; refusal and uncertainty remain distinct and recoverable. Do not clear a newer composer draft. Concurrent clients' sends follow the same ordering rules.

## Browser rendering and interaction

Stage only what is needed for the viewport first, in small time-sliced groups at the actual width, then commit measured content and its anchor together. Overscan and prefetch are lower priority. The prototype's whole-window staging caused long tasks even when the server cache was warm; moving parsing off the client does not by itself meet the responsiveness gate.

Use one virtual list with segment-local spacers and an indexed whole-history scrollbar, not an unlimited DOM height or nested Markdown windows. Estimate geometry only offscreen. Cache heights by block version, effective width, typography/zoom and layout policy; resolve fonts and image footprint before staging. One manual anchor correction path preserves the source point through resize, fold, retraction, eviction and append. A removed anchor falls back to the edited prompt or nearest surviving point.

Only user reading intent—wheel, touch, keyboard or scrollbar drag—detaches follow. Programmatic scroll, layout and resize observation cannot detach it. Send and Jump restore follow. Keep native selection over mounted content only; long-range copy is rare, so do not build range export or selection-pinning machinery. Preserve accessible disclosure, focus, keyboard and touch operation without a nested scrollport.

Drop hidden-page transcript subscriptions and unnecessary jobs, retaining only lightweight status as needed. A warm return may show a retained consistent view immediately while reconciling; it must not claim that view is current until checked.

## Budgets and acceptance

These are initial qualification budgets, not claims that the prototype or implementation meets them. Account for transient staging, queues, layout, images and GC as well as retained data; degrade speculative work before visible content.

| Layer | Initial budget or behavior |
| --- | --- |
| Server hot set | ≤24 MiB accounted, including 4 MiB shared replay; ≤1 MiB optional retained blocks per watched chat. Drop speculation, then expire replay under pressure. |
| Server work | ≤16 MiB extra for scratch, queues and serialization; at most two formatter jobs. Target ≤5 ms CPU per scheduling slice and ≤5 ms read-connection hold per viewport/metrics read at p95. No speculative formatting or polling without writes or watches. |
| Server disk | 256 MiB soft / 320 MiB hard, including temporary files; byte-LRU packs, favoring current tails and anchors. Never delete raw data for cache pressure. |
| Browser visible page | ≤12 MiB block/height data across active and up to three recent chats; ≤24 MiB estimated decoded images, at most two decodes. Target ≤2,000 mounted transcript elements for an ordinary viewport and ≤8 ms per scheduled main-thread work slice. |
| Hidden page | No mounted hidden chat DOM beyond active transitions, image decodes or transcript jobs; trim retained transcript data to ≤4 MiB. Eviction may make a return cold. |

Exact rebuilds triggered by late reference definitions or other cases that genuinely require a whole-message reparse may exceed the server work budget of 16 MiB and the 5 ms scheduling-slice target. Run these rebuilds only in the background and serialized; they must not block viewport reads or other chats. On Windows, enforce a 63 MiB absolute worker working-set limit. As scoped rarity evidence, the owner reports that 0 of 535 RT37 messages were near the threshold; this does not establish general prevalence.

**Known qualification limits (2026-12-03).** Three fresh integrated Windows trials plus one preliminary trial exercised the real production watch against scratch synthetic data and loopback. A 5 MiB end-to-end watch took 5.996, 6.169 and 10.145 s; workers ran under the enforced 63 MiB absolute working-set cap, with observed private commit up to 96 MiB. Other viewports were served during the rebuild lifetime. Under pressure the worker failed explicitly, published no complete manifest for that rebuild, and a reopen served the persisted successful result. This qualifies only those mechanics, not the general server budgets, browser parity or production performance. The first-link destination dependency assertion was known and excluded from the Phase 2 mechanics trials only; its correctness qualification is independently in progress. Linux and macOS currently fail closed for required exact rebuilds because no enforced worker cap is available there. Do not default this path cross-platform until that is addressed or the owner accepts the limitation.

Qualify production builds on a laptop and the owner's phone over loopback and a few-millisecond LAN. For chat-open measurements use a ready workspace; separately report browser navigation, host startup and first-ever format. Cold means no target blocks in browser or server memory: test valid disk cache and ordinary legacy cache misses. First-ever formatting of an unseen huge reply, and the equivalent cold miss after cache loss, are exceptions to the cold-open latency target; report their time to usable viewport rather than hiding them.

| Check | Target |
| --- | --- |
| Input and Send acknowledgement | Next paint, without layout or network dependency. |
| Streaming while following | Committed text to visible paint ≤100 ms, including formatter queue and wire; measure provider chunk to commit separately. |
| Warm tab return | Next paint, ≤33 ms, with saved anchor, usable controls and no unchanged block-body downloads. |
| Cold chat open | ≤100 ms from interaction to complete in-view paint on the worst-case profile, subject to the stated huge-format exception. |
| Rendering | No transcript-attributable main-thread task over 50 ms; no visible shift after settled viewport reveal. Check pixel anchors and exact row presentation across frames, not CLS alone. |
| Correctness | No missing or duplicate input, stale terminal draft or covered-looking gap. Each seek reaches the requested destination or fails explicitly. |

Latency gates are p95 under the stated conditions; long tasks, settled stability and correctness are per-trial gates. Report p50/p95/max and trace breaches, viewport, refresh rate, fonts, RTT and throughput. Exercise 5 MiB mixed Markdown and single huge constructs, RT37 ×10 across switchable chats, 200 subagents, 20 workspace chats, concurrent writers and multiple actual browser tabs. Measure requests, bytes, CPU, database hold and wait, live lag, managed and JS heap, DOM and process working sets through repeated switches and idle recovery. Hot-layer growth must not scale with whole history. Use owned test profiles, not live data.

## Delivery phases

The replacement ships only after its projection, protocol and rendering pass the gates together. Do not patch the old transcript temporarily; remove it after the new path is qualified.

0. **Prototype — done.** The owner reviewed switchable large sessions. The custom and maintained virtualizer controls showed no consistent winner; the production adapter must be chosen and qualified, especially viewport-only staging. Prototype checkpoints and handset emulation do not prove general Markdown correctness or phone performance.
1. **Database and metrics — in progress.** Concurrent read connections with one writer, transactional usage rollups and pushed summary updates replace serialized reads and polling. Derive rollups from old/new attempt contributions, including retries, estimates, interruptions, edits and closure, without double counting; detailed and time-window reporting remains on demand. Push batched dropdown and subagent summaries, with local elapsed-time display instead of per-row fetches. Schema changes require a version bump and automatic migration from the previous supported version, backfill and failure recovery on owned profiles; preserve recoverable prior data and never reset or downgrade. Measure startup backfill separately.
2. **Shadow projection.** Build the bounded formatter and disposable cache behind an opt-in reader. Prove streaming settlement and whole-message parity, bounded pathological constructs, image facts, cache loss, edit fencing and crash recovery. Reuse existing source maps, link and image policy; do not ship a fidelity regression.
3. **Snapshot/deltas and new list.** Integrate the new protocol and time-sliced browser renderer, initially opt-in, then default after acceptance. Inject stale reads, dropped final deltas, duplicates, queue overflow, restarts, history replacement, title changes and retry-draft loss. Qualify slow reads, missing input, stuck tail, multiple clients and LAN phone use. Roll back UI only in a build that still understands the migrated database.
4. **Remove the old path.** Delete legacy transcript leases and generation cache/scheduler, Markdown locate/pieces/context chains, nested virtualizer, old window handoff, row polling and loading shells. Retain indexed navigation and raw/detail reads only where still needed; audit consumers before retiring old projections. Any durable table removal requires a new migration. Repeat qualification with the old path absent.
