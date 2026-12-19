# Provider management

The local server manages saved **ChatGPT subscription**, **GitHub Copilot**,
**OpenAI API-key** and **custom OpenAI-compatible** connections. ChatGPT uses Responses;
Copilot uses Responses, Chat Completions or Anthropic Messages per model. Custom endpoints
use Responses or Chat Completions, with an API key or no authentication. The Ollama setup
uses the custom Chat Completions route. Urd owns chat history and tool execution for every
connection.

## Response compatibility warnings

Urd shows a non-blocking warning when it detects provider data that a completed chat response
could not retain. Parts of the response or context used on follow-up requests may be missing.
The warning does not measure model quality or mean that the entire response failed.

Checks follow the wire format, not the model name. They look for unfamiliar data in Chat
Completions choice and tool-call deltas and in Anthropic Messages content blocks and deltas.
For OpenAI Responses, Urd checks whether a streamed text annotation is absent from the completed
output used for replay. Optional fields and known metadata do not trigger warnings just for being
absent or present. These checks are bounded and cannot detect fields hidden by an SDK. Unsupported
responses that cannot be processed safely still fail as before.

On keyed custom Chat Completions routes, Urd keeps complete, ordered `reasoning_details`
from `https://openrouter.ai/api/v1/` and associates Gemini `extra_content.google.thought_signature`
with the original tool call from `https://generativelanguage.googleapis.com/v1beta/openai/`.
Capture is bounded to 64 KiB of extension data. Urd discards conflicting or unsupported
fragments rather than guessing how to join them. Native replay requires the same connection,
credential generation, API and model. Switching any of them keeps portable text and tool
exchanges but drops private reasoning and signatures.

The first warning in a conversation turn remains visible through tool follow-ups. It clears
on a new turn and is not saved in the transcript. The session snapshot identifies only the API
format and the kind of field affected, never the provider's field name or value.

## Source responsibilities

Under `source/backend/harness/providers/`:
- The root holds connection/model contracts and `ProviderManager`, which owns admission,
  credential fencing and shutdown. Model selections remain frozen execution inputs.
- `authentication/` holds sign-in attempt ownership and provider-specific OAuth flows.
- `copilot/` reads the account's selectable model catalog and supplies request metadata.
- `anthropic/` implements Anthropic Messages streaming for Copilot, not standalone Anthropic accounts.
- `openai/` holds SDK-specific adapters and native response preservation. `OpenAIModelProbe`
  discovers catalogs. Diagnostic prompts and conversations use the same inference adapter,
  stream validation and usage accounting. Absent counts remain unknown rather than becoming zero.

These are source organisation boundaries, not a new provider framework. Shared async locking
lives outside the session and provider domains.

## Storage and ownership

`UrdStore` replaces the former `SessionStore` name and owns the shared SQLite database.
[`DatabaseSchema.cs`](../../source/backend/harness/storage/DatabaseSchema.cs) owns the current schema
and supported version. Provider connections, host identity, model settings, native context,
frozen selections and transcript/request facts share that schema; there is no second database
or lease. Schema 36 is the durable-data baseline; the server upgrades supported schemas on startup
before loading provider data. Failed upgrades must leave the prior data recoverable; never
reset or attempt to downgrade a newer database.
`ProviderManager` borrows the store and owns the HTTP transport and WebSocket connector.
It drains requests, sign-ins and refresh/revocation work before disposal. The host joins
this drain with its existing HTTP/session shutdown barrier.

Provider credentials are encrypted in SQLite using the profile key held in the OS vault;
see [profile secret protection](profile-secrets.md) for migration, availability and recovery limits.
Older records remain untouched until the vault is usable and migration succeeds. Old backups
and plaintext remnants are not retroactively protected. Keep the data directory out of Git
and do not share database copies. HTTP reads expose configuration and credential status,
including credential-storage unavailability, never keys, tokens, refresh credentials or PKCE
verifiers. Browser sign-in URLs necessarily contain ephemeral public OAuth parameters.
Only send keys to endpoints you trust. Custom HTTP endpoints are permitted; they do
not provide HTTPS transport protection.

