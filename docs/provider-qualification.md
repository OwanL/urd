# Provider access: qualification proposal

**2026-11-04 research, with the 2026-11-08 headless implementation update below.**
Scope: direct ChatGPT/Copilot subscriptions, API keys, and one local tool-capable
route. No Pi dependency, Codex/Copilot agent-runtime adoption, hosted Urd credential
broker, or Claude consumer-plan integration. This report selects no application
class hierarchy, project/folder layout, credential store, or model/tool loop.

## Next-slice owner alignment — 2026-11-08

The next slice is **headless provider management only**, separate from the first
browser increment. The owner approved **ChatGPT sign-in plus OpenAI API-key and
custom-compatible connections** as the initial provider set. No provider-management
UI, agent tools or wider harness implementation belongs to this slice. Broader
subscription/API/local coverage remains intended scope, not a requirement to deliver
all adapters now. Native Ollama and Anthropic API adapters are not in this initial set.

The proposed management design separates protocol, endpoint/connection and authentication:
a compatible API endpoint does not imply compatible subscription credentials. Proposed
operations cover saved connections, private credential changes, sign-in status/cancellation,
refresh/disconnect, model discovery or explicit model IDs, and explicit access checks.
Configuration reads should be offline; configured credentials, authenticated identity,
model discovery and successful inference should remain distinct observations. The owner
selected inclusion of an explicit single-model response test: fixed short prompt, no tools
or conversation integration, no automatic retries/fallbacks and no guaranteed spending cap.

The owner subsequently approved the connection view and configuration-manager surface,
using the existing local HTTP server, and confirmed that the manager owns credential
management. Initial credentials will be plaintext to avoid unlock passwords/key management;
this does not protect secrets accidentally committed to Git. Encryption may be revisited.
The owner also approved the authentication operation surface and library-first direction:
official OpenAI .NET SDK, Duende's focused OAuth/OIDC packages and Microsoft's JWT validation,
retaining the selected Microsoft.Extensions.AI boundary rather than adding an agent runtime.
The owner approved implementation with ChatGPT as the first complete headless path.
The later browser settings UI builds on that backend; the implemented
[provider-management contract](provider-management.md) records HTTP, persistence and
lifecycle behavior; its tests use synthetic transports and local SQLite/Kestrel only.
The offline suite is not live qualification evidence. At initial delivery, no live sign-in,
existing credential access, model request or charge had been authorized. The subsequent
separately approved live authentication check is recorded below. Earlier route research must be rechecked
against current provider contracts before implementation; Pi/Pie behavior is reference
material, not authority to reuse their integration identities or subscription routes.

## Live authentication check — 2026-11-08

The owner explicitly selected Urd's ChatGPT subscription OAuth flow, not Codex's
integration. A fresh isolated local instance completed browser authorization and callback,
validated the identity token, persisted credentials, and reported both required plan
scopes granted. No existing account credentials were reused and no catalog/inference
request was sent. The owner then requested disconnect and deletion: the provider
acknowledged revocation, Urd reported credentials cleared, and the test process and its
temporary data directory were removed. No account identifiers or tokens are recorded here.
This establishes one successful live sign-in/disconnect, not live refresh, restart recovery,
model-specific entitlement, inference or billing qualification.

## Live shared-request qualification — 2026-11-08

The owner separately approved live inference using a fresh temporary ChatGPT sign-in,
synthetic prompts, one harmless in-memory lookup function, and an existing local Ollama
endpoint. No previous credentials, personal chats or cloud Ollama aliases were used, and
no models were downloaded. The probe runs the public Core APIs from checkpoint `ab83a7d`, independently of
concurrent selection/UI changes; it does not qualify browser chat composition.

### ChatGPT Responses: GPT-6-Luna

Fresh OAuth and account-specific catalog retrieval succeeded. The owner selected the returned
`gpt-6-luna` ID. Reasoning/context settings were left at provider defaults; no model-name
capability, token-window or pricing assumption was introduced.

| Check | Observed result |
| --- | --- |
| Streaming greeting | Expected synthetic text, five text updates, one final completion; fully enumerated through cleanup. |
| Initial tool request | Failed before any function ran or successful native envelope was saved. The namespace declaration lacked its required `description` field. |
| Corrected tool round trip | After adding the namespace description, two requests completed through the real SDK/manager/session loop. The lookup executed once and its generated value appeared in the answer; two native response envelopes and one completed tool result were saved. |
| SQLite continuation | Closed and recreated the session manager, provider manager and SQLite store. The reopened conversation returned the saved lookup value without invoking the tool again. Three native envelopes were retained; the stored result hash was unchanged. |
| Public Stop | Sent Stop after actual text began. Acknowledgement was `Requested`; settlement was `Cancelled` approximately 105 ms later, with no additional tool invocation. This does not establish when remote computation stops or guarantee no allowance consumption. |
| Teardown | Provider acknowledged revocation, local credentials were cleared, the isolated process exited and its entire temporary database directory was deleted. |

