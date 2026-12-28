# API-equivalent usage

Usage is published API-equivalent USD, not invoices or subscription charges.
There are no spend limits or enforcement policies. To trace a discrepancy, compare
[attempt accounting](../../source/backend/harness/usage/), [the stored ledger](../../source/backend/harness/storage/usage/),
[HTTP reports](../../source/hosting/server/UsageRoutes.cs) and [UI aggregation](../../source/ui/src/usage/).
For a warning beside the context count, start with [low reuse](#low-reuse-warning), not pricing.

## Capture and durability

`ProviderManager.CreateChatClient` always returns an accounting client. Every model
attempt is recorded, including direct calls without a session. Callers may attach
`UsageContext` in `ChatOptions.AdditionalProperties` to identify a session, execution
and purpose (for example, `title` or `background`); this labels accounting rather than
enabling it. Metadata is copied and removed before forwarding provider options.
Unattributed calls use purpose `model` and still appear in global totals. Provider
model tests use the same inference adapter and accounting without joining a
conversation's retry and pause policy.

Conversation exchanges, tool-loop follow-ups, overflow retries and compaction
summaries have separate attempt IDs. Each provider retry also gets its own attempt ID,
without creating a new conversation request. Waiting does not create a usage record.
Streaming checkpoints replace their own amount. Provisional OpenAI-compatible usage
snapshots replace earlier counts, even if the correction is lower. Final provider
usage replaces the estimate rather than adding another charge. Chat Completions
rejects a second final report and retains the first.
SDK transport retries are disabled.
Background tool operations do not themselves consume model tokens; model follow-ups
use the ordinary execution path.

The `usage_requests` ledger is separate from conversation
history, without history foreign keys. Editing or replacing history does not erase accounting.
Each record retains provider/connection, model, session/execution, purpose, times,
token quantities, rate source/capture date and quoted rates. Reasoning is retained
as a subset of output, never charged again. Amounts use integer nanodollars.

A compact lifetime read uses transactional rollups of the ledger. A primary includes its
own attempts and all nested helpers; a helper's lifetime read includes only its own attempts.
Unattributed usage contributes to global reports only. An active checkpoint replaces its
previous contribution, including downward corrections; a retry counts as a separate attempt.
An open request is counted as estimated if that flag is set, unknown if it has no price or a
recorded problem, and active until finished. Those counts can overlap. Recovery settles a
still-active request as estimated and unknown without changing its known cost.

Urd checks known response identities before accepting usage. A failed or incomplete
response can still supply usage without authorizing output or tool calls. Stop and
failure settle the best available counts. A terminal usage report can be measured
even when the request fails, but a partial report does not become final just because
the stream ends. After a Chat Completions error, a separate usage report must match a
known response ID and model. It remains provisional unless Urd also sees a valid finish.
Host recovery marks unfinished records incomplete without replaying requests or
inventing final usage. Checkpoints are throttled to 250 ms; a crash can lose progress
since the last checkpoint. Provider-reported usage lost in a disconnected stream
cannot be recovered automatically.

Usage records follow the [durable-data policy](../../AGENTS.md): future upgrades must preserve
them from schema 36 onward. Use isolated profiles for verification, never an active user profile.

## Closed-session retention

The detailed ledger supports accounting while a session is open and remains
independent of transcript edits. Final closure has a separate retention boundary:
the delete transaction replaces the closed chat and its helpers' detailed request records
with a compact session summary (times, token counts, cost and error counts) and removes their
live rollups. If any request was still active at closure, it is archived as estimated and
unknown rather than active. Global totals
retain start time, provider, model, purpose and numeric amounts, but no session, execution
or request identity. Closing a chat therefore neither erases costs from their original
reporting windows nor leaves a readable conversation or per-session request archive.

## Pricing and uncertainty

### Matching a model

The [reference catalog](../../source/backend/harness/usage/ModelPriceCatalog.cs) attaches
one text rate card to a canonical model ID, not
one rate per serving provider. It prefers a maker's Standard listing, then a
paid OpenRouter listing for the same base model, then a single Standard listing
from Mistral, then a single unambiguous Standard listing from Copilot or Ollama Cloud.
Free listings and rates that require peak/off-peak or unsupported text pricing rules are not used. Subscription,
regional, batch and optional service-tier adjustments are not applied.

Model IDs and aliases are matched locally. Verified OpenAI/ChatGPT, Copilot,
Ollama Cloud and OpenRouter endpoints get their own ID namespace. A canonical ID
or a unique full name can also resolve without a provider namespace. Case, spaces
and ordinary hyphens are ignored for normalized matching; version separators and
variant names are retained. Urd does not maintain its own model aliases. If an official
OpenAI response reports the exact requested feed ID followed by `-YYYY-MM-DD`, its
own feed entry takes precedence. Only when that response ID is absent can the attempt
use the requested model's rate, marked as an estimate. The date alone establishes no
identity. Ollama IDs ending in `:cloud` or `-cloud` can also look up their base ID.
On compatible Ollama endpoints, model refresh can read the daemon's `/api/tags`
for the cloud target. A reported `ollama.com` target takes precedence for pricing;
it does not change the selected or requested ID. The optional metadata read stays
on the configured server and does not forward an API key.

Ollama lookups can match numeric size tags such as `:20b` to `-20b`. With a
reported cloud target, purely numeric tags can match the corresponding hyphenated
ID too. These lookups keep the full tag. An explicit ID linked by Models.dev to a
single canonical model can resolve when normal matching fails. Other variant tags
remain significant. Collisions and missing rate cards stay unknown; there is no
nearest-name or model-prefix guessing.

### Reference data and offline use

Urd fetches rates from the public [Models.dev v2 chat feed][models-feed]. It ships
no starter prices or rate overrides. At startup it reads the profile's `model-prices.json`.
If the cache is missing, invalid or at least 24 hours old, a shared download starts in
the background without delaying requests. Lookups can also trigger a refresh on a miss
or after 24 hours; retries are limited to one attempt per 15 minutes after completion.
The GET sends no model IDs, connection details, credentials or prompt data. The same cache
stores release dates, model series, canonical IDs and image input support for exact provider
listings, including unpriced listings. Upgrading a rates-only cache keeps its prices usable
while fetching the added metadata in the background. Don't infer missing model coverage
from a failed refresh.

On a fresh offline install, costs are unknown. After the first successful download,
the last valid fetched catalog works offline, even when stale. A failed download,
import or cache write does not replace it. The cache is separate from the usage
ledger. Shutdown cancels and joins any refresh before releasing the profile lease.

### Pricing an attempt

Input, cached input, exclusive cache-write buckets and output are priced separately,
including a supported long-context breakpoint. The supported write buckets are
30 minutes and 12 hours for OpenAI, and 5 minutes and 1 hour for Copilot's Anthropic
Messages route. That route uses the 5-minute ephemeral lifetime; an aggregate-only
write count goes in that bucket, while an explicit breakdown uses its reported
lifetimes. Other cache TTLs, audio and unknown pricing dimensions are not silently
priced as ordinary text.
Invalid or missing quantities remain unknown. An attempt keeps its quote unless the
provider reports a different model ID. While unpriced, it can pick up a newly
fetched rate at a streaming checkpoint or at settlement, without waiting for a
download. Settled quotes, including unknown ones, are not recomputed. A wider
catalog does not imply support for new provider routes or new tokenizers.

[models-feed]: https://models.dev/experimental/v2.0/api.json?type=chat

### Live estimates

Live estimates use local o200k text BPE with approximate message/tool framing.
On the Anthropic Messages route, the opening output count is provisional. Visible
text can raise its estimate using o200k as a proxy, not as Claude's tokenizer.
This does not estimate Claude input or hidden output. Final reported output wins,
even when it is lower than the visible-text estimate.
Missing cache decisions are provisionally quoted as uncached input, but their
recorded quantities remain null. A malformed cache count, a total that disagrees
with input plus output, or a reasoning count greater than output leaves the
attempt unpriced. A Chat Completions output-limit failure can still report
usage in the next usage-only chunk; reading that chunk does not complete the response
or authorize a tool call. Images, unsupported content, hidden reasoning
and unknown tokenizers are not fabricated from character ratios. Streamed output
is buffered within a fixed limit and tokenized at checkpoints, not on every delta.
Without observed output, a successful finish or reported usage, no final monetary
quote is invented.

**The 5% live-accuracy target is not established.** Local deterministic checks cover
accounting and normalization, not live-provider accuracy. Cache decisions and
hidden output are unknowable while providers withhold them. Do not present these
estimates as a 5%-accurate measurement or a final charge. Live provider qualification
would require separately authorized requests and a representative reference corpus.

## Browser and HTTP

The composer shows the primary session’s lifetime cost, including all nested helpers
and auxiliary calls attributed to them or the primary. Its Session popover uses the
same scope for provider and model costs, followed by cost sources.

The 24h and 7d totals cover the last 24 and 168 hours across the whole workspace,
including unattributed requests. They count each attempt once by start time, not by
adding session totals. Both global windows are available in the composer popover
without changing the Session chip.

History shows cumulative cost by provider. Its legends reveal model totals on hover,
focus or click. Focus the chart and use arrow keys, Home or End to inspect samples;
the per-point model breakdown is readable HTML. Escape dismisses
the nearest detail first. Request records and rate provenance remain available through
the API, not a ledger accordion in the cost tooltip.

The popover fetches only the selected scope. It reserves space on open and keeps the
previous panel height while switching scopes, never the previous scope’s figures. A known
chip total stays visible for its own scope, marked stale if its refresh failed. Placeholders
for missing details fade in over 50 ms without delaying results. Inspection snapshots stay
fixed until the scope changes or the popover reopens, while the cost chips continue refreshing.

Chart.js loads on demand; charts and listeners are destroyed on close. Amounts display
without estimate markers or unknown-request suffixes. Totals and charts include available
estimates and omit unpriced usage; a dash marks unavailable amounts. The cost popover
notes when totals may be incomplete. Failed chip refreshes retain stale values. Hidden
documents and inactive session views do not poll.

`GET /api/usage?sessionId=<guid>` reads the primary and its descendants, or just that
helper’s own requests if given a helper ID. Global reads require finite ISO
`from`/`to` timestamps spanning at most 31 days. Both range bounds are inclusive;
requests are attributed by start time. Add `detail=false` for totals only. Without a date
range this uses the session's rollup or the retained closed summary. Detailed and ranged
reads still use the request ledger or closed archives, not the lifetime rollups. Detailed
responses bound breakdown/history to 64 entries and recent requests to 20. Overflow
provider/model/purpose groups become an explicit `isOther` aggregate, conserving all
amounts and counts. Each history interval includes the same bounded breakdown identities;
its timestamp is the last observed request in that occupied bucket. The chart trims
empty time before and after activity. Totals cover the complete selected range. The one exception: a
session read that only partly overlaps a closed session reports `totalsComplete: false` instead of
credible totals, because closure retained lifetime totals only; do not read the returned zeros as usage
in that range. The route uses ordinary browser admission
and private/no-store response rules.

## Prompt-cache measurement

The composer's Context window tooltip shows **Last turn** and **Session** cache
percentages with uncached input counts. It reads on open, not with the cost chip's
polling. Results based on only some requests are marked partial.

`GET /api/usage/prompt-cache?sessionId=<guid>` reads the session's settled
conversation requests, including tool-loop follow-ups and settled requests in active,
failed or cancelled runs. It excludes active requests and auxiliary purposes such as
compaction, pruning and title generation. `lastTurn` is the latest completed user-input
or continuation run, selected independently of whether it reported cache usage; it is
null if no such run exists. Session closure removes the detailed ledger.

Each aggregate reports total eligible requests and the subset with a valid measured
input/cached-input pair. Input must be positive and cached input must be between zero
and input, inclusive. An explicit zero cached count is measured. An estimate of the
input count is not a measurement, but unknown cost, output or cache-write counts do
not exclude an otherwise measured pair. Older records without input provenance still
require complete reported usage. The token totals sum only measured pairs, so the
weighted cache percentage is `100 * sum(cached input) / sum(input)`, not the average
of request percentages. A zero denominator means unavailable, not a cache miss.
Cached input tokens still occupy context; reuse does not make them free context space.


## Prompt-cache behavior

### Provider-side reuse

A prompt cache is provider-managed reuse of an eligible prefix of model input.
Eligibility and matching are provider- and route-specific. The effective prefix
can include system/developer instructions, serialized messages, tool definitions
and ordering, and other request configuration; unchanged conversation text alone
does not establish a match. Providers decide whether and how much input to reuse.
A cache key or session identifier may influence routing or partitioning where a
route supports it, but is not a command to write or read a cache.

A positive cache read is established only by provider-reported cached-input usage.
A zero, missing or unavailable count is not evidence that the provider attempted
a lookup and rejected it, nor does it identify why no reuse occurred. A cold
request reporting zero cached tokens is not proof that its prefix can never be
reused later.

### Urd prefix stability

During ordinary continuation and dynamic capability discovery, Urd aims to retain
already-sent model-visible content and append new content rather than needlessly
rebuilding an earlier prefix. This is an eligibility-preserving design direction,
not a guarantee that the wire representation remains identical or that the
provider retains the cache.

New starting contexts place shared and role guidance first, then scoped instruction
documents, selected skill references, and finally the runtime environment with its
timestamp last. Document precedence is preserved. Existing boundary snapshots are
not reordered; fresh sessions and contexts rebuilt after compaction use the new order.
Tool declarations remain separate API inputs whose effective placement is provider-owned.

Changes to instructions, messages, attachments, tool definitions/order or request
configuration can change the effective prefix. Explicit history edits and
compaction are supported context boundaries; they can change or shorten what is
sent. Reopening a conversation rebuilds context from durable history. Any reuse
then depends on the rebuilt request matching what the provider recognizes.

HTTP full-history replay and same-connection continuation are different transport
representations of conversation state. The built-in ChatGPT and OpenAI API-key routes
prefer a per-run WebSocket for main agent requests. Continuation sends only appended input
when Urd confirms that the prior request configuration, input and completed
output match the rebuilt prefix. Otherwise it sends full input without a previous
response ID. This transport optimization is not itself a prompt-cache hit and is
not required for replay correctness.

### Identity and scope

On the built-in ChatGPT route, ordinary conversations send the durable session GUID
as a `session-id` on the WebSocket upgrade or HTTP request; child sessions use their
own GUID. It is stable across reopen for that conversation. Auxiliary calls, probes,
API-key routes and custom routes do not inherit this behavior. The identifier is a
provider-facing correlation or affinity hint, not authentication, a cache guarantee,
a cross-route key or a billing entitlement. Do not reuse it across account or project
boundaries.

On Copilot’s Anthropic Messages route, conversation requests mark the last tool
and system blocks and the last eligible block (text, image or tool result) in each
of the two most recent user messages on the wire. The tools precede the system text
in the cache prefix, so unchanged tools can still be reused if the system text changes.
The earlier history breakpoint keeps a previous write discoverable even when a new
turn adds more blocks than the latest breakpoint can look back. Urd sends at most
four ephemeral breakpoints and leaves assistant replay (including signed thinking)
untouched. It does not send a session ID or opt auxiliary requests into caching.
[Anthropic documents](https://platform.claude.com/docs/en/build-with-claude/prompt-caching)
a five-minute default lifetime, model-specific minimum prefix sizes and a 20-block
lookback for finding earlier writes. Live Copilot tests confirmed writes and reads at
the fixed prefix; growing-history reuse has not yet been verified live.

Other providers and routes have their own cache semantics. Do not generalize a
ChatGPT-plan observation to API-key, custom, or other provider traffic without
qualifying that route. Urd does not promise cache retention duration or expose a
local prompt-cache store.

### Low-reuse warning

The context indicator warns when measured cache reuse is below **60%**, weighted
by input tokens, across at least two comparable continuations after the first
request. Click the triangle for the sampled totals and coverage. The context
count and Compact action are unchanged. The Last turn and Session rows do not
use this filter.

[PromptCacheMonitor](../../source/backend/harness/usage/PromptCacheMonitor.cs) requires
consecutive successfully completed requests with valid
provider input and cached-input counts. Urd compares bounded fingerprints of the
actual full-history request: the latest request must append to the preceding
input without changing the earlier input or request configuration. The preceding
measured input must be large enough, and account for enough of the new request,
to make the threshold meaningful. Urd starts over after a prefix, model, account,
provider or context boundary change, a cold gap, or missing or uncertain data.
The comparison state lives only in the open session and does not retain the
prompt text. It starts cold again after reopening.

Only full-history HTTP requests are compared. All WebSocket requests and routes
with unqualified cache reporting do not trigger this warning. A custom Responses
adapter can report a zero even when it has no native cache count. Custom Chat
Completions and Copilot’s OpenAI-compatible routes need a positive reported cache
count on the comparable prefix before low reported reuse is actionable. The
warning does not identify why reuse was low or predict future savings.