Configuration generation and credential version start at zero. Binding changes and
credential replacement increment both; token refresh increments only credential
version. Renames preserve credentials and catalogs. Custom endpoint/API/authentication
changes clear credentials and catalogs. Same-grant token rotation preserves a catalog;
a changed grant invalidates it and cannot be undone by a late discovery response.

## Local HTTP contract

Start the [local server](../development/server.md) and use its actual readiness origin.
All `/api` requests require `X-Urd-Client: browser`. The existing loopback-peer,
exact-Host/Origin rules apply; responses are `Cache-Control: no-store`.
POST bodies require JSON; commands shown as `{}` require an empty object.
JSON member/enum names are camelCase. There are no implicit network calls on GET.

Paths below start with `/api/providers`:

| Method and path | Body → successful response |
| --- | --- |
| GET `/` | Saved `ProviderConnection[]` |
| GET `/available` | Saved connections that are locally usable without a new sign-in; no network request |
| POST `/chatgpt` | `{name}` → 201 connection |
| POST `/github-copilot` | `{name}` → 201 connection |
| POST `/openai` | `{name}` → 201 connection |
| POST `/custom` | `{name, api, endpoint, authentication}` → 201 connection |
| GET `/{id}` | Connection |
| POST `/{id}/rename` | `{name, expectedName}` → connection. 409 if the saved name changed. |
| POST `/{id}/custom-settings` | `{expected, settings}` → connection. `expected` is the reviewed connection; 409 if it changed. |
| POST `/{id}/remove` | `{}` → 204; deletes local configuration and credentials |
| POST `/{id}/api-key` | `{connection, apiKey}` → credential status |
| GET `/{id}/credentials` | Credential status, not credential values |
| POST `/{id}/sign-in` | `{}` → attempt and browser authorization URL |
| GET `/sign-ins/{signInId}` | Attempt status |
| POST `/sign-ins/{signInId}/cancel` | `{}` → final attempt status |
| POST `/{id}/disconnect` | `{}` → `{connectionId, localCredentialsCleared, remoteRevocationConfirmed}` |
| GET `/{id}/models` | Last successful catalog or an empty unsampled catalog, with `refreshedAt` and the `referenceCapturedAt` observed at the start of enrichment when known |
| GET `/model-reference?since=…` | `{changed}` if the published Models.dev snapshot differs from the catalog read; omit `since` for a read without a reference snapshot |
| POST `/{id}/models/refresh` | `{}` → fetched and saved catalog; 409 `catalogRefreshInProgress` if a refresh is already running for that connection. With `?waitForActive=true`, observe the active refresh for the current grant instead. |
| GET `/{id}/bucket-suggestions` | `{connection, assignments:[{bucket,modelId}]}` from cached eligible catalog data |
| POST `/{id}/bucket-suggestions` | Same exact payload → 204; 409 if stale, without mutation |
| GET `/{id}/model-settings` | Saved per-model family/image-support records; no network request |
| POST `/{id}/model-settings` | `{connectionId, modelId, family, supportsImages, contextWindow, familyExplicit}` → saved record |
| POST `/{id}/model-tests` | `{modelId}` → response preview and available usage |

The model-reference read observes an already-running Models.dev download if no newer snapshot
is yet available. It returns after that attempt, never starts a download, and is independent of
provider discovery. Clients can reread cached catalogs after publication without polling.

A connection is `{id, name, route, api, endpoint, authentication}`. Custom `api` is
`openAIResponses` or `openAIChatCompletions`; `authentication` is `apiKey` or `none`.
Endpoints are HTTP(S) base URLs without credentials, query or fragment. Prefix paths
are retained and the trailing slash is normalized. API-key input includes the complete
connection view read by the caller: a stale binding is rejected, while a rename is safe.
Copilot connections use the canonical `openAIResponses` binding. Each catalog item declares its
actual `api`, which a frozen model selection carries separately as `modelApi`.