The owner raised the bound from five to **six model-request attempts**, including the initial
failed tool request. No automatic retries or fallback route were enabled. The namespace fix is
`9193bfc`; an isolated `ab83a7d` source archive plus that patch passed locked restore, a zero-warning
Release build and **566/566 tests**, and independent review. The regression checks a nonblank
namespace description in the outgoing request. The current official
[NamespaceTool interface](https://github.com/openai/openai-node/blob/master/src/resources/responses/responses.ts)
requires `description: string`; its nested function description is a separate field.

This qualifies this account/model's basic text/function/continuation/Stop path, not every model,
reasoning effort, opaque-reasoning variant, forced refresh, billing policy, UI flow or provider
failure mode. Native fidelity and already-sent wire representation retain their broader offline
coverage; this live check observes saved envelopes/results and successful continuation rather
than recording raw authenticated traffic.

### ChatGPT plan: prompt-cache check — 2026-11-21

A bounded, synthetic `gpt-6-luna` check used the public Responses endpoint with
Urd's ChatGPT authorization, `store:false`, encrypted reasoning and full history
replay. The probe bypassed Urd's session loop; no tools ran. Each follow-up
retained the prior input and appended the native output and another short user
message. Only returned usage counts and diagnostic classifications were examined.

- Four consecutive requests (~2,150–2,200 input tokens) reported zero cache
  reads and zero writes. All three follow-ups requested a comparison against the
  preceding response; all returned `unavailable`, not a classified miss reason.
- Six interleaved calls compared no key with a stable `prompt_cache_key` (three
  calls per arm, ~15,800 input tokens each). Each arm had its own synthetic
  prefix to avoid warming the other. All six returned zero reads and zero writes.

A stable key was accepted but did not restore reuse in this test. It does not
establish a plan-wide restriction, a cacheable-length threshold, or the cause
of misses on other models. [OpenAI's caching guide](https://developers.openai.com/api/docs/guides/prompt-caching)
documents automatic routing from GPT-5.6 onward; a key separates accounting,
not a switch to enable writes. Do not infer subscription deductions from API
equivalent costs. A cross-route comparison needs the same model, prefix length,
workload and reasoning effort, and a positive control that actually records a hit.

#### Transport and session header comparison — 2026-11-21

The follow-up used synthetic Luna conversations (~16k and ~41k input tokens),
independent prefixes, low reasoning, `store:false`, and native history replay.
These were protocol probes, not instrumented Urd or Pie sessions. A hit here
means the provider reported positive `cached_tokens` on a follow-up; cold first
turns are excluded. HTTP and full-history WebSocket requests sent the prior
input and output again. Only the delta arm sent `previous_response_id`.

| Public ChatGPT plan route | Follow-ups with reads |
| --- | ---: |
| HTTP, no session header | 1/9 |
| HTTP, stable `session-id` header | 11/11 |
| HTTP, `session-id` changed every request | 0/4 |
| HTTP, body `prompt_cache_key` only (~41k) | 0/2 |
| One WebSocket, full history | 5/6 |
| One WebSocket, continuation delta | 4/4 |
| New WebSocket each turn, full history | 0/2 |

Positive controls: on the Codex backend, both full-history HTTP and same-socket
continuation reported 41,216 cached tokens on both ~41k follow-ups. On the
public route, an ~16k four-call namespaced lookup loop was included in the HTTP
rows above: 15,616 / 15,744 / 15,744 cached tokens with a stable header, zero
on all three without it. A separate Luna request with explicit breakpoint
configuration was rejected (`400 invalid_parameter`, `prompt_cache_options`);
it is not a cache miss and was not retried.

This favors testing a stable, opaque, conversation-scoped HTTP `session-id`
before introducing connection-local continuation state. It is the spelling used
by [Codex](https://github.com/openai/codex/blob/66618f0512ccd43ebd9784f3f0af3f9e93ca6d0c/codex-rs/codex-api/src/requests/headers.rs#L25-L33),
not a documented affinity guarantee in the [plan route contract](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations).
Do not infer equivalent allowance deductions or model-wide savings from one
account's Luna token counts. Verify the actual Urd SDK request and observe
Astra/Sol use before generalizing. No transport change is needed for replay
correctness, and none was made for these experiments.

Ordinary Urd conversations now set `session-id` on the built-in ChatGPT route
using the durable session GUID, including across reopen. Child sessions use their
own GUIDs. Auxiliary calls, probes, API-key and custom routes are unchanged.

#### Warm follow-up latency: HTTP vs WebSocket delta

A direct Luna protocol benchmark compared full-history HTTP with continuation on
one WebSocket. Both sent a stable session header. Three independent pairs of chats
(one ~16k and two ~41k synthetic prefixes) each ran one cold request and three
serial follow-ups per arm, alternating arm order. All 18 warm responses reported
cache reads. Timing starts before encoding the request and ends at the first
nonempty output text delta or the completed event; it excludes UI and tool time.

| Warm latency, 9 follow-ups per arm | HTTP | WebSocket |
| --- | ---: | ---: |
| Median first visible text | 1.994 s | 0.918 s |
| Median completion | 2.075 s | 1.016 s |

WebSocket completion was faster in 7/9 pairs. Mean paired saving was 0.85 s;
20 similar serial follow-ups would save about 17 s before connection setup
(0.84–0.92 s per socket here). The continuation frame was 284 bytes versus
74–196 kB of HTTP JSON, before any transport encoding. This measures the combined
transport and continuation path, not proof that upload alone caused the difference.

#### Run-scoped continuation (ChatGPT only)

A main conversation run now tries one authenticated Responses WebSocket. The SDK
still builds the full request from durable history. On the same socket, Urd sends
only appended input if the prior request configuration, input and completed output
match the rebuilt prefix. Otherwise it sends full input without a previous ID.
Once a compaction boundary is saved, Urd retires the run's socket and continuation.
The next conversation request opens a fresh socket and sends the full compacted
context. An idle socket can still report `Open` after its peer has closed it, so Urd
also retires the socket when the execution parks to wait for owned work, such as a
background timer. On wake, it sends full saved history and the new input or tool result
on a fresh connection; it does not rerun the tool. For consecutive requests, Urd still
retires the socket before sending after two minutes idle. This local reuse limit is not
a guarantee about when the provider closes a connection.
Reopen starts from durable history, not a socket handle. Auxiliary calls and other
routes stay on HTTP. Handshake failure before inference selects HTTPS for the run.
If the socket drops before the model stream starts, Urd drains the failed attempt and
retries the model request over HTTPS in the same run. It sends full input, including saved
tool results, without rerunning tools. The remaining requests in that run use HTTPS.
After the stream starts, a socket loss still fails the current request without replay, and
the next eligible run in that conversation uses HTTPS instead. Neither fallback is saved
to disk; later runs prefer a fresh WebSocket again.

Offline managed-session tests exercise a namespaced tool loop, reopening with a
fresh socket, partial streams, cancellation and stale completions without tool
replay. A scripted socket check also shows that the SDK can project a standalone
`error` but drop its nested code and message. Failure logs compare the wire and
SDK terminal kinds, with bounded status and error categories from the wire. They
do not save provider messages or response IDs. A live two-turn `gpt-6-luna` check through the .NET adapter used one
handshake and no HTTP requests: the first turn sent full input; the second sent
the confirmed response ID and only the new user message. Both answers completed
and matched the expected text. The plan endpoint's ID-less `codex.response.metadata`
preamble is not completion evidence. This check did not simulate a live disconnect.

### Local Ollama: compatible Chat Completions

Qualified the existing Ollama **0.40.13** service at `http://127.0.0.1:11434/v1` with
`qwen3.5:9b` (`Q4_K_M`, digest
`56671c2ab9385f9cfcb404638e32cd62d88e3501d44822208363c010179a3c90`).
No model was downloaded and no Ollama cloud alias was used. The server reported a 4,096-token
runtime context; Urd did not infer or impose that limit.

- Streamed the expected greeting and completed a harmless lookup/result round trip.
- Recreated SQLite/session/provider managers and recovered the result without repeating
  the effect. Public Stop after text began settled as `Cancelled` in approximately **115 ms**.
- Fidelity inspection exposed an adapter gap: this Ollama version emits and accepts
  `reasoning`, whereas pinned MEAI reads `reasoning_content` only. Fix `f951053` preserves
  either observed string field under its original name, rejects malformed or ambiguous
  reasoning, and strips private reasoning on scope changes. This is a compatible-API fix,
  not a native Ollama adapter or model-name heuristic.
- After the fix, a fresh two-request lookup round trip saved two reasoning-bearing native
  envelopes; SQLite continuation saved a third. The lookup value and stored result hash
  were retained, with exactly **one effect before and after reopen**. Offline tests also
  inspect actual SDK request bodies for same-scope replay and changed-model omission.

There were **ten local model-request attempts**: five initial checks, a two-request probe
that supplied incorrect lookup arguments and received an ordinary tool error with no effect,
and the final three-request successful fidelity/continuation check. No automatic retry or
fallback was enabled. This is not a model instruction-following reliability benchmark.
The final archived checkpoint plus both fixes passed **573/573 tests**, a zero-warning
Release build and independent review. Stop was measured before the reasoning-alias fix;
the final live rerun focused on the affected tool/history path.

The isolated harnesses exited and their temporary data/build directories were removed.
The borrowed Ollama service and installed model were left unchanged; its ordinary idle
cache expiry was not overridden. UI/composition qualification belongs to the separate UI
stream. Protocol evidence:
[Ollama 0.40.13 conversion](https://github.com/ollama/ollama/blob/v0.40.13/openai/openai.go),
[pinned MEAI streaming adapter](https://github.com/dotnet/extensions/blob/25f07afa51034e37b334210642d7dc5f191c142d/src/Libraries/Microsoft.Extensions.AI.OpenAI/OpenAIChatClient.cs).

## Original recommendation and owner input

Use **ChatGPT-plan → public OpenAI Responses** as the first representative
integration. It exercises the difficult retained requirements—direct sign-in,
refresh, stateless continuation and native tool-item fidelity—without adopting an
agent runtime. Keep Ollama as the alternative first usable route, not a substitute
for qualifying subscriptions. API-key providers follow; Copilot remains a distinct
access/support gap, not a silently dropped category.

Asked which account to implement first, the owner's exact answer was:
**“This doesnt really matter, either ollama or chatgpt”.** ChatGPT-first is therefore
this stream's sequencing recommendation, not a strong owner preference. No live
sign-in, credential use, model request, charge, or account change was authorized.

## Route matrix

**Evidence levels are separate:** documented interface → implementation evidence →
successful authentication → account/model entitlement → completed inference/tool
round trip. The live checks above establish ChatGPT authentication, catalog access and
completed text/tool continuation for the selected `gpt-6-luna`, not every account/model.
On **2026-11-28**, Urd's OAuth app signed in to a Copilot Business account.
The separate token exchange returned `403`. A later discovery-only check used the
original OAuth grant and the origin advertised by `/copilot_internal/user`:
`/models` returned `200`. A repeat with catalog counts showed eight entries;
GitHub flagged all eight `model_picker_enabled: false` and supplied no
`supported_endpoints` for any. Urd correctly exposed none. This verifies the
catalog HTTP path, not usable model access, billing, or inference. The same account's
GitHub settings confirmed an active Business seat, and GitHub's own web picker showed
24 options. The limited catalog is not an account-wide absence of selectable models.
With one grant and only `X-GitHub-Api-Version` changed, `2026-06-01`, `2025-04-01`,
and an omitted header returned eight, eight and seven entries respectively. No entry
was picker-enabled or advertised an inference endpoint in any response. This rules
out those version changes as a fix. [LiteLLM's custom-app experiment](https://github.com/BerriAI/litellm/pull/52386)
reported a larger catalog with the SDK's integration ID on a different grant. That
is evidence for client-specific routing, not permission to use another client's ID.

A second same-grant comparison passed one fresh Urd OAuth token to both Urd's
`/models` request and the official [`@microsoft/copilot-sdk` 2.0.4](https://www.npmjs.com/package/@microsoft/copilot-sdk/v/2.0.4)
`listModels()` in an isolated process with stored-account fallback disabled. Urd's
request again returned `200`, eight entries with the picker flag false, no advertised
inference endpoints, and zero selectable models. The SDK returned 28 models: 18 with
policy `enabled`, none with policy `disabled`, and 10 with another or absent policy
state. No client identity was overridden, no Copilot session was created, and no
inference was sent. This establishes different discovery results with the same grant,
not which headers, routing, or SDK processing produced the difference. The SDK result
is not evidence that the raw route permits any of those models. Keep Urd's model
checks and runtime unchanged; a standalone route needs a provider-supported contract.

Pie is not a control for Urd's direct route. The inspected Pi code in Pie uses a
bundled OAuth client ID and VS Code Chat headers, exchanges the GitHub token for
a Copilot service token, and attempts to enable models before listing them on
sign-in. Pie's catalog sync also retains the previous catalog when a refresh finds
no selectable models. Its production parser returned zero choices on a synthetic
copy of Urd's eight-row, picker-disabled response shape. The empty picker is not
explained by a filter Pie lacks. This is source and fixture evidence, not an
observation of a live Pie account or a reason to copy its identity or policy writes.
The published [`@earendil-works/pi-ai` 1.7.0](https://www.npmjs.com/package/@earendil-works/pi-ai/v/1.7.0)
keeps the embedded OAuth client, VS Code Chat identity, and token exchange. Its
picker fallback only applies on the Individual API origin and only includes
entries with explicit `policy.state: enabled`, so it does not explain the Business
check (no entry had that policy state).

Copilot SDK 2.0.4 can discover models without a session, but its general chat
methods send a prompt to a Copilot-owned session. The experimental stateless
Decisions interface returns Boolean, choice, or rating results, not chat or tool
calls. Neither is a drop-in model transport for Urd's conversation runtime.

On **2026-11-28**, the owner explicitly selected Pi's VS Code Chat route for Urd despite
that support boundary. Urd now bundles the same public OAuth client identity, exchanges the
GitHub grant for a short-lived Copilot service token, applies the VS Code Chat identity
headers to token, catalog and inference calls, and derives the allowlisted account API origin
from that token. This supersedes the earlier implementation recommendation above; it does
not turn the internal endpoints into a documented or supported standalone GitHub API.
No automatic model-policy writes were adopted. An authorized live probe on the same date forced
service-token exchange, fetched the account catalog and completed a basic `claude-haiku-4.5`
Anthropic Messages call through Urd. Copilot appended an OpenAI-style `[DONE]` marker after the
complete Anthropic `message_stop`; Urd accepts that marker only in that terminal position. This
verifies the selected account and basic text path, not a supported contract, tools, images,
continuation, cancellation, rate limits or other account policies.

The [VS Code Language Model API](https://code.visualstudio.com/api/extension-guides/ai/language-model)
is a separate model-only interface for extensions: it lists Copilot models with
user consent and accepts caller-supplied messages and tools. A real local VS Code
companion could be evaluated separately without moving Urd's conversation or tool
execution. It would require VS Code and would not qualify Urd's standalone OAuth
route. Off-editor use, message fidelity and live behavior are not qualified.

Official documentation below was inspected **2026-11-04**; mutable docs are not
version-pinned. Library/source pins are research evidence, not selected packages.

| Route | Documented access and request path | Focused implementation path | Qualification / limitation |
| --- | --- | --- | --- |
| **ChatGPT subscription** | Public-client OAuth/PKCE/OIDC with dynamic registration; bearer token → `POST https://api.openai.com/v1/responses`. Officially documented for open-source/local apps, with preview restrictions [O1–O5]. | OpenAI .NET `ResponsesClient` + MEAI Responses adapter; small route/auth/fidelity glue, not Codex. | Live OAuth, required scopes, catalog retrieval, selected `gpt-6-luna` text/tool/SQLite continuation, Stop and acknowledged revocation verified on 2026-11-08. Allowance/pricing, other models and forced refresh remain unqualified. Paid/remotely hosted offerings have a separate OpenAI interest process; a remote UI to one's local backend does not by itself establish eligibility for a different deployment. |
| **GitHub Copilot subscription** | GitHub documents device OAuth and using app tokens with its SDK. Its SDK adopts the Copilot agent runtime, including experimental native in-process transport; neither transport meets Urd's boundary [G1]. | Urd now follows Pi's device OAuth → internal Copilot token exchange → OpenAI-compatible model transport, with the VS Code Chat client identity selected by the owner [G2–G3]. | Implemented but still **not provider-qualified**: no supported standalone inference contract was established in the inspected official docs. Account/model policy and endpoint stability remain service-controlled. |
| **OpenAI API key** | Bearer project API key → `POST https://api.openai.com/v1/responses`; SSE and client-executed functions [A1]. | Same official OpenAI/MEAI model-client family, separate credential and route settings. | Documented API access, not included ChatGPT-plan billing. Exact model/project permissions, billing and limits require a key and approved calls. Do not apply generic API-key options to the more restricted plan route. |
| **Anthropic API key** | `POST https://api.anthropic.com/v1/messages`; API key (`x-api-key` remains supported; current docs also document bearer), API-version header; SSE `tool_use` / `tool_result` [A2]. | Official Anthropic C# `AsIChatClient()` for ordinary Messages; native inline-tool beta requires separate fidelity work [L1]. | API-only by owner decision. Qualify chosen SDK/API-version pair, model access and limits. No Claude consumer-plan work. Existing adapter's inline-tool drops/default settings are not resolved by successful authentication. |
| **Local Ollama** | Native `/api/chat` supports NDJSON and ordinary tools [M1]; this implementation instead uses compatible `/v1/chat/completions`. | Official OpenAI/MEAI adapter with native reasoning-field preservation. Native OllamaSharp remains outside this checkpoint. | Existing 0.40.13 / local `qwen3.5:9b` qualified for text, tool/result, reasoning-bearing SQLite continuation and Stop as recorded above. No downloads or cloud routing. Broader tool reliability, other models and native discovery are not established. |

## First route: exact auth → request → tool continuation

This is the current **documented contract**, not a claim that Urd has passed it.

1. **Host and sign-in attempt.** Persist one opaque `ext_agent_host_id` for the
   backend host before first sign-in; a once-generated `urn:uuid:<UUIDv4>` is a
   supported format. Start a loopback listener at
   `http://127.0.0.1:<available-port>/auth/callback`, then open the system browser.
   Keep fresh random state, nonce and S256 PKCE verifier per attempt. The exact
   callback URI is reused in that attempt's code exchange; subsequent attempts
   may change the port, not scheme/host/path. `localhost` is not a substitute [O1].
2. **Authorize.** Open `https://auth.openai.com/api/accounts/authorize` with
   `response_type=code`, redirect URI, state, nonce, PKCE challenge/method,
   `resource=https://api.openai.com/v1`, host ID, and scopes
   `openid profile email offline_access resource.invoke chatgpt.tokens.use.direct`.
   Initial registration uses `client_id=dynamic_agent_client` and
   `agent_name_hint=Urd`; returning sign-in uses the saved **issued** client ID,
   omitting the name hint. A retained ID-token hint is only a sign-in hint [O1].
3. **Callback and exchange.** Validate state even for denial. Initial success must
   return an issued `client_id`; never persist/use `dynamic_agent_client` for token
   exchange. Returning callbacks cannot change the selected registration's ID.
   Form POST `grant_type=authorization_code`, issued client ID, code, verifier,
   exact redirect URI and resource to
   `https://auth.openai.com/api/accounts/oauth/token`; **no client secret** [O1].
4. **Validate, then activate.** Require and validate the ID token's signature,
   issuer `https://auth.openai.com`, audience = issued client ID, expiry and saved
   nonce against OpenAI's discovery/JWKS. Bind verified subject and issued client
   ID together; email is a display hint, not account/workspace identity. Verify
   token-response granted scopes, particularly `chatgpt.tokens.use.direct`, before
   inference. Missing plan scope means signed in but plan access disabled—not a
   reason to silently use paid API credentials. Persist the selected registration,
   tokens, granted scopes and expiry atomically in protected local storage [O1–O3].
5. **Refresh and sign-out.** Serialize refresh per credential set. Near expiry,
   form POST `grant_type=refresh_token`, issued client ID, latest refresh token and
   resource to the same token endpoint; omit scope to retain the grant. Atomically
   replace access token, expiry, scopes and rotating refresh token. Docs specify
   one-hour access tokens and renewable 30-day refresh tokens; honor returned
   timing rather than assuming an eternal login. Terminal refresh-token errors
   require reauthorization; transient failures do not justify erasing credentials.
   Sign-out stops requests, attempts refresh-token revocation using discovery's
   endpoint, then clears local tokens. Report unconfirmed remote revocation;
   retain registration/host identity for later sign-in [O2–O3].
6. **Discover actual choices.** `GET https://api.openai.com/v1/models` with the
   selected access token returns this route's **`models` array**, not assumed
   API-key catalog shape. Display entries with `visibility:"list"` in server
   order, using `display_name`; send `slug` as `model`. Refresh on account switch.
   Listing a model is still not proof an inference will be admitted [O4].
7. **Build one Responses request.** Send bearer access token, `store:false`,
   `stream:true`, and an `input` array carrying required history. Use `instructions`
   or developer messages; explicit `type:"message", role:"system"` is rejected.
   Omit `previous_response_id`; HTTP continuation is locally reconstructed.
   Do not send unsupported knobs such as `max_output_tokens`, temperature/top_p,
   metadata, conversation, background or prompt-cache retention; [O5] owns the
   full exclusion list. Request `include:["reasoning.encrypted_content"]` when
   retaining opaque reasoning for stateless continuation; verify the chosen
   model/route accepts the complete serialized body, not just SDK construction.
8. **Expose and execute native tools.** Function/custom definitions must be grouped
   in namespaces **or** supplied through an ordered input item of the form
   `{"type":"additional_tools","role":"developer","tools":[<function definitions>]}`.
   The latter makes definitions available at that history position [O5–O6].
   Preserve definition/schema/order and returned native function item `id`,
   `call_id`, name, namespace when present, and arguments. Accumulate streamed
   arguments; Urd's execution owner admits/executes the completed call. Append
   `{"type":"function_call_output","call_id":"<same call_id>","output":"<result>"}`
   after the corresponding assistant/native items, then resend the complete input.
   Preserve reasoning item IDs/encrypted content and native item ordering too.
   Exposing a historical definition never authorizes execution by itself.
9. **Complete, or report the actual failure.** Read SSE through
   `response.completed`; neither HTTP 200, text deltas nor clean EOF proves
   success. Treat `response.failed`, `response.incomplete`, explicit error events,
   cancellation and truncation distinctly. A quota failure can arrive after the
   stream opens. Keep status, structured error code/parameter and request ID,
   without credentials; some admission errors have only a `detail` body [O4–O5].

**Unavailable on this plan route:** Responses `tool_search`, even client-executed;
image generation, file search, Code Interpreter, native computer use and hosted
MCP/connectors; Files upload and transcription APIs; audio/video input. Local
shell/MCP tools exposed as permitted functions are a different mechanism.
Text/image/file inputs depend on the chosen model. None of these limits implies
that the general API-key Responses API lacks those features [O5].

## Reuse only where it helps

- **Model calls:** qualify OpenAI .NET **2.14.0** + MEAI **10.11.0** as a focused
  starting pair, not a fresh HTTP/SSE implementation. The Responses adapter is
  experimental. Urd still needs route-required settings, access-token refresh
  integration and native-item persistence/terminal checks. Ordinary MEAI
  `ChatOptions.Tools` alone does not establish the required namespace/additional
  item wire shape. Execution Design owns the loop/fidelity comparison [L1–L2].
- **OAuth:** Duende.IdentityModel.OidcClient **7.1.1**, source
  `ab00474eb5311c3b4431b992e7296e779f5904aa`, is an Apache-2.0 focused candidate,
  not an approved dependency. Its manual flow supplies PKCE/state and code
  exchange. Source reads the current options' client ID at exchange, making the
  dynamic-issued-ID handoff feasible with isolated per-attempt options [L3].
  **It is not plug-and-play:** inspected code does not generate/check nonce;
  signature requirement defaults false and its fallback merely decodes claims.
  A missing ID token is accepted by the generic flow. Supply maintained JWT/JWKS
  validation, require the token, enforce nonce/identity/scopes, validate state on
  error callbacks, and handle issued-ID/resource parameters. Do not write crypto
  or weaken OpenAI's validation contract to fit defaults. The offline follow-up
  below now exercises these mechanics; it does not qualify live authentication.
- **Copilot:** independent source exchanges a GitHub OAuth token using
  `GET https://api.github.com/copilot_internal/v2/token`, bearer auth, for a
  short-lived Copilot token. “Refresh” repeats that exchange; its so-called
  refresh credential is the GitHub token, not an OAuth refresh token. Catwalk's
  generator uses returned `endpoints.api`, `/models` and `supported_endpoints`
  to select `/responses` versus `/chat/completions`; Crush itself uses its catalog
  rather than proving fresh per-user discovery. Fixed VS Code/Copilot integration
  headers and another app's OAuth client ID are compatibility evidence, **not
  defaults approved for Urd**. Reuse ordinary transport only after resolving this
  route-specific authorization/support gap; do not adopt the full runtime [G2–G3].
- **Local correction:** current Ollama streaming-tool guidance explicitly says
  replay `thinking`, `content` and `tool_calls`. The older research's “no Ollama
  input slot” explanation is not a safe current server claim. Pinned OllamaSharp's
  reported thinking drop/synthetic IDs remain adapter issues to recheck, not
  proof that local models cannot support coherent continuation [M1, L1].

## Minimal responsibilities and portability

These are behaviors, **not proposed classes or filesystem boundaries**:

- **Account connection:** selected provider/route, endpoint, verified identity and
  registration, user-facing label and enabled model choices. Keep ChatGPT
  registrations separate even when emails match. Authentication, scope granted,
  catalog retrieval and completed inference are distinct statuses.
- **Credential ownership:** backend-local storage, per-credential refresh
  serialization, atomic replacement, sign-out/revocation and redaction. No token
  in browser storage, transcripts, usage analytics or source control; no broker
  and no import of Pie sign-ins. A model request snapshots its selected connection;
  changing the UI account must not splice another account's token into that run.
- **Provider boundary:** obtain a current credential, enforce exact route/model
  settings, preserve native context/usage/errors, and report completion correctly.
  Selection, allowed fallbacks and tool execution remain separate responsibilities.
  Never infer “subscription” means free/unlimited, or silently enable another
  billing route; ChatGPT app limits/credits and shared plan usage still apply.
- **Windows → macOS → Linux:** protected local files are documented by OpenAI;
  Unix `0600` is not a Windows ACL. Decide native protection/credential-store
  integration during implementation, without requiring a Windows-only facility
  on every OS. Keychain/Secret Service availability and background/headless access
  need tests if selected. Same-host loopback/browser launch and occupied-port
  handling need OS qualification.
- **Remote browser caveat:** the OAuth callback returns to `127.0.0.1` on the
  browser's device. A phone/LAN browser cannot simply complete the backend's
  local callback. Initial same-machine sign-in is the documented baseline;
  remote onboarding needs a separately qualified flow, not an invented LAN
  redirect. Ordinary remote use after backend sign-in is a separate question.
  Browser Design has this dependency; no remote-auth design is selected here.

## Verification and next qualification sequence

**Initial research performed read-only public documentation/source checks.** It
made no authenticated requests and ran no live/local model, credential probe or build.
The separately authorized offline follow-up below adds synthetic executable evidence.
Independent source checks covered Copilot, API-key/local routes and the focused
OAuth candidate. Direct OpenAI docs and public OIDC discovery were read; they
establish endpoints/contracts, not deployment or account eligibility.

Execution Design separately exercised the real pinned OpenAI/MEAI adapter against
local synthetic HTTP/SSE. Its current findings: ordered `additional_tools` survives
with an assistant MEAI carrier (native role remains developer); developer-role raw
content drops; ordinary JSON loses raw provider items, explicit reconstruction
restores them; function `call_id` survives but the native item ID must be captured
from raw streaming events before coalescing; encrypted reasoning/ID survives;
errors are not necessarily exceptions. These are **mock transport mechanics**, not
OpenAI acceptance or entitlement. Final fixture evidence belongs in
[execution-design.md](execution-design.md), not duplicated provider test claims.

1. **Before login:** finish fixture coverage for the restricted plan request,
   ordered native items, malformed/failed/incomplete/truncated streams, cancellation
   and restart reconstruction. Synthetic OAuth dynamic client-ID exchange,
   signed-token validation failures and denial/missing scope checks are now
   covered by the offline follow-up below. Same-account refresh
   races, replacement persistence and revocation failure remain untested. These
   are bounded qualification steps, not an auth framework.
2. **Owner-approved account test:** fresh Urd-only registration, verify identity
   and scopes, then retrieve that account's catalog. Ask specifically before
   launching sign-in or storing credentials. Do not read existing Pie tokens.
3. **Separately bounded inference approval:** choose a returned model; approve
   a short text request and a two-request harmless function/result round trip,
   no automatic retries/fallbacks. State allowance/credit implications up front.
   The route rejects `max_output_tokens`, so that field cannot be promised as a
   spending cap. Observe actual terminal completion and usage; then qualify
   refresh, reauthorization and native append with the same account.
4. **Broaden deliberately:** API-key OpenAI/Anthropic using their own documented
   settings and approved billing; Ollama using an explicitly local tool-capable
   model/server under the shared heavy-work lease. Do not download/run a model
   opportunistically on this memory-constrained host. Repeat the meaningful
   tool/continuation/cancellation tests, not a huge SDK matrix.
5. **Copilot decision gate:** first establish Urd-appropriate app/integration
   authorization or obtain provider confirmation. If only an internal-compatible
   route remains, present the concrete support/maintenance tradeoff to the owner
   before implementing or signing in. Success with one account/model cannot
   establish every plan, model, enterprise policy or geographic entitlement.

**Historical initial scaffold gates:** live access was not needed to build the scaffold.
The subsequent ChatGPT check above now establishes one real account/model/tool round trip,
SQLite continuation and revocation. Forced credential renewal, broader models/routes,
chosen-platform UI onboarding and additional live failure handling remain separate gates.
Copilot support remains its own gap. There is no
outstanding owner question in this session and no production work is authorized
by this report.

## Offline auth follow-up — 2026-11-04

**Authorized:** the owner's “Yes—start both” covered this bounded fake-provider
experiment, not live sign-in or a production dependency choice. **Result: candidate
mechanics fit with explicit glue; defaults alone do not meet the route contract.**

Ran the real **Duende.IdentityModel.OidcClient 7.1.1** package plus maintained
**Microsoft.IdentityModel.JsonWebTokens 8.23.0** (Microsoft's active 8.x line;
MIT, source `8b16f418b3d587416d293e9ba34c5d310781cdb3` [L4]). Windows x64, .NET SDK
10.0.403/runtime 10.0.14. The 35-case executable uses an in-process
`HttpMessageHandler` for fake discovery, authorization, token and JWKS endpoints
on reserved `.invalid` domains; no socket-backed handler exists. Per-case RSA-2048
keys are generated/disposed in memory. Real Duende constructs authorization/code
requests, fetches discovery/JWKS and invokes the supplied validator; Microsoft's
JWT library verifies signatures/issuer/audience/lifetime using those public keys.
No crypto implementation or production auth classes were introduced.

| Executed check | Finding / necessary glue |
| --- | --- |
| New and returning registration | `dynamic_agent_client` authorization → issued ID in code POST and ID-token audience works by changing **isolated attempt options** before `ProcessResponseAsync`. Without handoff, the fake rejects exchange. Reject missing/placeholder issued IDs and returning-ID substitution before exchange; returning callback may omit ID. |
| PKCE and parameters | Real S256 challenge matches generated verifier; fake token endpoint rejects altered verifier. Exact redirect URI/resource, form encoding and absence of client secret/Authorization header checked. Returning authorization omits the registration name hint. |
| State, including denial | Wrong/missing state rejected before exchange; valid denial exchanges no code. Control confirms Duende checks success state but returns `access_denied` without checking denial state. Pre-check **all** callbacks before using error or issued ID. |
| Required signed identity | Valid signed token succeeds. Unsigned/wrong-key, wrong issuer/audience, expired/no-expiry, wrong/missing nonce and missing subject are rejected. Maintained JWT validation handles crypto and standard claims; attempt-bound nonce/subject checks are explicit. Missing ID token needs a separate presence gate: even `RequireIdentityTokenSignature=true` does not require a token or invoke the validator when absent. |
| Unsafe-default controls | Executed controls accept missing/unsigned ID tokens and a wrong nonce; authorization generates no nonce by default. Supply a fresh nonce and validator rather than treating generic OAuth success as verified OIDC identity. |
| Granted scopes | Missing plan/invoke scope, absent token-response scope, callback-only scope and substring lookalikes leave valid identity **signed in, plan use disabled**. Check exact token-response grants; never infer access from requested/callback scopes or silently fall back to API billing. |
| Small refresh check | Issued ID/resource, omitted scope, rotated access/refresh tokens, returned expiry, next use of replacement and stale-token `invalid_grant` all exercised. **New seam:** `RefreshTokenAsync` returns neither granted scope nor raw `TokenResponse`, even when fake refresh narrows scope. Use a scope-preserving lower-level Duende refresh response (plus applicable validation) or another verified seam; do not silently retain obsolete grants. That alternative was not implemented here. |

**Evidence:** `C:\Users\OwanLazic\AppData\Local\Temp\urd-foundation-streams-6268b517\offline-auth-b3a39851\`
contains `Program.cs`, `AuthProbe.csproj`, `packages.lock.json`, `results.json`,
`build.log`, `run.log`, reproduction notes and pinned/public source snapshots.
Final build: **0 warnings/errors; 35/35 cases passed**, including controls that
intentionally demonstrate unsafe defaults. Fixtures/logs are temporary local
artifacts, not committed regression infrastructure. Independent acceptance review
covers fixture assertions and the distinction between library behavior and glue.

**Recommendation:** retain this as a viable candidate, not a selected dependency.
The code-flow handoff is not a blocker; required glue is explicit callback ordering,
per-attempt ID/nonce state, maintained signature/claim validation, mandatory identity
and granted-scope gating. Refresh scope propagation needs attention before adoption.
The bounded fixture is not an estimate of production implementation cost.

**Not established:** real OpenAI registration, actual signing algorithms/key rollover,
JWKS cache/network failures, account/model entitlement or inference; browser/loopback
listener behavior, concurrent sign-ins, refresh serialization/races, durable atomic
replacement, refresh ID-token handling, revocation, cancellation/retry policy or
platform secret protection. No real endpoints for authentication/inference, personal
configuration, credentials, browser or model calls were used. No owner decision is
pending; production auth structure and live-account approval remain separate gates.

### Scope-preserving refresh seam — subsequent offline check

**Pass: the scope-loss seam above has a supported lower-level path.** Five added
cases use `HttpClient.RequestRefreshTokenAsync(RefreshTokenRequest)` from the
already-present **Duende.IdentityModel 8.1.0**, returning `TokenResponse` rather
than OidcClient's reduced result. No new dependency or custom OAuth exchange.

- Explicitly narrowed response scopes survive and disable plan use. Omitted
  response scope retains the **known refresh grant**, tested with both full and
  initially narrowed grants; it never substitutes requested login scopes.
  [RFC 6749 §§5.1/6](https://www.rfc-editor.org/rfc/rfc6749.html#section-6)
  defines this default: omitted request scope means originally granted scope;
  omitted response scope means that requested/default scope. A narrowed access
  token alone does not redefine the refresh-token grant. This tests standards
  semantics, not a claim that OpenAI actually omits response scope.
- Rotated tokens and `expires_in` survive; in-memory replacement/expiry projection
  and using the replacement on the next refresh pass.
- Terminal **HTTP 400 / `invalid_grant` / Protocol** remains distinct from
  **HTTP 503 / Http**, including its `temporarily_unavailable` JSON body and
  `Retry-After`. HTTP errors expose the reason phrase via `Error`; use
  `TryGet("error")` for the structured body. Test caller glue requests
  reauthorization for the former and preserves credentials for the latter;
  no retry engine or durable store was built.

**Recommendation:** reuse remains viable with OidcClient for code-flow mechanics
and the lower-level response for scope-preserving refresh; this gap no longer
blocks the candidate. This is not production dependency approval. Raw refresh
transport does **not** validate returned ID tokens; refresh identity rules and
all previously listed live-account, race, storage and revocation gaps remain.
Malformed/empty scope responses, absent replacement token, transport exceptions,
cancellation and retry timing were not added to this check.

Same temporary evidence directory: original 35-case artifacts retained in
`initial/`; current executable/logs show **40/40 passed**, build **0 warnings/errors**.
Independent read-only acceptance review approved the new assertions and claims;
see `review-refresh.md`. No live endpoints, credentials or browser. Source pin:
[`47a77f2dbda08f418ec95af04fc75529768dc1e2`](https://github.com/DuendeSoftware/foss/blob/47a77f2dbda08f418ec95af04fc75529768dc1e2/identity-model/src/IdentityModel/Client/HttpClientTokenRequestExtensions.cs).

## Sources

All live documents accessed 2026-11-04; pinned source links fix the inspected code.

- **L4:** Microsoft [JWT 8.23.0 package/source metadata](https://api.nuget.org/v3-flatcontainer/microsoft.identitymodel.jsonwebtokens/8.23.0/microsoft.identitymodel.jsonwebtokens.nuspec), [8.x support status](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet#versions).

- **O1:** OpenAI [OSS/local overview](https://developers.openai.com/siwc/token-sharing-open-source), [registration/sign-in](https://developers.openai.com/siwc/token-sharing-open-source/sign-in).
- **O2:** [Accounts, refresh, revocation and credential handling](https://developers.openai.com/siwc/token-sharing-open-source/profiles-and-sessions), [token lifetimes](https://developers.openai.com/siwc/token-sharing-open-source/token-reference).
- **O3:** [Errors/recovery](https://developers.openai.com/siwc/token-sharing-open-source/errors-and-recovery), [public OIDC discovery](https://auth.openai.com/.well-known/openid-configuration).
- **O4:** [Account-specific models and inference](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference).
- **O5:** [Plan preview restrictions](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations).
- **O6:** [Function tools/namespaces](https://developers.openai.com/api/docs/guides/function-calling), [additional_tools position contract](https://developers.openai.com/api/docs/guides/tools-tool-search#add-tools-at-a-specific-point-in-the-input). The latter's general `tool_search` examples are **not** supported by the plan route.
- **G1:** GitHub [device OAuth](https://docs.github.com/en/apps/oauth-apps/building-oauth-apps/authorizing-oauth-apps#device-flow); Copilot SDK pin `d28a13687fbe122c14e81fbb9cd01725e051bb14` [architecture](https://github.com/github/copilot-sdk/blob/d28a13687fbe122c14e81fbb9cd01725e051bb14/README.md#architecture), [app OAuth integration](https://github.com/github/copilot-sdk/blob/d28a13687fbe122c14e81fbb9cd01725e051bb14/docs/setup/github-oauth.md); [Copilot REST index](https://docs.github.com/en/rest/copilot), [terms](https://docs.github.com/en/site-policy/github-terms/github-terms-for-additional-products-and-features#github-copilot), [model pricing](https://docs.github.com/en/copilot/reference/copilot-billing/models-and-pricing).
- **G2:** Crush pin `d391cee20d1942794aec5ea6faff07170444211f`: [device/exchange implementation](https://github.com/charmbracelet/crush/blob/d391cee20d1942794aec5ea6faff07170444211f/internal/oauth/copilot/oauth.go), [headers](https://github.com/charmbracelet/crush/blob/d391cee20d1942794aec5ea6faff07170444211f/internal/oauth/copilot/http.go), [inference setup](https://github.com/charmbracelet/crush/blob/d391cee20d1942794aec5ea6faff07170444211f/internal/agent/coordinator.go#L1186-L1238).
- **G3:** Catwalk pin `ccecdc1afd2d21f8bf6b07367913ae483f02f195`: [endpoint/model catalog generator](https://github.com/charmbracelet/catwalk/blob/ccecdc1afd2d21f8bf6b07367913ae483f02f195/cmd/copilot/main.go#L154-L269).
- **A1:** OpenAI [API authentication](https://developers.openai.com/api/reference/overview), [Responses streaming](https://developers.openai.com/api/docs/guides/streaming-responses), functions in O6.
- **A2:** Anthropic [API auth/base URL](https://platform.claude.com/docs/en/api/overview), [versioning](https://platform.claude.com/docs/en/api/versioning), [Messages streaming](https://platform.claude.com/docs/en/build-with-claude/streaming), [tools](https://platform.claude.com/docs/en/agents-and-tools/tool-use/overview).
- **M1:** Ollama [local/cloud authentication](https://docs.ollama.com/api/authentication), [chat API](https://docs.ollama.com/api/chat), [streaming/tool continuation](https://docs.ollama.com/capabilities/tool-calling), [Qwen3:8b](https://ollama.com/library/qwen3:8b).
- **L1:** [Discovery Design's route table](discovery-design.md#route-evidence-and-gaps) retains pinned OpenAI/Anthropic/OllamaSharp adapter findings; the Ollama correction above controls.
- **L2:** MEAI [Responses adapter at v10.11.0](https://github.com/dotnet/extensions/blob/25f07afa51034e37b334210642d7dc5f191c142d/src/Libraries/Microsoft.Extensions.AI.OpenAI/OpenAIResponsesChatClient.cs); [OpenAI .NET 2.14.0 source](https://github.com/openai/openai-dotnet/tree/2e77b08828145f658ec04e49aec87abb1543c553).
- **L3:** Duende [7.1.1 package/source metadata](https://api.nuget.org/v3-flatcontainer/duende.identitymodel.oidcclient/7.1.1/duende.identitymodel.oidcclient.nuspec), [manual flow](https://docs.duendesoftware.com/identitymodel-oidcclient/manual/); pinned [AuthorizeClient](https://github.com/DuendeSoftware/foss/blob/ab00474eb5311c3b4431b992e7296e779f5904aa/identity-model-oidc-client/src/IdentityModel.OidcClient/AuthorizeClient.cs), [ResponseProcessor](https://github.com/DuendeSoftware/foss/blob/ab00474eb5311c3b4431b992e7296e779f5904aa/identity-model-oidc-client/src/IdentityModel.OidcClient/ResponseProcessor.cs), [Policy](https://github.com/DuendeSoftware/foss/blob/ab00474eb5311c3b4431b992e7296e779f5904aa/identity-model-oidc-client/src/IdentityModel.OidcClient/Policy.cs), [decode-only fallback](https://github.com/DuendeSoftware/foss/blob/ab00474eb5311c3b4431b992e7296e779f5904aa/identity-model-oidc-client/src/IdentityModel.OidcClient/NoValidationIdentityTokenValidator.cs), [Apache-2.0 license](https://github.com/DuendeSoftware/foss/blob/ab00474eb5311c3b4431b992e7296e779f5904aa/LICENSE).
