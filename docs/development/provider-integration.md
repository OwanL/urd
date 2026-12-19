# Provider integration — working comparison

19 December 2026 · Research and offline trials, not a migration decision. [Providers](../features/providers.md)
owns current behaviour and qualification; [usage](../features/usage.md) owns accounting.

**Keep the Microsoft.Extensions.AI (MEAI) caller and existing logins.** In offline tests the
previous adapter returned two tool calls despite an error in the stream, but rejected a
scripted usage trailer matching OpenRouter's documented format. Both cases now have
[regression coverage](#verification-after-the-adapter-changes) without changing transports.

1. Keep Chat Completions validation and scoped replay in Urd. **No tested package replaces those
   checks.** [PiSharp.AI](#pinned-package-trials) caught the embedded errors but let an
   output limit followed by a tool finish become a successful tool response.
2. Make connect → discover → select one server-owned flow. A provider preset should be
   sufficient for a known protocol and login. A new wire format needs a tested adapter.
3. Measure draft visibility separately from request bytes. Prefer [incremental WebSockets](#when-a-websocket-actually-saves-work)
   for main tool loops on the two built-in OpenAI Responses routes, not compatible endpoints in general.

The original [offline experiments](#what-the-experiments-show) used Urd at `94f329e7` and
isolated .NET 10 package projects with scripted transports and dummy credentials. Catalog
comparisons used public data. The later `93bea96d` comparison, local trials and older live
observations are reported separately.

## Comparison at a glance

| Option | Setup and secrets | Account discovery | Picker metadata | Stream and transport |
| --- | --- | --- | --- | --- |
| Official .NET + MEAI | Reuse Urd logins and vault | Per-vendor calls | Varies by endpoint; no common rates | Existing SSE path; inspect native events for replay |
| PiSharp.AI | Inject credentials; bypass Copilot login | Packaged models, not live grants | Snapshot plus thinking mappings | Indexed tool fragments and opaque replay; cached socket path for Codex |
| Pi.Ai | Separate C# port; avoid ambient credentials | Filters configured lists; refresh hooks | Embedded limits, effort and tiered costs | Indexed calls; separate event queue; Codex socket |
| Pi AI (TypeScript) | New Node process and secret handoff | Provider-specific filters and helpers | Broad generated catalog; updates outside core | Useful reference; Codex socket, plus process overhead |
| LlmTornado | Instance per connection; avoid default Codex token file | Explicit model requests | Some rich capabilities, no common price | Native Responses socket candidate; error and signature gaps |

These are [source findings](#where-a-library-fits), not measured latency rankings. None of
these options turns successful authentication into a universal list of usable models.

## Setup and picker acceptance criteria

Compare each option against one user journey, not the size of its provider list:

1. **Choose subscription, API key or local/custom server** in onboarding, Settings or the CLI.
   Show the destination and billing route. Never fall back from a subscription to a paid key.
2. **Hand the private step to the user.** An agent can add the binding and inspect status;
   the user signs in or supplies a key to the trusted UI or protected CLI input. Recheck the
   binding. Keep keys, handoff URLs and codes out of chat, logs, arguments, ordinary JSON and
   browser storage. Require [Urd's vault-backed storage](../features/profile-secrets.md),
   not ambient SDK credentials or a second token file.
3. **Discover models automatically** without test prompts, policy writes, downloads of model
   weights or bucket changes. If listing is unsupported, offer explicit unverified model entry
   for compatible routes. Extend [UI discovery][discovery] to share the same service as the CLI.
4. **Pick by name or ID** from [cached choices][options]. Distinguish accounts, show valid
   reasoning choices and reveal limits, modalities, tools and prices [on demand][details].
   A refresh must not silently replace a saved choice or change an active request.

**CLI availability.** `94f329e7` had [provider HTTP routes][routes] but no provider CLI.
Current source includes `urd providers`; check `urd providers --help` on the installation.
`models` reads the cached catalog, `refresh` contacts the provider and `test` sends a
potentially billable model request. Keep private sign-in handoff separate from status checks.

[Saving a key][manager] cancels obsolete work but doesn't start discovery. [The picker][picker-read]
can trigger it; Copilot has a post-login path. Reuse the manager's in-flight refresh and grant
check, and trigger **once per newly ready binding or grant**, including keyless servers.
Offer explicit retry. A manual ID also needs a path through selection: assigned models today
require an exact catalog entry. Don't treat an unavailable list as permission to bypass a denial.

## Discovery is not a price list

[Provider.RefreshModelsAsync and ReadModels][provider] already separate fetching a connection's
catalog from enriching it. Keep three distinct questions:

| Question | Evidence to use | What it cannot establish |
| --- | --- | --- |
| Can this account choose this model? | The exact connection's authenticated listing, visibility, policy, deployment, region and supported endpoint. | A saved credential, public model directory or library `GetAvailable` result is not proof of entitlement. Even a listed model can fail for quota or permissions. |
| What can Urd send? | Intersect the route's advertised features with the protocol adapter's actual support and applicable user settings. | A model family's reputation or a sibling endpoint does not prove tools, images, streaming or a particular thinking level. |
| What would usage cost? | Provider-specific terms where known; separately, a timestamped API-equivalent rate and observed usage. | Reference USD per million tokens is not a plan invoice, remaining allowance, premium-request multiplier or local operating cost. |

### Where to obtain the facts

The first four rows describe Urd routes. The rest are discovery options to qualify, not
announcements of support. Direct Claude subscription login is [not selected](../architecture/overview.md).

| Connection | Catalog and limits | Important gap or constraint |
| --- | --- | --- |
| ChatGPT subscription | [Plan OAuth `/v1/models`][plan-models]; [Urd reads][probe] visible `models[]` slugs, display names, context and supported reasoning levels. | Public `api.openai.com` plan access is distinct from both API-key billing and the Codex backend. Don't import API-key image support or options by model name. |
| GitHub Copilot | [Account `/models`][copilot] on the allowlisted service-token origin. Check picker flag, policy and supported endpoints. Keep per-model Responses, Chat Completions or Messages, context, output ceiling and adaptive thinking. | Undocumented standalone route. Don't enable models, infer tool support from visibility or switch protocol on failure. |
| OpenAI API key | [List models][oa-list] with the configured credentials. Treat IDs as candidates; enrich exact matches. | The list isn't a chat-only catalog, price sheet or reasoning menu. A key doesn't grant plan access. |
| Custom / Ollama | Compatible `/models` if present; Urd can read [Ollama tags][ollama] on the same server for cloud identity. | A custom endpoint can omit listing or return only IDs. Never send its credentials to another host to fill gaps. Distinguish local from cloud execution. |
| OpenRouter | Use [authenticated `/models/user`][router-user] for that key, region and routing policy. Compare with [public metadata][router-list]. | A [Pi helper][router-helper] returns the full catalog on 401/403/404. Don't present that fallback as account access. Verify units and routing constraints. |
| Direct Anthropic API | [List models][anthropic-list] and read [capabilities and token limits][anthropic-info] when supplied. | Separate API key and Messages contract. A Copilot model named Claude doesn't grant direct access. |
| Gemini / Vertex | [Gemini model metadata][gemini-list] includes generation methods and token limits. For Vertex, qualify the actual cloud project, region, identity and endpoint. | Public Gemini IDs are not a list of permitted Vertex deployments. Confirm the exact API and version for tools and thinking. |
| Azure / Bedrock | Azure: [resource deployments][azure-list], not base model IDs. Bedrock: [regional list][aws-list] plus [availability][aws-access] for authorization, agreement and entitlement. | Management permissions may differ from inference. Allow explicit deployment/profile configuration rather than expanding access or treating a denied list as empty. |

### What the generic model list misses

On 19 December the public OpenRouter text-output snapshot had **475 unique IDs**. All reported
context limits; 417 advertised `tools`, 347 accepted images and 260 supplied an effort list.
Of 369 rows with reasoning metadata, 109 omitted that list. These are advertised features,
not tested access. Returning this body from a fake `/v1/models` to Urd's generic [probe][probe]
produced 475 IDs passing `CanSelect`, **none** with a distinct name, context, output limit,
effort list, image flag or price before reference enrichment. A separate synthetic embedding-only
row also passed. This measured the parser and predicate, not the final picker or an account.

Comparing exact IDs in the two C# **source** catalogs gives different coverage:

| OpenRouter chat snapshot | IDs | Also in public list | Comparable rates | Different base rates | Different context limits¹ |
| --- | ---: | ---: | ---: | ---: | ---: |
| [PiSharp.AI 1.9.0.2][sharp-rows] | 420 | 404 | 398 | 49 | 16 |
| [Pi.Ai 1.10.0][net-rows] | 389 | 323 | 317 | 60 | 20 |

¹ Both difference columns use only comparable rows. Join `chat:` entries by exact `id`, exclude
negative public prompt or completion rates (six overlaps each), multiply each per-token USD
rate by one million and compare the pair with `cost.input/output`; compare `context_length`
with `contextWindow`. Zero is not a missing rate. Differences can reflect routing, effective
date or pricing tiers; neither source is a bill. The public snapshot (`data`, 475 of 475,
no next page) had SHA-256 `d682d700a1d82c2bebf49d721fd556ca2a5de69e1a4f5591f314220066799ad0`.

**After the adapter changes:** replaying the same public JSON as a fixture for the keyed
`/models/user` route yielded 386 rows advertising Chat Completions, all with names, image
flags and context windows; 380 had output limits. This is a parser check, not an account
listing. The adapter does not import reasoning choices or prices from that endpoint. The
same test on a generic custom endpoint still treats unrecognized fields as unknown.

A separate synthetic model reporting `SupportsImages=false` and a price but no reference
metadata previously lost both fields in [`ReadModels`][provider], and `ResolveSelection`
allowed images. Both fields now survive enrichment. A saved preference cannot override a
provider's explicit prohibition, but it can still override a reference hint.

### Merge rules for the picker and CLI

- Key the result by connection, binding/grant generation, effective API and exact requested
  model or deployment ID. Keep provider name, canonical model, family, release date and
  model ID reported in the response separate. A price alias must not confer access.
- Preserve **not fetched**, **successful empty**, **unsupported**, **denied** and **failed/stale**
  as different outcomes. Publish complete, validated snapshots only. Keep a last good result
  for the same grant on transient failure, not across a changed account. Treat remote text as
  untrusted data, never as instructions, headers, executable configuration or a new origin.
- Extend [ProviderModel][models] rather than create a second registry. For each uncertain or
  conflicting field keep its source, scope and observation time. Separate input from output
  modalities, context from max output and Urd's budget, tool support from parallel calls,
  and argument streaming from complete-only input. Urd's [exact-ID window defaults][windows]
  are fallbacks, not reported limits. Unknown is not *no*. Urd currently permits images when
  unknown; that is a sending policy, not evidence of support.
- [Reasoning choices][reasoning] need the provider's actual wire values. `xhigh` and `max`
  differ; an absent list differs from an explicit empty list. Don't invent levels from a
  `reasoning: true` flag or equate an effort, adaptive mode and a token budget. Keep explicit
  per-model settings distinct from observed facts. They cannot bypass a denied route.
  For example, [OpenRouter][router-reasoning] distinguishes `supported_efforts: null`
  (all gateway levels) from an omitted field (no selector); `mandatory` rules out “off”.
  Interpret those values in that adapter, not in a shared picker heuristic.
- Reuse the [Models.dev importer][feed] and [reference cache][cache] for exact metadata and
  API-equivalent estimates. Urd currently imports rates, dates, series, canonical IDs and
  image-input hints, not universal effort lists. A public feed request returned HTTP 403
  during review; no fresh coverage counts were verified. The [reference cache policy][prices]
  refreshes stale data after 24 hours and keeps the last valid snapshot on failure. Keep that
  timestamp separate from the account refresh time.
  Unpriced, explicitly free and included in a subscription mean different things. Never
  coerce missing prices or usage to zero or reprice settled exchanges after a refresh.

## Where a library fits

The caller API already exists: `ProviderManager.CreateChatClient(binding, modelApi)`
returns a borrowed [IChatClient][client]. Model selection and tool definitions are inputs;
a stream of updates is the output. Urd [pins][packages] MEAI 10.11.0 and OpenAI 2.14.0 on
.NET 10. [OpenAIInferenceClient][inference] supplies the HTTP transport, disables SDK retries
and inspects native updates. [Messages][messages] currently serves Copilot, not standalone
Anthropic accounts.

**Delegate** request encoding, protocol options, event decoding, argument assembly and native
history projection where the library actually preserves them. **Keep** [request admission,
retry and retraction][requests], credential refresh and host checks, health, Stop, permission
checks, [tool execution][execution], persistence, recovery and usage in Urd. Only pass tool
**declarations**. No auto-invocation middleware, provider agent loop or hidden fallback. Each
provider exchange, including a failed retry, needs its own accounting record.

### Evidence behind the shortlist

- **[PiSharp.AI 1.9.0.2][sharp]** has a .NET 10 [factory][sharp-factory] with injectable HTTP
  handler. Its [Chat reader][sharp-in] and [projector][sharp-out] handle indexed argument
  deltas and replay OpenRouter `reasoning_details` and Copilot `reasoning_opaque`. Test custom
  endpoints, duplicate finishes, cancellation and both Gemini dialects. It ships a
  [snapshot][sharp-catalog]; [remote refresh][sharp-refresh] lives in a separate,
  [non-packable project][sharp-runtime]. Don't bring in the agent for that updater.
- **[Pi.Ai 1.10.0][pinet]** is a different C# port. Register providers on `Models`, then use
  `StreamSimple`. It has [indexed calls][net-chat] and [thinking and cost mappings][net-models].
  [GetAvailableAsync][net-available] filters a provider list with its credential; [refresh][net-auth]
  needs a provider hook. The [pi.dev overlay][net-refresh] lives in CodingAgent.
  Check opaque Copilot replay, malformed final arguments, the [unbounded event
  queue][net-queue] and [body cancellation][net-public] before considering it an alternative.
- **[Pi AI 1.10.0][pi]** is a useful TypeScript reference for [model metadata][pi-types]
  and [per-call streams][pi-chat]. [Credential filtering][pi-models] is separate from
  [coding-agent catalog updates][pi-refresh]. A sidecar adds packaging, private communication,
  backpressure and crash recovery on every platform. Require a measured advantage first.
- **[LlmTornado 3.8.87][tornado]** has a [MEAI adapter][tornado-client]. Its
  [model request][tornado-list] returns [provider-specific metadata][tornado-models] but
  doesn't manage pagination, cache freshness or per-account isolation. Separate instances
  by connection because [authentication is keyed by provider][tornado-auth]. Its [Codex
  integration][tornado-codex] is not Urd's public ChatGPT route; no dedicated Copilot login
  was found. Direct OAuth defaults to a [file store][tornado-store]. The [Anthropic reader][tornado-errors]
  skips errors after the optional raw event callback, and [ordinary JSON omits the thought
  signature][tornado-signature]. Don't rely on a final message alone for safe replay.

**Login is not a drop-in feature.** The Copilot OAuth flows in [PiSharp][sharp-login],
[Pi.Ai][net-login] and [upstream Pi][pi-login] can try to enable unconfigured models during
login. That conflicts with Urd's read-only discovery. Urd's [existing Copilot route][copilot-login]
also relies on undocumented endpoints. Library support doesn't establish authorization or
stability. For ChatGPT, preserve [Urd's registration][urd-login], host ID, actual app identity
and [account-specific client reuse][siwc]. Don't substitute a Codex client or backend. Keep
credential refresh and endpoint checks in Urd. Avoid implicit telemetry and provider-side
storage. [Semantic Kernel][sk] supports manual tool invocation, but a second orchestrator
doesn't solve those requirements.

**Official comparators for new routes:** [Anthropic 13.22.0][anthropic-sdk] exposes JSON
fragments and thinking signatures; [Google.GenAI 2.7.0][google-sdk] captures native parts;
[AWS.Bedrock.MEAI 1.2.0][aws-sdk] has a [ConverseStream adapter][aws-stream] for signed and
redacted reasoning. Check the actual outgoing next request after reopening a profile. The
AWS source revision was not pinned by its package metadata. These are source leads, not a
verified restore, dependency graph or live qualification.

### What can change on upgrade

Check what changed on the wire, not how many releases a repository produced. These are
source and .NET 10 dependency comparisons. The trials resolved isolated projects, not a
combined Urd dependency graph or an upgrade.

- [MEAI OpenAI 10.11.0][meai-now] accepts Urd's OpenAI 2.14.0. [11.1.0][meai-next] needs
  OpenAI ≥2.15.0 and abstractions ≥11.1.0. Upgrade and rerun the failure fixtures together.
- [PiSharp.AI][sharp] pins matching Contracts and Telemetry packages. The latter ships
  [no-op and in-memory adapters][sharp-telemetry], not a network exporter. The [1.9.0.2
  llama.cpp backport][sharp-upgrade] changed the CLI, not the AI project's C# files. Check
  the actual package boundary and retain [catalog notices][sharp-notices] if copying data.
- [Pi.Ai][pinet] depends on Pi.Telemetry. [1.9.0 → 1.10.0][net-upgrade] changed how Qwen
  reasoning effort is sent under `chat_template_kwargs` and added an Anthropic OAuth tool-name
  option. Compare the actual outgoing tools and reasoning fields after upgrades.
- [LlmTornado's MEAI bridge 1.1.74][tornado-bridge] adds full MEAI and OpenTelemetry. The
  [3.8.87 core package][tornado-spec] names `d014ceb`, one commit before the tag. The
  [diff][tornado-diff] changes only three project version numbers. The [release workflow][tornado-build]
  packs **before** committing and tagging those changes. This explains the different revisions;
  it isn't evidence of a different protocol implementation.

## What the experiments show

### Verification after the adapter changes

Rerunning the 37 scripted cases against `93bea96d` reproduced five false tool finishes.
The revised adapter rejected all five. Each failure retained one matching 7 input / 4 output / 11 total report. A separate
managed-session test injected an error **after** a tool finish: one send, zero tool effects,
no stored call or native response, and 11 tokens accounted. An explicit `finish_reason: "error"`
can still fail inside the pinned SDK before Urd can read subsequent usage. The SDK also
exposes an omitted `choices` field and `choices: []` identically. An otherwise valid
usage-only frame with matching identity is accepted in either form.

In the SQLite close/reopen trial the next SDK request retained the Gemini signature on call A,
ordered OpenRouter details and Copilot opaque data only in the original scope. Changing the
connection, generation, API or model dropped the markers but retained both tool results.
This covers whole records, not reconstruction of split signatures or encrypted fragments.

Synthetic A/B medians, Linux x64 Release, pinned CPU, five paired rounds in shuffled order.
These measure the in-process adapter with an intercepted HTTP handler, **not** provider
latency, UI paint, resident memory or the cause of the ChatGPT pauses.

| Fixture | Exchange time before → after | Managed bytes allocated per exchange before → after |
| --- | --- | --- |
| Eight Chat frames, two interleaved calls | 0.55 → 0.55 ms | 84,571 → 65,088 |
| Responses, 100 restored calls with 2 KiB arguments | 4.15 → 3.82 ms | 2,097,002 → 1,629,791 |
| Responses, 3 MiB text repeated in delta, item and final envelope | 24.59 → 16.76 ms | 103,846,000 → 72,387,200 |

The first Chat draft arrived at frame 2 in all 12,000 measured exchanges per arm
(0.23 → 0.24 ms). The history request remained 236,514 bytes. Responses compares and retains
SDK-serialized UTF-8 items, not the provider's original wire bytes.

**Local llama.cpp trial.** A fresh profile discovered Qwen3-4B-Instruct-2507 (Q4_K_M), an
8,192-token runtime window and text-only input. A separate diagnostic succeeded. With two
CPU threads and a gate advertising only `read`, the model requested one owned file and
returned its exact random marker after the tool result. The marker was absent from the
initial request. Both agent requests matched the usage ledger, including cached input.
The round trip took 110 seconds, including 98 seconds of initial prompt evaluation. The gate
buffered responses to check the tool and path before releasing them. This is not a streaming
latency result. The full-tool prompt did not finish within the 480-second trial limit.

### Chat Completions: reject errors before releasing tools

37 synthetic cases through [OpenAIInferenceClient][inference] with a scripted HTTP handler,
then the same cases against an experimental change in a disposable copy. One initial send per
case. No tool execution, session retry loop or real provider. The observation point was the
adapter's final update, **not** an authorized or executed action.

| Input | Urd at `94f329e7` | Experimental change only |
| --- | --- | --- |
| Two valid calls, ordinary `tool_calls` finish, top-level `error` before `[DONE]` | Returned both calls in **five** variants | Rejected all five |
| `error` with explicit `finish_reason: "error"` | Rejected | Rejected |
| [OpenRouter usage trailer][router-stream] repeating a successful finish, empty content, same ID | Rejected text and tool fixtures after observing usage | Accepted both, one usage observation each |
| Wrong trailer ID, conflicting finish, late text or late call | Rejected | Rejected |
| Malformed arguments, duplicate call ID, missing finish, duplicate plain finish or output limit | No successful final calls | Same |
| Blocked body + Stop; HTTP 429 | Cancelled without releasing the body gate; rate limited without hidden resend | Same |

To reproduce the first row, start with two indexed, interleaved calls and a usage-only frame.
Insert `data: {"error":{"message":"synthetic","type":"server_error","code":"server_error"}}`
before or after the finish, add `event: error` or `choices: []` to the latter, or put `error`
on the finish itself. These intentionally contradictory streams test fail-closed behaviour,
not the frequency of a vendor bug. A post-`[DONE]` frame wasn't consumed; clean EOF after a
finish also succeeded without `[DONE]`. Define the completion boundary per protocol.

**Why the initial experiment was insufficient.** The SDK exposed the pre-end errors, so [stream validation][state]
could reject them. But throwing immediately lost subsequent usage. A second, conflicting
usage-only frame after a matching trailer still produced two observations and success. The
narrow match also rejected `native_finish_reason: "end_turn"` paired with normalized `stop`.
Validate identity and both finish fields against the original event, not against each other.
Only admit documented accounting trailers for the right route. Preserve known usage on failure
without allowing further output, unbounded draining or double charging.

### Pinned package trials

The **same 37 Chat Completions cases** ran through three native APIs and a separate MEAI
bridge. The package projects used .NET SDK 10.0.405, locked local restores, offline NuGet
signature checks and a socket-blocked runner. Each got an intercepted HTTP client, a dummy
key and a `lookup` declaration with an optional string argument. No agent loop. We compared
terminal messages or callbacks, not permission to run tools. The five embedded errors and
matching usage trailer are defined above.

| Observation | Urd `94f329e7` | [PiSharp.AI 1.9.0.2][sharp] | [Pi.Ai 1.10.0][pinet] | [LlmTornado 3.8.87][tornado] native |
| --- | --- | --- | --- | --- |
| Five embedded errors | Both calls returned in all five | All five failed | Both calls returned in all five | Both calls returned in all five |
| Explicit error finish after calls | Rejected | Failed | Failed | Reported tool finish with both calls |
| `length` then `tool_calls`, duplicate tool finish or late text | No successful calls | Tool success | Tool success | Tool success |
| Broken argument JSON | Rejected | Tool success; `{}` with error marker | Tool success; `{}` with error marker | Callback with broken JSON |
| Matching OpenRouter text and tool trailers | Rejected | Accepted | Accepted | Accepted |
| Wrong ID on repeated finish or conflicting usage after it | Rejected the repeated finish | Accepted | Accepted | Accepted |
| Only input count 7 reported¹ | 7 / ? / ? | 7 / 0 / 7 | 7 / 0 / 7 | 7 / 0 / 0 |
| Input 7, output 4, reported total 99¹ | Kept 99 | Returned 11 | Returned 11 | Kept 99 |

¹ Input / output / total at the adapter, **not a charge**; `?` means unknown. Urd's
[accounting][observation] separately checks totals against their components. Urd distinguished
missing usage from explicit zero. Both Pi ports returned numeric zeros for both. Tornado's
usage callback distinguished them; its finish counters didn't. Pi.Ai's raw callback exposed
usage and embedded errors, but [skips the end marker][net-events]. PiSharp stopped at the
error before subsequent usage. A failed or cancelled message can still contain calls.

**Rejection of a repeated finish doesn't prove the usage belongs to this request.** Seven
additional cases used the ordinary `choices: []` usage frame after two calls. Urd and all
three native packages accepted the clean frame, a changed response ID, a changed model,
an identical repeat and a second total of 50 after 11. Urd emitted two usage snapshots
for each repeat, not two charges. With an error on the usage frame or immediately after
it but before `[DONE]`, only PiSharp failed in both cases. Validate the frame's identity
and error state before publishing its counters, not just before returning tools.

All three native paths assembled A and B correctly in either arrival order and exposed
partial arguments. They stopped within the 500 ms grace period on a blocked read after frame
three without releasing the gate, disposed all 36 streaming bodies and sent once per case,
including HTTP 429. These are `CompletionsHttpSseTransport.StreamAsync`,
`OpenAiCompletions.Stream` (retries off) and `Conversation.StreamResponseRich`. The test
measured neither backpressure nor higher-level retries, and frames read aren't paint times.

**The MEAI bridge is a separate decision.** With [bridge 1.1.74][tornado-bridge], core
3.8.87 and MEAI 10.11.0, [Urd-style declarations][declarations] in `ChatOptions.Tools`
were absent from the outgoing JSON. The scripted interleaved reply produced a tools finish
without calls. The [converter][tornado-converter] selects `AIFunction`, not a bare declaration;
[the core reader][tornado-reader] checks for requested tools. Supplying native `ChatRequest.Tools`
instead sent `lookup` and returned both calls only at the end, including on all five embedded
errors. Don't expose invokable tools to work around a conversion problem.

### Replay: inspect the next request

The 15 December portable result reproduced at `94f329e7`. Serialize `LlmProviderResponse`
to a temporary SQLite table, close and reopen, restore the assistant, append both tool results
and inspect the next outbound JSON. Interleaved calls kept their IDs and result associations;
Copilot `reasoning_opaque` survived. The SDK exposed [OpenRouter `reasoning_details`][router-reasoning]
and Gemini-compatible `tool_calls[i].extra_content.google.thought_signature`, but Urd's
[capture][capture] lost them. With bounded capture of whole, ordered details and a signature
on just one call, [existing replay][projection] sent the markers in the original scope only.
Changing connection, generation, API or requested model independently removed them while both
results remained. This wasn't a profile restart, split-record test, [native Gemini][google-signatures]
round trip or provider acceptance test.

**Package replay.** After each port's JSON message round trip, PiSharp preserved both
OpenRouter details and Copilot opaque data; Pi.Ai preserved only the OpenRouter details.
Tornado's in-memory assistant messages kept the two calls but none of those markers. Default
Newtonsoft.Json serialization and restoration of those messages lost the assistant calls on
the wire, leaving orphaned results. This wasn't a dedicated persistence format. None of the
three replayed the Gemini-compatible signature on call A. These are compatible Chat
Completions fields, not tests of native Gemini, subscription login or a live endpoint.

We then **explicitly supplied the same restored history** to each Pi port, changing only the
host, dummy key or model ID. The encrypted OpenRouter marker survived host-only and key-only
changes in both ports, as did Copilot's opaque marker in PiSharp. Changing only the model
removed those markers. Both tool results remained. The ports weren't given Urd's grant
identity; this isn't automatic cross-account access. Filter history **before** handing it
to an adapter. Matching provider and model names aren't enough.

### Tool drafts: distinguish provider, buffer and browser

**Earlier live probes, 18 December.** Ten cold first turns on public ChatGPT
Responses (`store:false`, same model and effort, synthetic edit declaration, no execution).
The client recorded complete SSE lines or socket messages before SDK interpretation:

| Returned calls | Requests | Argument deltas per call | First tool added → response completed |
| --- | ---: | --- | ---: |
| One | 3 | 314 | 5,987–6,348 ms |
| Two | 7 | 1 each, already complete | 3–124 ms |

Eight used HTTPS, including schema and tool-placement variants; two used fresh WebSockets.
No adapter could show earlier argument prefixes for those seven batches. This small sample
doesn't establish a general batching rule, warm performance, browser paint times or the cause
of the earlier ten-minute waits. No request in this comparison stalled.

**Offline adapter → [ToolDraftBuffer][drafts].** Two `edit` calls per response; send identity,
55 bytes of arguments, then the final 6 bytes immediately or 150 ms later. Start B 160 ms
after A's arguments. Three measured runs per spacing on each of Chat Completions, Responses
and Copilot Messages. A draft callback exposed the **partial** arguments for **0/18** calls
in the burst case and **18/18** with the gap. Identities still appeared in both. The buffer
has 16 slots and coalesces changes over 75 ms. Responses and Messages marked A drafted before
B began; Chat Completions marked both at finish. All final pairs followed body disposal.

**Offline Chromium, separate component test.** With two synthetic `write` drafts in the real
transcript viewport, changing A to Drafted used to remove its preview and move B up 22 px
(A: 48 → 26 px), even when A's arguments were unchanged.
The [transcript tail][preview] now shows the current bounded preview for both Drafting and
Drafted, without a second argument cache. Promotion ends the preview; a [saved row][tail]
supersedes the draft and discard removes it. The Chromium regression checks the next row,
reading position and focus. A draft grants no permission to run a tool.

**First text and write cost.** The runner drains available updates, then flushes the first
complete text or reasoning prefix when the next read is pending. In 50 local session runs per
case, one buffered update or 512 buffered one-character updates still produced one saved text
chunk and 19 session notifications (medians). With a 20 ms gap after the first update, the
earlier prefix cost one extra chunk and notification, and about 10–16 KiB of additional
process-wide managed allocations per run. Later text still batches for up to 100 ms or 16 KiB.
This does not make the provider start sending sooner.

**Local SSE → Chromium, 19 December 2026.** A synthetic Chat Completions provider waited for
visible text before sending the next fragment, then waited again before finishing. With the
same UI assets, the median from the first SSE write to a visible transcript frame fell from
141 to 46 ms (ten turns per build). The first turn of each fresh process did not improve.
The next fragment still waited for batching (130 → 146 ms median); it was sent as soon as the
first was visible, so the two builds received it at different times. These are visible text
range checks followed by one animation frame, not compositor paint or live provider latency.

Multiple calls, fragmented arguments, legal interleaving and permission to run concurrently
are different properties. [Claude eager input streaming][eager] is a per-tool option, not
proof that Copilot forwards it. Never run partial JSON, a repaired `{}` or an apparently
complete call before clean terminal validation, cleanup and Urd authorization.

## When a WebSocket actually saves work

At `94f329e7` the ChatGPT path used HTTPS and full history. The [server][server] now uses the
public [ProviderManager constructor][manager] with a [fixed-origin connector][connector].
[Inference][inference] opens a [socket run][socket] with [continuation][continuation] for
main agent requests on the built-in ChatGPT and OpenAI API-key routes. The pinned
[.NET Responses client][oa-stream] consumes server-sent events (SSE); Urd's [socket bridge][bridge]
presents frames as SSE **in process**, not via a second network request. The SDK still
serializes the full history on each turn. To avoid another full-body allocation, the adapter
copies known-length requests up to 1 MiB into a pooled buffer. It checks the length, builds
an independently owned frame and clears the buffer before returning it, including on failure.
Larger or unknown-length bodies use the original stream reader. Test transports must explicitly
supply a connector. [Recovery rules](../features/providers.md) distinguish failed upgrades,
explicit rejections and uncertain sends. This is a request-volume decision, not a live latency
result. A prior [two-turn adapter check][qualification] and the fresh probes above do not
qualify the new production path or explain historical stalls.

| Route | Continuation rules |
| --- | --- |
| Public ChatGPT OAuth | [Plan rules][plan-rules]: omit `previous_response_id` on HTTP. On a WebSocket reference only a response on that same authenticated connection. Never assume durable server history. |
| OpenAI API key | [Responses WebSocket mode][ws] supports incremental input and connection-local state with `store:false`. Keep this distinct from stored HTTP chains and from Realtime audio. Don't enable retention for speed. |
| Pi Codex | [PiSharp][sharp-ws], [Pi.Ai][net-ws] and [TypeScript Pi][pi-ws] implement cached suffix reuse in **Codex** code. Their existence does not establish it on the [public OpenAI binding][pi-public], Copilot or custom endpoints. |
| Other providers | [Grok][grok-ws] documents its own Responses socket and cache rules. [Azure][azure-responses] documents stateless input replay for unstored responses. Require positive route-specific evidence; compatible JSON isn't negotiation. |

[LlmTornado's Responses socket][tornado-ws] can fill in the previous response ID for a lane.
That makes it worth a separate transport trial, not a reason to adopt its agent. Supplying
an ID is not computing a safe input delta. Check the outgoing frames, not just the API name.

A persistent connection can still send the entire transcript. For a **completed** turn on
an unchanged connection, compare non-input settings and the exact prior input plus returned
items against the new prefix. Only on a match send the prior response ID plus the suffix
(e.g. tool results). Urd still serializes and hashes the full input locally.
Smaller frames don't prove less CPU, fewer billed tokens, prompt-cache hits or earlier output.

**Original offline byte counts** (before removing HTTP-only socket fields). Twelve scripted
tool exchanges, 64 KiB initial user message, 12 KiB function description, one reasoning
item and one tool call per reply, `store:false`. Count
UTF-8 request bodies or outgoing JSON frames, excluding headers and network framing. Nine
measured loops per cell yielded identical counts:

| Result per call | HTTP full history | Socket full history¹ | Socket with suffix reuse | Reduction vs HTTP |
| --- | ---: | ---: | ---: | ---: |
| 1 KiB | 1,025,148 B | 1,026,504 B | 229,942 B | 77.6% |
| 16 KiB | 2,038,908 B | 2,040,264 B | 398,902 B | 80.4% |

¹ Same byte counts with fresh sockets and with a single socket forced to miss by varying a
fixed-length tool description. With stable inputs, requests 2–12 referenced the preceding
response and sent just the new tool result as input. In separate runs a tool change or
closing the socket **before** turn 7 sent full input on 7 and resumed reuse on 8. No real
network, handshake or in-flight loss was simulated. The saving came from sending only the new input,
not from keeping the socket open.

**TLS loopback check, 19 December 2026.** The SDK sent synthetic ChatGPT requests to a local
fixture over pooled HTTPS/SSE or a single WebSocket through the fixed-origin connector.
Each timed loop opened its own connection and returned one function call per response.
With 1 KiB synthetic tool results, five runs per transport and length gave these medians
after pooling the request buffer:

| Turns | HTTPS request JSON | WebSocket request JSON | Elapsed HTTPS / WSS | WSS client allocations vs HTTPS |
| ---: | ---: | ---: | ---: | ---: |
| 3 | 5,529 B | 3,558 B | 6.41 / 9.90 ms | +31% |
| 64 | 2,741,440 B | 96,576 B | 160.20 / 153.27 ms | +14% |

Rerunning the same fixture against the previous assembly gave 15,844,336 allocated bytes
per 64-turn socket loop versus 13,085,952 with pooling (−17%). Request sizes were identical.
Three-turn socket allocations barely changed (287,328 → 288,728 B). The short loop was
slower than HTTPS, and elapsed times varied across runs.

The fixture checked the previous ID and tool-result suffix. Closing before a reply or
mid-response, resetting the connection, returning a stale completion or rejecting a different
stream on turn two produced no second-turn tool and no automatic HTTP retry. This checks the
adapter, not live authentication, model timing, billing or end-to-end session latency.
In separate scripted session tests a 502, lost reply or silent partial stream on the HTTPS
fallback caused a pause after one POST. A pre-stream 429 still allowed a rate-limit retry.

Use the [implicit default stream][ws] only. The request omits `stream_id`, so neither a
completion nor a rejection tagged with a named stream belongs to this exchange.
Invalidate on credential or binding change, socket loss, mismatched tools/instructions,
compaction, branch change, incomplete turn or restart. Keep local history authoritative.
Use full history when reuse is unavailable **before send**. After an uncertain send, don't
blindly replay over HTTPS: drain, account and apply [Urd's retry and pause rules][resilience].
Preserve separate transport-silence and model-progress checks; heartbeats aren't output.

## Qualification order and stopping rules

1. **Keep the regression tests.** Extend [stream tests][stream-tests] and session coverage
   for each protocol. Assert zero dispatch on errors, retracted drafts, no hidden sends
   and one usage record per exchange. Verify [replay][replay-tests] after an
   owned profile restart with old records, split details, per-part signatures and opaque
   Copilot data. Bound and allowlist native data; never persist arbitrary SDK objects.
2. **Compare any replacement with the repaired baseline.** The native packages all need
   more than a final-message mapper. If a new route justifies another trial, start with
   PiSharp's [parsed chunk input][sharp-chunks]. Check whether Urd can validate finishes,
   errors and accounting in one pass while delegating enough work to justify the dependency.
   Test slow consumers, cancellation during disposal and disconnects. Reject a route if it
   requires parsing the stream twice or weakening safety or memory bounds.
3. **Exercise setup and picker independently.** Two accounts with disjoint lists, new IDs
   absent from packaged data, scope changes during refresh, pagination, empty, denied, offline,
   stale, unknown and free prices. Compare UI and CLI choices. Verify no policy writes, probes,
   credential leakage, automatic bucket changes or silent fallback. Any durable schema change
   needs [migration and failure recovery](../architecture/overview.md) on owned profiles.
4. **Only with separate approval, qualify live routes.** Record sign-in, discovery, text,
   harmless tool round trip, restart, Stop and usage separately. Compare matched long tool
   loops over pooled HTTPS, fresh socket, warm full-input socket and warm suffix reuse. Count
   request bytes, prefix hits, first useful output, first draft, completion, cleanup, memory,
   retries and disconnects. Record durations and counts, not payloads. Don't generalize
   smaller frames into a speed claim; compare tail waits, privacy and recovery independently.

**Adoption rule:** if the roadmap is compatible servers, prefer reviewed presets
and small protocol differences. If it includes multiple native protocols, measure the cost of
adding the **second** one and performing the **first upstream upgrade**. Count retained Urd
code, conversion and compatibility layers, dependency changes, debugging and rollback work,
not just lines deleted on the first route. Adopt a shared library only if it reduces that work
and passes the same safety tests. No plugin loader, sidecar or account migration is needed to
test this.

[stream-tests]: ../../source/tests/Urd.Backend.Tests/providers/OpenAIInferenceClientTests.cs
[replay-tests]: ../../source/tests/Urd.Backend.Tests/providers/LlmProviderContextTests.cs
[routes]: ../../source/hosting/server/ProviderRoutes.cs
[picker-read]: ../../source/ui/providers/models/useModelOptions.ts
[manager]: ../../source/backend/harness/providers/ProviderManager.cs
[provider]: ../../source/backend/harness/providers/Provider.cs
[discovery]: ../../source/ui/providers/models/ProviderCatalogDiscovery.ts
[options]: ../../source/ui/providers/models/ModelOptions.ts
[details]: ../../source/ui/providers/models/ModelDetails.tsx
[probe]: ../../source/backend/harness/providers/openai/OpenAIModelProbe.cs
[copilot]: ../../source/backend/harness/providers/copilot/GitHubCopilotModels.cs
[ollama]: ../../source/backend/harness/providers/openai/OllamaModelMetadata.cs
[models]: ../../source/backend/harness/providers/ProviderModels.cs
[reasoning]: ../../source/backend/harness/providers/ModelReasoning.cs
[windows]: ../../source/backend/harness/providers/ModelContextWindows.cs
[feed]: ../../source/backend/harness/usage/ModelsDevPriceSource.cs
[cache]: ../../source/backend/harness/usage/ModelPriceCatalog.cs
[prices]: ../features/usage.md#pricing-and-uncertainty
[observation]: ../../source/backend/harness/usage/UsageObservation.cs
[client]: ../../source/backend/harness/providers/ProviderChatClient.cs
[packages]: ../../source/backend/Urd.Core.csproj
[inference]: ../../source/backend/harness/providers/openai/OpenAIInferenceClient.cs
[messages]: ../../source/backend/harness/providers/anthropic/AnthropicInferenceClient.cs
[requests]: ../../source/backend/harness/providers/ProviderRequests.cs
[execution]: ../../source/backend/harness/execution/SessionToolExecution.cs
[declarations]: ../../source/backend/harness/providers/openai/AgentToolDeclaration.cs
[projection]: ../../source/backend/harness/providers/openai/LlmMessageProjection.cs
[capture]: ../../source/backend/harness/providers/openai/LlmProviderContext.cs
[state]: ../../source/backend/harness/providers/openai/ProviderStreamState.cs
[drafts]: ../../source/backend/harness/execution/ToolDraftBuffer.cs
[tail]: ../../source/ui/chat/transcript/TranscriptTailDrafts.ts
[preview]: ../../source/ui/chat/transcript/TranscriptTail.tsx
[server]: ../../source/hosting/server/Program.cs
[socket]: ../../source/backend/harness/providers/openai/ResponsesSocketRun.cs
[connector]: ../../source/backend/harness/providers/openai/ResponsesSocketConnector.cs
[bridge]: ../../source/backend/harness/providers/openai/ResponsesSocketStream.cs
[continuation]: ../../source/backend/harness/providers/openai/ResponsesContinuation.cs
[qualification]: ../features/providers.md#qualification-and-open-gates
[resilience]: ../architecture/provider-resilience.md

[copilot-login]: ../features/providers.md#github-copilot-device-sign-in
[urd-login]: ../../source/backend/harness/providers/authentication/ChatGptAuthentication.cs
[siwc]: https://developers.openai.com/siwc/token-sharing-open-source/sign-in
[plan-models]: https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference
[plan-rules]: https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations
[oa-list]: https://developers.openai.com/api/reference/resources/models/methods/list
[oa-stream]: https://github.com/openai/openai-dotnet/blob/2e77b08828145f658ec04e49aec87abb1543c553/OpenAI.Responses/src/Custom/ResponsesClient.cs#L226-L271
[router-list]: https://openrouter.ai/docs/api/api-reference/models/list-all-models-and-their-properties
[router-user]: https://openrouter.ai/docs/api/api-reference/models/list-models-filtered-by-user-provider-preferences-privacy-settings-and-guardrails
[sharp-rows]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Catalogs/Releases/1.9.0/openrouter.json
[net-rows]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/ModelData/openrouter.json
[router-helper]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/providers/openrouter.ts#L17-L49
[anthropic-list]: https://github.com/anthropics/anthropic-sdk-csharp/blob/dd9fe8d2135a15430670af02d4422b336e824a01/src/Anthropic/Services/ModelService.cs#L141-L174
[anthropic-info]: https://github.com/anthropics/anthropic-sdk-csharp/blob/dd9fe8d2135a15430670af02d4422b336e824a01/src/Anthropic/Models/Models/ModelInfo.cs#L32-L143
[gemini-list]: https://aistudio.google.com/api-reference/models
[azure-list]: https://learn.microsoft.com/en-us/rest/api/aiservices/accountmanagement/deployments/list
[aws-list]: https://docs.aws.amazon.com/bedrock/latest/APIReference/API_ListFoundationModels.html
[aws-access]: https://docs.aws.amazon.com/bedrock/latest/APIReference/API_GetFoundationModelAvailability.html

[meai-now]: https://www.nuget.org/packages/Microsoft.Extensions.AI.OpenAI/10.11.0
[meai-next]: https://www.nuget.org/packages/Microsoft.Extensions.AI.OpenAI/11.1.0
[sharp]: https://www.nuget.org/packages/PiSharp.AI/1.9.0.2
[sharp-telemetry]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.Telemetry/PiSharp.Telemetry.csproj
[sharp-upgrade]: https://github.com/jkelly/PiSharp/compare/v1.9.0.1...v1.9.0.2
[sharp-notices]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/THIRD-PARTY-NOTICES.md
[sharp-factory]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Providers/NativeProviderFactory.cs
[sharp-chunks]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Providers/OpenAICompletionsWireSource.cs#L41-L62
[sharp-in]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Providers/OpenAICompletionsWireSource.cs#L354-L566
[sharp-out]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Protocols/OpenAICompletions/CompletionsTranscriptProjector.cs#L279-L347
[sharp-catalog]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Catalogs/CurrentModelCatalog.cs
[sharp-refresh]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.ModelRuntime/Models/RemoteModelCatalog.cs#L146-L258
[sharp-runtime]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.ModelRuntime/PiSharp.ModelRuntime.csproj#L8
[sharp-login]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Authentication/OAuth/GitHubCopilotOAuth.cs#L79-L87
[sharp-ws]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Protocols/OpenAICodexResponses/OpenAICodexResponsesTransport.WebSocket.cs#L311-L343

[pinet]: https://www.nuget.org/packages/Pi.Ai/1.10.0
[net-upgrade]: https://github.com/AIDotNet/pi.net/compare/v1.9.0...v1.10.0
[net-events]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Api/OpenAiCompletions.cs#L1870-L1880
[net-chat]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Api/OpenAiCompletions.cs#L1672-L1718
[net-models]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Models/Models.cs#L322-L487
[net-auth]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Models/ModelsAuth.cs#L239-L298
[net-available]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Models/ModelsAuth.cs#L437-L455
[net-refresh]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.CodingAgent/Core/RemoteCatalogProvider.cs#L120-L158
[net-queue]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Utils/EventStream.cs#L22-L30
[net-public]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Api/OpenAiResponses.cs#L337-L440
[net-login]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Auth/OAuth/GitHubCopilotOAuth.cs#L59-L101
[net-ws]: https://github.com/AIDotNet/pi.net/blob/d40ba1240a96cfbd5e962294aac6e10328631ab6/src/Pi.Ai/Api/OpenAiCodexResponses.WebSocket.cs#L419-L506

[pi]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/package.json
[pi-types]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/types.ts#L875-L923
[pi-chat]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/api/openai-completions.ts#L405-L553
[pi-models]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/models.ts#L743-L776
[pi-refresh]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/coding-agent/src/core/remote-catalog-provider.ts#L126-L181
[pi-login]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/auth/oauth/github-copilot.ts#L458-L487
[pi-ws]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/api/openai-codex-responses.ts#L1448-L1506
[pi-public]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/providers/openai.ts

[tornado]: https://www.nuget.org/packages/LlmTornado/3.8.87
[tornado-bridge]: https://www.nuget.org/packages/LlmTornado.Microsoft.Extensions.AI/1.1.74
[tornado-spec]: https://api.nuget.org/v3-flatcontainer/llmtornado/3.8.87/llmtornado.nuspec
[tornado-diff]: https://github.com/lofcz/LlmTornado/compare/d014ceb7568e7871b5ddf45aafaeec4995e96419...0b6b2b0d7f8785d4535363e3c5dc1d454c616e11
[tornado-build]: https://github.com/lofcz/LlmTornado/blob/0b6b2b0d7f8785d4535363e3c5dc1d454c616e11/.github/workflows/release.yml#L172-L201
[tornado-converter]: https://github.com/lofcz/LlmTornado/blob/6332bb612df9e0e0557c42017d6e35356742cf26/src/LlmTornado.Microsoft.Extensions.AI/TypeConverters.cs#L367-L384
[tornado-reader]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Vendor/OpenAi/OpenAiEndpointProvider.cs#L345
[tornado-client]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado.Microsoft.Extensions.AI/TornadoChatClient.cs
[tornado-auth]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/TornadoApi.cs#L51
[tornado-list]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Model/ModelsEndpoint.cs#L59-L97
[tornado-models]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Code/Model.cs#L15-L184
[tornado-codex]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Codex/README.md#L1-L82
[tornado-store]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Codex/README.md#L268-L278
[tornado-errors]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Vendor/Anthropic/AnthropicEndpointProvider.cs#L513-L534
[tornado-signature]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Chat/ToolCall.cs#L85-L93
[tornado-ws]: https://github.com/lofcz/LlmTornado/blob/d014ceb7568e7871b5ddf45aafaeec4995e96419/src/LlmTornado/Responses/ResponsesWebSocketConnection.cs#L96-L139
[sk]: https://learn.microsoft.com/en-us/semantic-kernel/concepts/ai-services/chat-completion/function-calling/function-invocation
[anthropic-sdk]: https://github.com/anthropics/anthropic-sdk-csharp/blob/dd9fe8d2135a15430670af02d4422b336e824a01/src/Anthropic/AnthropicClientExtensions.cs#L904-L944
[google-sdk]: https://github.com/googleapis/dotnet-genai/blob/e7fc858ec89c07eb8389c4fa458e12b21dccad9f/Google.GenAI/GoogleGenAIChatClient.cs#L622-L680
[aws-sdk]: https://www.nuget.org/packages/AWS.Bedrock.MEAI/1.2.0
[aws-stream]: https://github.com/aws/aws-dotnet-ai/blob/b6fe3433c8fdbe77833c40eedabd9c866c02ddf5/src/AWS.Bedrock.MEAI/BedrockChatClient.cs#L325-L468
[router-stream]: https://openrouter.ai/docs/api_reference/streaming
[router-reasoning]: https://openrouter.ai/docs/guides/best-practices/reasoning-tokens
[google-signatures]: https://aistudio.google.com/docs/thought-signatures?generate-content=true#openai
[eager]: https://platform.claude.com/docs/en/agents-and-tools/tool-use/fine-grained-tool-streaming
[ws]: https://developers.openai.com/api/docs/guides/websocket-mode/
[grok-ws]: https://docs.grok.com/developers/advanced-api-usage/websocket-mode
[azure-responses]: https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/responses