Custom Chat Completions connections with an API key at exactly `https://openrouter.ai/api/v1/`
use `models/user`, not the public directory. A denied or paginated response does not replace
the last good catalog. Urd skips rows whose advertised endpoints exclude Chat Completions
or whose listed inputs or outputs exclude text. It reads image input, the smaller of the model
and top-provider context limits, and the top provider's output limit. These fields do not prove
tool support or billing terms. Other compatible routes retain their configured `models` path.
For llama.cpp listings, Urd reads the runtime window when advertised, never `n_ctx_train`.
OpenAI-compatible catalogs are limited to 8 MiB and 16,384 rows.

## Bucket suggestions

First-run setup previews suggestions on its model step. After onboarding, only adding a new
provider can offer suggestions, inline in Settings → Providers. Opening Model buckets or
reconnecting an existing provider does not start the flow. GET reads the selected
provider's cached eligible catalog; it makes no network request and returns the
connection binding with exact model IDs for eligible tiers that are still empty.
For each tier it uses the highest numeric version of Luna (`small`), Terra (`medium`)
or Sol (`large`) represented in that catalog, preserving the exact eligible model ID.
The UI previews these assignments; only explicit user consent submits the exact
returned `connection` and `assignments` payload to POST. A stale payload returns 409
and changes nothing. Catalog refreshes, provider changes, chat startup and runtime
selection never apply or replace bucket choices implicitly. Suggestions are not a
runtime fallback.

## GitHub Copilot device sign-in

Urd follows Pi's VS Code Chat route. It bundles the public VS Code OAuth client ID and sends
these client identity headers to the Copilot token, catalog and inference endpoints:
`GitHubCopilotChat/0.35.0`, `vscode/1.107.0`, `copilot-chat/0.35.0` and integration ID
`vscode-chat`. `URD_GITHUB_COPILOT_CLIENT_ID` can override the OAuth client ID for diagnostics,
but a different app may not be authorized for the VS Code Chat service route. This integration
uses undocumented Copilot endpoints and is not a supported standalone GitHub API contract.

1. Add `/github-copilot`, then POST its `/sign-in`. Open `authorizationUrl` and enter
   the displayed `userCode` on GitHub. Urd polls only while that attempt is active.
2. Urd verifies the GitHub account, then exchanges the GitHub OAuth grant at
   `/copilot_internal/v2/token`. The short-lived Copilot service token is the bearer for model
   discovery and inference; the GitHub token is retained only to repeat that exchange.
3. Urd derives the API origin from the service token's single `proxy-ep` field and limits it
   to the known Individual, Business, Enterprise and generic Copilot API hosts. A token without
   that field uses the Individual origin. Urd then fetches `/models` automatically. A successful
   sign-in with `catalogRefreshFailed: true` keeps the credentials; retry via
   `/{id}/models/refresh`. Sign-in does not send a test prompt.
4. The account catalog controls model availability. Urd does not enable models or change
   policy. It lists selectable models with a supported transport, regardless of reported
   tool support. A frozen selection keeps its protocol; if discovery changes the model or
   protocol, reselect it. Urd does not switch protocols in response to an inference error.

The saved connection's canonical endpoint is `https://api.individual.githubcopilot.com/`.
Actual requests use the service token's allowlisted account origin. Service tokens refresh
before expiry by repeating the exchange with the retained GitHub grant. Credentials from the
former direct-grant route require sign-in again. Disconnect clears local tokens and catalog;
revoke the OAuth app's grant in GitHub if remote revocation is needed.

## ChatGPT flow

1. Add `/chatgpt`, then POST its `/sign-in`. Open the returned `authorizationUrl`
   yourself; the backend does not launch a browser. Repeated begin joins the same
   pending attempt. Attempts expire after ten minutes and do not survive restart.
2. The provider returns to `http://127.0.0.1:<actual-port>/auth/callback`. This GET does
   not require the API marker, but retains local peer/Host/Origin checks and no-store.
   State, PKCE, issued client ID, signed issuer/audience/expiry/nonce and returning
   account binding are checked before credentials are saved. Duplicate/stale callbacks
   cannot replace a newer attempt. The page contains only a static completion message.
3. Poll the attempt and read `/credentials`. Authentication, required plan scopes,
   discovery and completed inference are separate observations. Missing
   `resource.invoke` or `chatgpt.tokens.use.direct` prevents plan requests; it never
   selects paid API credentials as a fallback.
