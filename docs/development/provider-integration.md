# Provider integration — working comparison

19 December 2026 · Research and proposed trials, not a migration decision. [Providers](../features/providers.md)
owns current behaviour and qualification; [usage](../features/usage.md) owns accounting.

**Keep the connection and model picker in Urd. Compare libraries one protocol at a time.**
None of the reviewed packages both discovers what a particular account can use and reliably
supplies all the metadata, streaming and continuation behaviour Urd needs. A good stream
adapter is still valuable. It shouldn't have to know how Urd stores a key, approves an edit
or resumes a paused request.

- **Baseline:** the existing Microsoft.Extensions.AI (MEAI) boundary and official .NET clients.
  Fix or rule out losses in Urd's own response capture before attributing them to an SDK.
- **First challenger:** try PiSharp.AI offline on two-turn tool calls. Its source handles
  several wire formats Urd needs, including two different kinds of private reasoning on Chat
  Completions. Compare against the baseline, not against writing every protocol from scratch.
- **Independent work:** improve per-account discovery and picker metadata regardless of the
  stream library. Test warm continuation separately. Neither requires replacing working logins.

This compares repository code, package metadata, upstream source and provider documentation.
No new candidate was installed or run inside Urd. The [earlier experiments](#what-the-experiments-show)
used Urd's existing stack. No sign-in, paid test or account change is part of this review.

## Comparison at a glance

| Option | Setup and secrets | Account discovery | Picker metadata | Stream and transport |
| --- | --- | --- | --- | --- |
| Official .NET + MEAI | Reuse Urd logins and vault | Per-vendor calls | Varies by endpoint; no common rates | Existing SSE path; inspect native events for replay |
| PiSharp.AI | Inject credentials; bypass Copilot login | Packaged models, not live grants | Snapshot plus thinking mappings | Indexed tool fragments and opaque replay; cached socket path for Codex |
| Pi.Ai | Separate C# port; avoid ambient credentials | Filters configured lists; refresh hooks | Embedded limits, effort and tiered costs | Indexed calls; check buffering and cancellation; Codex socket |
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

**CLI qualification:** the reviewed checkout's in-progress `ProviderCommands` separates
`providers list` / `inspect`, `add` / `add-custom`, `sign-in` / `sign-in-status` or `set-key`,
cached `models`, network `refresh` and potentially billable `test`. `sign-in` prints a private
handoff, so it is not a safe agent status query. Its model list is narrower than the picker.
Check `urd providers --help` on the actual build: the older portable CLI inspected did not
advertise this group. Aim for the same server-owned setup and discovery from either surface,
not a second SDK-specific CLI or separate browser settings.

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
| OpenRouter | Compare [model metadata][router-list] (modalities, parameters, limits, pricing) with authenticated `/models/user` for that key and region. | A [Pi helper][router-helper] returns the full catalog on 401/403/404. Don't present that fallback as account access. Verify units and routing constraints. |
| Direct Anthropic API | [List models][anthropic-list] and read [capabilities and token limits][anthropic-info] when supplied. | Separate API key and Messages contract. A Copilot model named Claude doesn't grant direct access. |
| Gemini / Vertex | [Gemini model metadata][gemini-list] includes generation methods and token limits. For Vertex, qualify the actual cloud project, region, identity and endpoint. | Public Gemini IDs are not a list of permitted Vertex deployments. Confirm the exact API and version for tools and thinking. |
| Azure / Bedrock | Azure: [resource deployments][azure-list], not base model IDs. Bedrock: [regional list][aws-list] plus [availability][aws-access] for authorization, agreement and entitlement. | Management permissions may differ from inference. Allow explicit deployment/profile configuration rather than expanding access or treating a denied list as empty. |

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
login. That conflicts with Urd's read-only discovery. Keep Urd's own sign-in, refresh and
endpoint checks even in a successful protocol trial. Avoid SDK credential searches, implicit
telemetry and provider-side storage. [Semantic Kernel][sk] supports manual tool invocation,
but adding a second orchestrator or a hosted gateway does not solve those requirements.

**Official comparators for new routes:** [Anthropic 13.22.0][anthropic-sdk] exposes JSON
fragments and thinking signatures; [Google.GenAI 2.7.0][google-sdk] captures native parts;
[AWS.Bedrock.MEAI 1.2.0][aws-sdk] has a [ConverseStream adapter][aws-stream] for signed and
redacted reasoning. Check the actual outgoing next request after reopening a profile. The
AWS source revision was not pinned by its package metadata. These are source leads, not a
verified restore, dependency graph or live qualification.

## What the experiments show

**Replay, offline.** On the 15 December portable build, scripted Chat Completions streams
contained two indexed calls. Both IDs and result associations survived. The native SDK update
exposed [OpenRouter `reasoning_details`][router-reasoning] and a Gemini-compatible
`tool_calls[i].extra_content.google.thought_signature` in separate fixtures. Urd warned about
unsupported data and lost those fields while rebuilding the assistant message. Restoring just
the missing data in memory made [existing replay][projection] send it in the original scope,
not after a generation change. This was a JSON round trip, not a database restart or provider
acceptance test. [Native Google signatures][google-signatures] are a separate wire format.
Test [capture][capture] and [stream state][state] before changing the transport.

**Tool timing, live Urd probes on 18 December.** Ten cold first turns on public ChatGPT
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

[ToolDraftBuffer][drafts] already tracks up to 16 preview slots, publishes initial identities
and coalesces intermediate changes over 75 ms. [The transcript][tail] replaces previews with
durable rows. Test first provider fragment → first draft → first visible row separately.
Multiple calls, fragmented arguments, legal interleaving and permission to run concurrently
are four different properties. For example, [Claude eager input streaming][eager] is a
per-tool option, not proof that Copilot forwards it. Never run partial JSON, a repaired `{}`
or an apparently complete call before clean terminal validation, cleanup and Urd authorization.

## When a WebSocket actually saves work

**Production ChatGPT inference uses HTTPS and full history.** The [server][server] uses the
public [ProviderManager constructor][manager], which leaves the internal `connectSocket`
delegate null. [Inference][inference] checks it before opening a socket. [Socket run][socket]
and [continuation][continuation] are injectable test paths. The pinned [.NET Responses client][oa-stream]
reads server-sent events (SSE); Urd's [socket bridge][bridge] presents frames as SSE to it.
A prior [two-turn adapter check][qualification] and the fresh probes above do not establish
a production connection or safe disconnect recovery.

| Route | Continuation to evaluate |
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
(e.g. tool results). Urd's test path still serializes and hashes the full input locally.
Smaller frames don't prove less CPU, fewer billed tokens, prompt-cache hits or earlier output.

Invalidate on credential or binding change, socket loss, mismatched tools/instructions,
compaction, branch change, incomplete turn or restart. Keep local history authoritative.
Use full history when reuse is unavailable **before send**. After an uncertain send, don't
blindly replay over HTTPS: drain, account and apply [Urd's retry and pause rules][resilience].
Preserve separate transport-silence and model-progress checks; heartbeats aren't output.

## Qualification order and stopping rules

1. **Reproduce before replacing.** Use scripted handlers, inert declarations, dummy credentials
   and an owned temporary profile. Save, close, reopen and inspect the next outgoing body.
   Include interleaved calls, ordered and encrypted reasoning, per-part signatures, opaque
   Copilot data and old records. Allowlist and bound native data; don't persist arbitrary SDK
   objects. Change connection, generation, API and requested model independently. Portable
   text and paired calls remain; private data must not cross scopes.
2. **Run the same fixtures against the baseline and PiSharp.AI.** Include absent, duplicate
   and conflicting terminals, late usage and errors, malformed calls, cancellation at headers,
   body and disposal, stale grants, slow consumers and disconnect. Require zero unauthorized
   effects, no hidden sends, correct provisional retraction and one receipt per exchange.
   Reject a route if it needs a second parser or weakens error, memory or cancellation bounds.
3. **Exercise setup and picker independently.** Two accounts with disjoint lists, new IDs
   absent from packaged data, scope changes during refresh, pagination, empty, denied, offline,
   stale, unknown and free prices. Compare UI and CLI choices. Verify no policy writes, probes,
   credential leakage, automatic bucket changes or silent fallback. Any durable schema change
   needs [migration and failure recovery](../architecture/overview.md) on owned profiles.
4. **Only with separate approval, qualify live routes.** Record sign-in, discovery, text,
   harmless tool round trip, restart, Stop and usage separately. Compare matched long tool
   loops over pooled HTTPS, fresh socket, warm full-input socket and warm suffix reuse. Count
   request bytes, prefix hits, first useful output, first draft, completion, cleanup, memory,
   retries and disconnects. Record durations and counts, not payloads. Keep HTTPS unless warm
   reuse materially improves repeated turns without worse tail waits, privacy or recovery.

**Decision after the trial:** adopt only where the candidate removes more provider-specific
code than it adds and passes the same safety checks. Otherwise retain the current adapter.
No existing account needs to move to make that decision.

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
[client]: ../../source/backend/harness/providers/ProviderChatClient.cs
[packages]: ../../source/backend/Urd.Core.csproj
[inference]: ../../source/backend/harness/providers/openai/OpenAIInferenceClient.cs
[messages]: ../../source/backend/harness/providers/anthropic/AnthropicInferenceClient.cs
[requests]: ../../source/backend/harness/providers/ProviderRequests.cs
[execution]: ../../source/backend/harness/execution/SessionToolExecution.cs
[projection]: ../../source/backend/harness/providers/openai/LlmMessageProjection.cs
[capture]: ../../source/backend/harness/providers/openai/LlmProviderContext.cs
[state]: ../../source/backend/harness/providers/openai/ProviderStreamState.cs
[drafts]: ../../source/backend/harness/execution/ToolDraftBuffer.cs
[tail]: ../../source/ui/chat/transcript/TranscriptTailDrafts.ts
[server]: ../../source/hosting/server/Program.cs
[socket]: ../../source/backend/harness/providers/openai/ChatGptSocketRun.cs
[bridge]: ../../source/backend/harness/providers/openai/ResponsesSocketStream.cs
[continuation]: ../../source/backend/harness/providers/openai/ChatGptContinuation.cs
[qualification]: ../features/providers.md#qualification-and-open-gates
[resilience]: ../architecture/provider-resilience.md

[plan-models]: https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference
[plan-rules]: https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations
[oa-list]: https://developers.openai.com/api/reference/resources/models/methods/list
[oa-stream]: https://github.com/openai/openai-dotnet/blob/2e77b08828145f658ec04e49aec87abb1543c553/OpenAI.Responses/src/Custom/ResponsesClient.cs#L226-L271
[router-list]: https://openrouter.ai/docs/api/api-reference/models/list-all-models-and-their-properties
[router-helper]: https://github.com/earendil-works/pi/blob/v1.10.0/packages/ai/src/providers/openrouter.ts#L17-L49
[anthropic-list]: https://github.com/anthropics/anthropic-sdk-csharp/blob/dd9fe8d2135a15430670af02d4422b336e824a01/src/Anthropic/Services/ModelService.cs#L141-L174
[anthropic-info]: https://github.com/anthropics/anthropic-sdk-csharp/blob/dd9fe8d2135a15430670af02d4422b336e824a01/src/Anthropic/Models/Models/ModelInfo.cs#L32-L143
[gemini-list]: https://aistudio.google.com/api-reference/models
[azure-list]: https://learn.microsoft.com/en-us/rest/api/aiservices/accountmanagement/deployments/list
[aws-list]: https://docs.aws.amazon.com/bedrock/latest/APIReference/API_ListFoundationModels.html
[aws-access]: https://docs.aws.amazon.com/bedrock/latest/APIReference/API_GetFoundationModelAvailability.html

[sharp]: https://www.nuget.org/packages/PiSharp.AI/1.9.0.2
[sharp-factory]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Providers/NativeProviderFactory.cs
[sharp-in]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Providers/OpenAICompletionsWireSource.cs#L422-L539
[sharp-out]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Protocols/OpenAICompletions/CompletionsTranscriptProjector.cs#L279-L347
[sharp-catalog]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Catalogs/CurrentModelCatalog.cs
[sharp-refresh]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.ModelRuntime/Models/RemoteModelCatalog.cs#L146-L258
[sharp-runtime]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.ModelRuntime/PiSharp.ModelRuntime.csproj#L8
[sharp-login]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Authentication/OAuth/GitHubCopilotOAuth.cs#L79-L87
[sharp-ws]: https://github.com/jkelly/PiSharp/blob/v1.9.0.2/src/PiSharp.AI/Protocols/OpenAICodexResponses/OpenAICodexResponsesTransport.WebSocket.cs#L311-L343

[pinet]: https://www.nuget.org/packages/Pi.Ai/1.10.0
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
[router-reasoning]: https://openrouter.ai/docs/guides/best-practices/reasoning-tokens
[google-signatures]: https://aistudio.google.com/docs/thought-signatures?generate-content=true#openai
[eager]: https://platform.claude.com/docs/en/agents-and-tools/tool-use/fine-grained-tool-streaming
[ws]: https://developers.openai.com/api/docs/guides/websocket-mode/
[grok-ws]: https://docs.grok.com/developers/advanced-api-usage/websocket-mode
[azure-responses]: https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/responses
