# Transcript architecture

Durable history and execution facts live in SQLite. Transcript projections, watches and browser
state are disposable views. A cache miss never changes history, grants access or reruns a tool.
For reader-facing behavior, see the [transcript feature guide](../features/transcript.md); this page
owns server projection, watch/browser contracts and qualification gates.

## Formatting and storage

The response writer emits chunks of at most 16 KiB on complete Unicode-scalar boundaries. It flushes
pending text or reasoning before a provider read that would block, without waiting for the normal
100 ms deadline. A flushed prefix is provisional: retry may retract it and a replacement starts with
its own first chunk.

Committed messages are parsed whole with Markdig, then emitted as stable, independently renderable
Markdown blocks with IDs, content stamps, source ranges and container context. Encoded blocks are
bounded to 16 KiB; large structures split on meaningful content boundaries. Exceptional metadata
is bounded. An unformattable reply reports failure rather than flashing source text.

Projection reads indexed committed entries and batches the row facts for each bounded window. It
releases database reads before formatting or encoding replies. Tool details, compaction summaries
and image bytes load on demand. Large message misses use a serialized background formatting lane;
intermediate revisions may be coalesced. An unusually large whole-message parse can still exceed
ordinary CPU and temporary-memory targets: there is no hard heap ceiling.

Recheck source identity after formatting and before publishing. An edit, retraction or closure
can invalidate a read already in flight. Discard the stale result even if the read succeeded;
[frame publication](../../source/hosting/server/transcript-sync/TranscriptSyncPublisher.Watch.cs)
also requires the same active watch and chat generation. On shutdown, stop the publisher and
drain the [projection reader](../../source/backend/transcript-projection/TranscriptProjectionReader.cs)
before closing the store.

The optional profile-local render cache is a separate, versioned SQLite database of compressed
blocks and a source/offset index. Formatter version and committed source identity fence reuse;
incomplete or invalid generations are misses. Retractions from edits, provisional-output removal
and closure invalidate derived data, including removed descendants. Cache storage and cleanup stay
off the execution write path. Cache corruption or pressure can lose only derived data, never raw
history. Cache files can contain private transcript data; they are not an archive or secure-erasure
boundary. [TranscriptMessages](../../source/backend/transcript-projection/TranscriptMessages.cs)
sets the production disk budget to **256 MiB total**. The [cache class](../../source/backend/transcript-projection/transcript-cache/TranscriptCache.cs)
default of 320 MiB isn't the production setting.

## Watch and reveal