4. The UI requests a catalog automatically once the connection is usable. ChatGPT uses
   the plan `models[]` envelope, retaining visible entries in provider order. Custom
   discovery may be unsupported: supply an explicit model ID to `/model-tests` without
   first fetching a catalog.
5. With separate approval, POST `/model-tests` once. The fixed short greeting prompt
   requests streaming output with `store:false`, no tools, conversation or generation
   knobs. The diagnostic-only HTTP 503 retry policy below applies. Only a positive native terminal
   followed by stream cleanup counts as success. The preview is limited to 4096 characters;
   absent usage stays unknown. This is **not a spending cap** and does not create a saved chat.

Configuration/authentication commands and catalog refresh remain manager-owned if the
HTTP caller disconnects. Only one catalog refresh can run per connection. A duplicate
cannot start or queue another discovery. Browser discovery opts into waiting for the active
refresh so each tab sees its result. Leaving a tab stops its wait, not the refresh. A failed
refresh preserves the saved catalog.
Diagnostic cancellation follows its caller; network diagnostics have a two-minute deadline.
OAuth HTTP calls have thirty-second limits. Cancellation cannot undo an already accepted
provider request or guarantee no charge.

Credential refresh is shared per connection. Definite transient failures preserve the known grant
for a later explicit operation; rejected refresh credentials require sign-in. A lost token
exchange acknowledgement is not retried: the manager marks sign-in required, retaining
known credentials for disconnect. If that recovery write itself fails, the running
manager still requires sign-in; durable recovery cannot be promised when SQLite cannot write.
No rotated token is used before successful persistence.

Disconnect first saves a durable admission fence, cancels/joins provider work, waits for
any rotating refresh, then attempts revocation using the latest known refresh token.
It clears local tokens/catalog while retaining registration and host identity. A null
`remoteRevocationConfirmed` means no revocation was applicable; false means not confirmed. An
interrupted disconnect stays fenced after restart and can be explicitly repeated.
Remove only deletes local state; disconnect first when remote revocation is wanted.

## Shared model requests

`ProviderManager.CreateChatClient(expectedBinding)` returns a borrowed `IChatClient`.
Construction is offline; requests supply `ChatOptions.ModelId` and optional
`Reasoning.Effort`. Conversations and auxiliary operations share authentication, refresh,
request validation and transport without inheriting each other's session state. Disposing
a client view does not dispose the manager or another consumer's transport.

Both Responses and compatible Chat Completions stream through the official SDK/MEAI
adapter. Ordinary inference has no total wall-clock cutoff. Urd allows two minutes for
headers and the first decoded update. Subsequent reads have the same limit except on ChatGPT.

Main agent runs on the built-in ChatGPT OAuth and OpenAI API-key connections prefer
`wss://api.openai.com/v1/responses`. Each run owns its authenticated connection and uses
only the default stream. Events marked with a `stream_id` cannot authorize tools or retries.
Only ChatGPT sends `session-id`. There is no switch of account, model or billing route. Copilot,
custom endpoints, auxiliary requests and model probes keep their existing HTTP transports.

The first `response.create` sends full input with `store:false`. Later turns send only
appended input plus `previous_response_id` when the settings and full prefix (prior input
plus accepted output) match on that same live connection. A mismatch sends full input.
Compaction, a new execution, reconnect or credential change starts cold. Urd retires
connections before reuse after 55 seconds idle, 55 minutes total or 1,024 response IDs.
The SDK still reads a local stream of events; that does not mean an HTTP POST was sent.

A failed upgrade (ten-second limit) or socket loss before sending uses HTTPS. Urd can also
recover over HTTPS from a documented 400 rejection of the previous response ID or socket
lifetime limit **before** response creation. Automatic recovery stops if credentials change
between attempts. HTTPS uses full context without a previous ID for the rest of that run
on the same credentials. If a send may have reached the provider and the outcome is unknown,
Urd retracts provisional output and pauses the request. Silence, a malformed frame,
a mismatched response ID or a generic transient error cannot authorize a resend. This also
applies to fallback HTTPS: a gateway error, timeout or lost reply cannot trigger another POST.
An explicit HTTP 429 before streaming still follows the rate-limit or quota policy.
**Continue** can repeat billed inference; it does not repeat tools whose results were saved.

ChatGPT can buffer an entire answer. After the first update, Urd watches two independent signals:

- **Transport:** WebSockets use ping/pong (25-second interval, 20-second timeout). Over
  HTTPS, 45 seconds without bytes while reading pauses a fallback request immediately.
  Other ChatGPT HTTPS requests get one retry after cleanup and retraction of provisional
  output. A second silence pauses the affected request.
- **Model:** ten minutes without output pauses the affected request without replay. Heartbeats
  and repeated status events do not reset this deadline. Time spent saving updates is excluded.

After two minutes without model progress, a pending socket read or the next HTTPS body read
triggers a warning in that chat. It shows when the request will pause and clears when model
progress resumes or the attempt ends. A paused chat distinguishes a model wait from a
repeated transport timeout. **Continue** retries the saved request.

Neither timeout penalizes shared connection health. A timeout cancels and drains the read,
then reports the phase that stalled. It does not prove the provider never received the request.
Stop, disconnect and shutdown still cancel and drain owned work.
Diagnostics retain their separate two-minute total limit. `GetResponseAsync` consumes the same
guarded streaming path, not a second unvalidated implementation.

Conversations, prepasses and compaction retry transient inference failures on the same model:
HTTP 5xx (including 529 overload), ordinary 429 rate limits, other HTTP timeouts, connection
resets and HTTP streams cut short before positive completion. The uncertain send rule for
WebSockets and fallback HTTPS above takes precedence. Known quota and billing failures pause
without retry. Authentication, invalid requests and content-policy rejections fail without
retry. Context-length errors retain the existing compaction path. Unrecognized provider errors
are not assumed transient, and an attempt whose stream cannot be cleaned up is not retried.

Retries use a shared per-connection cooldown for classified transient failures, even before the
provider is marked down; this cooldown delays retries, not new calls. Healthy cooldown jitter is
0.5–1 second. Three transient inference failures in a rolling 30-second window mark the provider
down; a success does not erase failures still in that window. A 429 with a positive `Retry-After` marks it down immediately.

While down, live inference requests queue by connection ID and only one newly admitted probe may
run at a time. Diagnostics and model discovery bypass this queue and health tracking. Outage probe
backoff starts with 0.5–1 second jitter, grows exponentially to a 30–60 second cap, and respects
positive `Retry-After` as a minimum. After a successful probe, admission ramps from concurrency 1:
10 seconds and a successful completion from an attempt admitted at that limit are required before
doubling to 2, 4, 8, and then removing the limit. The probe counts at 1. Older attempts occupy
capacity but cannot validate a later limit. Only a transient failure returns the provider to down
state; queued work is admitted only into available slots.