An admitted page owns one [event stream](../development/server.md#browser-event-stream)
and one [transcript watch](../../source/hosting/server/transcript-sync/TranscriptSyncPublisher.cs). The watch selects a
registered primary chat or a child whose registered root owns it, including a child inspected after
its execution ends. Increasing command numbers supersede earlier watches, including clear. Requests
carry a tail, source anchor, indexed seek or adjacent cursor, plus viewport dimensions and fold
choices. Only the currently authorized watch may publish transcript frames to that page. Keep
standalone `tool-draft` events alongside frame drafts; validate each frame draft with the shared
shape check and require its session to match the containing frame.

The server sends a bounded snapshot, then ordered splices against the preceding board. A child
summary, usage update or captured image can wake the owning viewport without advancing the
transcript cursor. Compare stamps of encoded row facts, not just entry IDs. Unchanged metadata
need not be resent as Markdown grows. Apply multi-part updates atomically after all pieces arrive.

Measured coverage is required before reveal; receipt
of a response alone is not enough. Gaps, reconnects, late invalidations and watermark mismatch
require a fresh bounded watch. Slow subscribers reset rather than consuming a replay log.

### Switching and scrolling

Selecting an open chat switches the tab, pane and composer together without waiting for a watch
response. A cold pane starts without messages. Subagent inspection and promotion of a new draft
still hold the previous view until the destination viewport is measured and current.

The displayed pane scrolls in its native scrollport while a distant window is sought; its
scrollbar represents a contiguous measured stretch, not the entire conversation. The
browser mounts a bounded row band and retains bounded height/source-anchor measurements for trimmed
rows. Width, font, fold or history changes can invalidate those measurements. Source identity,
UTF-8 offset and pixel offset preserve the reading point; browser scroll anchoring is disabled so the
viewport can compensate directly.

As the reader nears a loaded edge, the page requests the next indexed window with overlap around the
exact source anchor and pixel reading point. The new window must cover the reader's current position;
if they moved outside the overlap, the read starts from their new anchor. A pending read shows
loading at the edge, and a failed read can be retried. Home and End stay in measured space; **Jump to
latest** explicitly targets the true tail and restores follow. Only reading intent detaches follow;
Send restores it.

The page measures first-window delivery for each watch. Above 150 ms it starts edge reads within
2,000 px and requests more blocks in the direction of travel; at 80 ms or less it returns to the
normal 320 px margin and compact windows. This adapts scrolling only. Tail reads, explicit seeks,
selection growth and coverage repair keep their own sizing.

Scrolling saves the exact source anchor and pixel offset without notifying chat-wide subscribers.
A seek that does not own the watch cannot change the saved position. Confirmed indicators and
execution controls remain during a same-chat reading seek, but actions still use confirmed state
from the applied viewport. The server rejects a stale Stop target; cached boards, disconnects and
history invalidations cannot authorize actions or input placement.

### Questions and attachments

Pending questions scroll after the last message. A single editor lives outside virtualized rows so a
window replacement preserves the selected question and draft; it is hidden until the measured window
covers the tail. Only pending-question context can capture local Markdown images. Capture checks the
execution before file access and publication, confines paths to the working directory or an explicit
OS temporary-directory path, and allows up to eight targets (8 MiB each, 16 MiB total) per question.
A shared 64 MiB source-byte budget covers pending questions and in-flight reservations. The browser
reads by session, question and image key, never by path; reads bypass the transcript blob cache and
answering or stopping revokes access. No attachment is written to transcript history.

### Coverage and reuse

A short transcript at its real edges is complete. A partial board that does not fill the viewport
requests coverage toward its measured shortfall, up to a separate 192-block safety ceiling. Coverage
that cannot fit the byte or memory budgets reports a limit instead of publishing a clipped board as
complete, while keeping any usable board already on screen.

On a tab revisit the browser shows a cached board at its saved anchor while refreshing the watch.
A previously complete tail may move as newer messages arrive. The browser advertises up to 96
exact block IDs and stamps; the publisher sends bodies only for misses. If the watch confirms the
measured board, reuse it without another layout pass. Otherwise measure the replacement before
applying it. A cached board alone cannot enable current-only actions or settle
input. A missing or invalid reference triggers one fresh watch without hints. Applied and in-flight
block/height data share a 12 MiB estimate across up to 20 chats, including the active chat.
The oldest optional boards are evicted first. Hidden pages clear their watch and trim to 4 MiB.
These are accounting limits, not resident-memory guarantees. Image decode work is separately
bounded and lazy.

Send acknowledges locally and restores follow without waiting for formatting. During a held switch
it targets the displayed composer, then reconciles with the original submission ID and durable
receipt. Pending, accepted and ordered placement are distinct: only ordered placement puts input in
the transcript. A missing response is checked, not silently replayed with a new ID. Tab membership,
order and pins are host-wide; reading positions, active tab, drafts and watches are browser-local.

## Browser responsibilities

[TranscriptSync](../../source/ui/src/sessions/transcript/TranscriptSync.ts) coordinates the page watch. Keep received, staged and applied windows
distinct: receipt is not confirmation of controls or composer target. Use named navigation options
so a caller distinguishes deliberate `select`/`open` from a background read or recovery. The
coordinator decides when to start or supersede a request.
[TranscriptCoverage](../../source/ui/src/sessions/transcript/TranscriptCoverage.ts) sizes the window.
The viewport reports direction, mounted blocks and selection requirements, and owns pixel measurement
and native selection.

Staging stays in [TranscriptViewport](../../source/ui/src/chat/transcript/viewport/TranscriptViewport.tsx). A candidate must be prepared and measured on the same live
surface as scrolling and reading-position restore, with the same interaction and focus state. The
viewport decides whether it is still wanted and safe to show. Moving this staging elsewhere would
require duplicating that state to cancel superseded handoffs; it does not justify a second cache or
protocol.

## Qualification

These are open qualification goals, not measured system limits: next-paint input feedback, 100 ms p95
from committed output to visible text, 33 ms warm return and 100 ms cold open, with no
transcript-attributable task over 50 ms or settled layout shift. Test warm, valid-disk and ordinary
misses separately, including throttled Chromium. Report a huge first format, host startup and page
navigation independently. Synthetic desktop runs do not qualify a physical phone/LAN trial or
resident memory.

The resource values below are initial accounting targets, not resident-memory guarantees. Report
p50/p95/max and trace breaches with viewport, refresh rate, fonts, RTT and throughput.

| Layer | Target or current source bound |
| --- | --- |
| Server hot set | ≤24 MiB accounted; ≤1 MiB optional retained blocks per watched chat. Drop speculation under pressure. |
| Server work | ≤16 MiB extra for scratch, queues and serialization; target ≤5 ms CPU per scheduling slice and ≤5 ms read-connection hold per viewport/metrics read at p95. No speculative formatting or polling without writes or watches. |
| Server disk | Production derived-cache budget is 256 MiB total. Cache pressure evicts or misses; it never deletes raw history. |
| Browser visible page | ≤12 MiB block/height accounting including staging across up to 20 chats; image work uses a 24 MiB decoded-image budget and at most two concurrent fetch/decode jobs. An oversized visible image may exceed the budget to keep it usable. Each active surface can reuse ≤12 MiB of encoded image data; deactivation drops it. |
| Hidden page | No mounted hidden-chat DOM beyond active transitions, image decodes or transcript jobs; trim retained transcript data to ≤4 MiB. Eviction may make a return cold. |
| Viewport work | Target ≤2,000 mounted transcript elements for an ordinary viewport and ≤8 ms per scheduled main-thread work slice. |

Exercise 5 MiB mixed Markdown and single huge constructs, a long synthetic transcript repeated
ten times across switchable chats, 200 subagents, 20 workspace chats, concurrent writers and
multiple actual browser tabs. Measure
requests, bytes, CPU, database hold and wait, live lag, managed and JavaScript heap, DOM and process
working sets through repeated switches and idle recovery. Hot-layer growth must not scale with whole
history. Use owned test profiles, never live data.