A connection has one ten-minute wait deadline measured in monotonic time from the later of its
last useful wire progress or reply and the first transient failure of the current streak. Time
spent idle before the streak does not count. When the deadline expires, requests still waiting
on that connection pause; attempts already admitted and
work on other connections continue. Classified quota or billing errors pause the affected request
immediately. Queue waits remain cancellable by Stop, credential or binding replacement, disconnect
and shutdown. Provider recovery does not resume paused work. Only a new accepted prompt or Continue
on the primary chat resumes it, on the same selected model. The existing countdown still describes
timed retries after an ordinary rate limit, not every queued request. For the health read model, see
[provider resilience](../architecture/provider-resilience.md#provider-requests-and-health).

Each retry reuses the logical request and exact input, including saved tool results. Urd retracts
provisional text, reasoning previews and tool drafts from the failed attempt before sending again.
The attempt contributes no tool effects or model history, but retries can duplicate billed work;
usage accounting tracks provider exchanges separately. Compaction uses only the completed attempt's
summary. Each retry rebuilds the input from local history.

Model-test diagnostics keep their separate two-minute deadline and existing one short retry for
an explicit HTTP 503 before stream output where supported. Catalog reads and credential lifecycle
operations are not covered by the inference retry policy.

ChatGPT maps system instructions to `developer` messages at the request boundary; the plan
Responses endpoint rejects `system` messages. Saved starting context and other routes keep
their original roles.

Failed requests retain their classification, HTTP status and available provider error message,
code, parameter and request ID. A Responses stream error can carry its message, code and parameter
in a nested `error` object instead of top-level fields. When a standalone `error` is followed by
one matching `response.failed` or repeated error, the original rejection determines whether to
retry, pause or stop. They must agree on the code, parameter, rejection type and any known
response ID. Completed and incomplete envelopes must also match a known response ID before
usage is counted. A failed envelope may supply final usage, never output or tool calls. A conflict,
further output, or any update after `response.failed` or `response.completed` invalidates the
response without retrying.

In Chat Completions, a choice or stream error invalidates the exchange even if it follows
an apparent tool finish. Each raw choice is limited to 17 MiB, including framing, before
Urd parses its fields. Only one final usage report is accepted. On the keyed OpenRouter
route, a matching, otherwise empty repeated finish may carry that report; it cannot add
output or authorize calls on its own.

The local `provider-failure` diagnostic records the first `sdkTerminal`, a bounded error code
category and classification (`streamFailure`), and the next SDK update type if observed.
For ChatGPT and Responses sockets, `streamActivity.usageId` links it to the individual attempt.
Socket diagnostics report connection reuse, continuation and attempted frame bytes separately.
Counts of SSE `event:` lines or socket events (status, output, terminal and other) distinguish
bytes received from updates surfaced by the SDK. These are wire observations, not validated
progress; data-only SSE frames have no event name to count. Diagnostics contain no request content or raw event names.

A WebSocket peer close exposes its numeric close code when known, not the peer's free-form
close description. Known connection credentials are redacted before normalization and
truncation to 1024 characters. Raw response bodies,
headers and inner exceptions are not saved as diagnostics. Provider messages can still echo
prompt content; treat these local error records as private conversation data. Failed settlements
expose the retained error through snapshot, Stop and history reads, including after reopen; the
browser shows it inline.
Earlier failures cannot recover detail that was already discarded.

Text streams incrementally. Executable calls, final completion and native context are
withheld until the positive native terminal, complete SDK iteration/disposal, cancellation
callback drain and final manager grant check all succeed. A changed binding cannot redirect
a stale client to a new endpoint; a rename is harmless. Already accepted completion does
not become invalid merely because the caller later replaces credentials.

Supported requests are text/function/reasoning exchanges, with `store:false` and full
local history. Responses requests include encrypted reasoning for stateless continuation.
ChatGPT function declarations use the permitted `urd` namespace; this is offline wire
qualification, not live tool/discovery qualification. Unsupported content/options are
rejected rather than silently omitted, including named speakers, hosted tools, raw option
factories and explicit strict-function schema settings on the plan namespace path.
Protocol support for a reasoning effort does not establish support by a particular model.
ChatGPT plan and Copilot account catalogs advertise per-model `reasoningEfforts` in provider
spelling. Urd intersects advertised levels with the selected transport's supported levels;
`xhigh` is saved as `extraHigh` and is distinct from `max`. Copilot Anthropic Messages requires
`supportsAdaptiveThinking: true` as well as advertised levels. It sends `thinking.type: adaptive`
and `output_config.effort`; it does not map effort levels to budgeted thinking.

If an explicit selection is unavailable, Urd uses High when supported, otherwise the first
supported choice in picker order. An unset selection still starts at High. With an explicit
empty list, no recognized choices, or no supported Copilot metadata, Urd keeps the saved
selection, hides the picker, and sends no explicit effort. When ChatGPT's effort metadata is
absent, and on OpenAI/custom ID-only catalogs, Urd retains its standard choices and default.
Native-only `minimal` and `max` require explicit catalog support. A catalog refresh can pick up
new capabilities; no model-name heuristic supplies them. Schema 63 protects these new saved
strings from older builds. The automatic upgrade from 62 changes only the version; no stored
selections or preferences need rewriting.

Catalog reads resolve known OpenAI, Anthropic and Google model identities centrally; unknown
models remain family `other`. Official OpenAI and ChatGPT connections are OpenAI, Copilot uses
its vendor metadata when present, and otherwise identity comes from conservative model ID/name
patterns. An explicit saved family, including an explicit `other`, always wins. This metadata
does not enable a model or alter model policy.

Catalog reads include matching Models.dev release dates, model series and canonical IDs when
known. These describe models already discovered on the connection; they do not affect model
availability. The maker's ID and series are separate from Urd's model-policy family.

An explicit image restriction in the connection's model list (`imagesProhibited: true`) blocks
image requests even with a saved override. Otherwise image support defaults to the provider's
listing, then Models.dev for the serving provider's exact model, or allowed when unknown.
Another provider's image support or the public OpenAI API's support on a ChatGPT plan is
not evidence. An explicit provider rejection that says the model
does not accept images can turn support off for that exact connection and model, but only after
an image request (including a tool result) and only if there is no saved model setting. Learned
rejections override reference hints and do not become family overrides. A saved Images setting
can override these hints and learned rejections. Generic request failures and bad image
formats do not change settings, and rejected requests are not retried with the image removed.

Saved settings survive refresh/disconnect and are deleted only with their connection. Each
submission freezes its selection. If the chat still has an older selection after a rejection,
Urd blocks another image request locally rather than dropping the image. Reload Urd and reselect
the model to pick up the setting, or enable Images in model settings to override it.

`LlmProviderContext` captures a versioned native response scoped to connection ID, binding
generation, API and exact **requested** model ID, not the provider's resolved alias.
`LlmMessageProjection` prepares replay and adapts image/tool-result content for model requests.
Same-scope replay retains ordered native items, function IDs and private reasoning. When the
model, connection, generation or API changes, Urd builds history from the saved assistant text
and tool calls. Responses requests preserve known assistant phases (`commentary`, `final_answer`);
Chat Completions gets the text without a phase. Calls keep their IDs so results stay paired.
Private reasoning, provider item IDs and unrecognized metadata are not sent to the new scope.
This also applies to the recent history retained after compaction.

All providers allow up to 16 MiB of UTF-8 output per native response, including encrypted reasoning.
Stored context and Responses WebSocket events each allow 1 MiB more for framing. Urd rejects
oversized output rather than truncating it.
The codec retains appended-definition representations without implementing a discovery policy.
The database stores this envelope in
`execution_provider_context`, atomically with successful request completion and tool-call
authorization. Context reconstruction restores it instead of flattening native history;
legacy responses remain supported. Tool results remain paired and historical effects are
never replayed to repair context. Private reasoning is not appended to public transcript text.

## Browser settings

The workspace gear opens Settings. `source/ui/settings/Settings.tsx` owns
the shell; `source/ui/providers/settings/` owns the Providers page's connection forms and operation state.
Shared UI colour tokens and popover controls keep it aligned with the workspace.
The initial view has a compact **Add provider** header action and a plain list of set-up
providers, without routine connected-status labels. Setup means saved credentials or a
no-auth configuration, not current validity, model discovery or plan entitlement. Expired
credentials remain in the list with an attention label. Disconnect or binding changes that
clear required credentials return the connection to unfinished setup; no records are deleted
by this presentation rule. Unknown credential reads are reported rather than treated as
unfinished or silently omitted without explanation.

Add asks how to connect. **Sign in with ChatGPT** starts browser sign-in for Codex access
through a ChatGPT plan. **Use an OpenAI API key** uses separate API billing. **Ollama**
prefills `http://127.0.0.1:11434/v1` with Chat Completions and no API key. Change the URL
if Ollama runs elsewhere; the endpoint must be reachable from the Urd server, not just the
browser. Start Ollama and install a tool-capable model before using it with Urd. Urd discovers
models from Ollama; it does not download them or check their tool support. **Custom endpoint**
is for other compatible server URLs. The same chooser is used during onboarding.
Its **Finish setup** section resumes saved configurations that still need credentials and
allows their confirmed removal without completing setup; **Check setup** keeps failed/unknown
reads reachable. Production model pickers and bucket suggestions use only `/available`
connections, so unfinished or currently unusable connections remain manageable here without
appearing as model providers. Successful authentication offers **Done**
to return to the main list in Settings. In onboarding, **Next** becomes available when a usable
provider has models instead. Selecting a set-up provider opens its connection view; Back
returns to the list and search can
return directly to matching providers without stealing typing focus. Connected providers do
not show setup forms. Configuration, saved models and removal live under **Advanced**.
Catalog discovery runs automatically; a failed discovery offers **Retry**. A successful
empty catalog is not a failure.
New custom endpoints are named from their hostname; the Ollama preset is saved as a custom
connection named **Ollama**. Custom connections display their saved name. Successful creation
opens the connection view; rejected custom creation retains its draft.

The page supports ChatGPT, GitHub Copilot, OpenAI API-key and custom compatible connections: create,
custom binding changes, replace-only keys, sign-in/status/cancel, disconnect,
local removal and model discovery recovery. Binding changes, disconnect and removal require
inline confirmation because they may cancel active work. Removal does not promise remote
revocation. A connection status is not proof of model entitlement.

The owner remains mounted when the panel closes. Metadata refreshes automatically every
10 seconds while visible, every 2 seconds during pending sign-in, and on returning to the
panel. Read failures recover at the slower interval; there is no manual status button.
Reads stop while closed/hidden; accepted commands are not cancelled, automatically retried
or forgotten on panel reopen. Lost acknowledgements automatically reread saved state but
remain uncertain until the user explicitly permits another command. This is not a durable command receipt
across a full browser restart. The backend owns authentication regardless of panel lifetime.
Sign-in opens through an explicit external link; completion is observed through status
reads, not inferred from a popup closing. Key fields clear on dispatch, selection change
and close, and are never saved in browser storage. The UI discloses plaintext local storage.
Provider changes trigger offline catalog rereads without silently replacing chat selection.

## Usage and provider removal

A connection is mutable configuration, not the identity store for historical usage.
Submitted selections snapshot the connection ID, route, API, endpoint, requested model and
reasoning option independently of `provider_connections`. Removing or editing a connection
does not rewrite that snapshot or delete session receipts. Hostnames and display labels are
not unique accounting keys; recreating the same host must not merge distinct connections.

For chat requests, provider-reported usage is also persisted with request completion in
`execution_requests.usage_json`. The separate accounting ledger provides summaries and
API-equivalent prices; missing values remain unknown, never guessed from a live connection
or silently counted as zero. The submitted selection preserves its secret-free provider/API/
endpoint/model binding. Credentials, OAuth registration, catalogs and native response
envelopes are not required for usage retention.

See [usage accounting](usage.md) for closure and attribution.


## Qualification and open gates

Authentication, granted scopes, discovery, inference, tool execution and billing are
separate observations. Historical checks do not establish current acceptance for all
accounts, models or reasoning settings. Live sign-in and inference need separate user
approval; a diagnostic prompt has no guaranteed spending cap.

A bounded ChatGPT `gpt-6-luna` check covered sign-in, catalog, text, a harmless tool
round trip, SQLite continuation, Stop and revocation. A local Ollama `qwen3.5:9b`
check covered text, tools, reasoning-bearing continuation and Stop. Neither qualifies
other models, forced refresh, billing, UI or all failure modes. A separate two-turn ChatGPT
WebSocket adapter check predates production integration. Loopback upgrades and synthetic
recovery tests do not qualify the production connector, disconnect recovery or latency
against either live service. Separate one-prompt checks observed completed `max` requests for ChatGPT
`gpt-6-astra` and Copilot `claude-opus-5.5`, the latter with adaptive thinking. These checks
covered account discovery and native request serialization over HTTPS, not tools, UI or
continuation. See [usage](usage.md) for cache measurement and its limits.

Copilot uses the owner-selected VS Code Chat integration despite its undocumented,
unsupported standalone endpoints. A historical account check covered token exchange,
catalog and basic `claude-haiku-4.5` text; tools, images, continuation, cancellation,
rate limits and other accounts and policies remain unqualified. Catalog visibility is
not entitlement. API-key and custom routes require their own model/project and billing
qualification; standalone Anthropic and native Ollama adapters are not delivered.

A ChatGPT loopback OAuth callback reaches `127.0.0.1` on the browser device. A LAN
client cannot assume that is the backend; remote onboarding needs a separately qualified
flow. Never read existing third-party credentials to qualify a route.
