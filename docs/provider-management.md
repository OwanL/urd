# Provider management

The local server manages saved **ChatGPT subscription**, **GitHub Copilot**,
**OpenAI API-key** and **custom OpenAI-compatible** connections. ChatGPT uses Responses;
Copilot uses Responses, Chat Completions or Anthropic Messages per model. Custom endpoints
use Responses or Chat Completions, with an API key or no authentication. The Ollama setup
uses the custom Chat Completions route. Urd owns chat history and tool execution for every
connection.

## Source responsibilities

Under `source/backend/harness/providers/`:
- The root holds connection/model contracts and `ProviderManager`, which owns admission,
  credential fencing and shutdown. Model selections remain frozen execution inputs.
- `authentication/` holds sign-in attempt ownership and provider-specific OAuth flows.
- `copilot/` reads the account's selectable model catalog and supplies request metadata.
- `anthropic/` implements Anthropic Messages streaming for Copilot, not standalone Anthropic accounts.
- `openai/` holds SDK-specific adapters and native response preservation. `OpenAIModelProbe`
  discovers catalogs and sends diagnostic test prompts; `OpenAIInferenceClient` sends ordinary
  model requests. Both use `ProviderTokenUsage` for optional native token counts; absent counts
  remain unknown rather than becoming zero.

These are source organisation boundaries, not a new provider framework. Shared async locking
lives outside the session and provider domains.

## Storage and ownership

`UrdStore` replaces the former `SessionStore` name and owns the shared SQLite database.
[`DatabaseSchema.cs`](../source/backend/harness/storage/DatabaseSchema.cs) owns the current schema
and supported version. Provider connections, host identity, model settings, native context,
frozen selections and transcript/request facts share that schema; there is no second database
or lease. Schema 36 is the durable-data baseline; the server upgrades supported older schemas
before loading provider data.
`ProviderManager` borrows the store, owns its HTTP transport, and drains requests,
sign-ins and refresh/revocation work before disposal. The host joins this drain with
its existing HTTP/session shutdown barrier.

Credentials are **plaintext in SQLite**, including its journal/WAL files and backups.
Keep the data directory out of Git and do not share database copies. HTTP reads expose
configuration and credential status, never keys, tokens, refresh credentials or PKCE
verifiers. Browser sign-in URLs necessarily contain ephemeral public OAuth parameters.
Only send keys to endpoints you trust. Custom HTTP endpoints are permitted; they do
not provide HTTPS transport protection.

Configuration generation and credential version start at zero. Binding changes and
credential replacement increment both; token refresh increments only credential
version. Renames preserve credentials and catalogs. Custom endpoint/API/authentication
changes clear credentials and catalogs. Same-grant token rotation preserves a catalog;
a changed grant invalidates it and cannot be undone by a late discovery response.

## Local HTTP contract

Start the [local server](server-development.md#run) and use its actual readiness origin.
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
| POST `/{id}/rename` | `{name}` → connection |
| POST `/{id}/custom-settings` | Custom settings → connection |
| POST `/{id}/remove` | `{}` → 204; deletes local configuration and credentials |
| POST `/{id}/api-key` | `{connection, apiKey}` → credential status |
| GET `/{id}/credentials` | Credential status, not credential values |
| POST `/{id}/sign-in` | `{}` → attempt and browser authorization URL |
| GET `/sign-ins/{signInId}` | Attempt status |
| POST `/sign-ins/{signInId}/cancel` | `{}` → final attempt status |
| POST `/{id}/disconnect` | `{}` → `{connectionId, localCredentialsCleared, remoteRevocationConfirmed}` |
| GET `/{id}/models` | Last successful catalog, including `refreshedAt`, or an empty unsampled catalog |
| POST `/{id}/models/refresh` | `{}` → fetched and saved catalog; 409 `catalogRefreshInProgress` if a refresh is already running for that connection. With `?waitForActive=true`, observe the active refresh for the current grant instead. |
| GET `/{id}/bucket-suggestions` | `{connection, assignments:[{bucket,modelId}]}` from cached eligible catalog data |
| POST `/{id}/bucket-suggestions` | Same exact payload → 204; 409 if stale, without mutation |
| GET `/{id}/model-settings` | Saved per-model family/image-support records; no network request |
| POST `/{id}/model-settings` | `{connectionId, modelId, family, supportsImages, contextWindow, familyExplicit}` → saved record |
| POST `/{id}/model-tests` | `{modelId}` → response preview and available usage |

A connection is `{id, name, route, api, endpoint, authentication}`. Custom `api` is
`openAIResponses` or `openAIChatCompletions`; `authentication` is `apiKey` or `none`.
Endpoints are HTTP(S) base URLs without credentials, query or fragment. Prefix paths
are retained and the trailing slash is normalized. API-key input includes the complete
connection view read by the caller: a stale binding is rejected, while a rename is safe.
Copilot connections use the canonical `openAIResponses` binding. Each catalog item declares its
actual `api`, which a frozen model selection carries separately as `modelApi`.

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
   knobs. The shared HTTP 503 retry policy below applies. Only a positive native terminal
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
adapter. Ordinary inference has no total wall-clock cutoff. While reading from the
provider, Urd allows up to two minutes for response headers, the first decoded stream
event, or each next event (including the end of the stream). Non-text events count as
progress; time spent processing updates locally does not. A timeout cancels and drains
the read, then reports the phase that stalled. It does not prove the provider never
received the request. Stop, disconnect and shutdown still cancel and drain owned work.
Diagnostics retain their separate two-minute total limit. `GetResponseAsync` consumes the same
guarded streaming path, not a second unvalidated implementation.

A confirmed HTTP 429 before output retries the same model request, with jittered exponential
backoff and no queue. Urd never retries earlier than `Retry-After` or starts another retry five
minutes or more after the first rejection. The window does not cut off an active response. Known
quota and billing failures, ambiguous stream errors and partial responses are not retried. Stop,
credential or binding replacement, disconnect and shutdown cancel a retry wait. The active chat
shows the countdown for its conversation request as live state; it is not saved or resumed after
restart. Retries do not replay tool calls or switch providers.

Any model inference request that receives an explicit HTTP 503 before any stream event gets
one retry after a random delay of 500–999 ms, or longer if `Retry-After` requires it. If
`Retry-After` exceeds two seconds or the retry also returns a 503, the caller handles the failure
as usual (for example, prepass falls back). The same rule applies to chat, compaction, prepass
and model tests. This policy does not retry connection failures, partial streams, authentication or catalog reads.

If a ChatGPT WebSocket drops before the model stream starts, Urd switches the current run
to HTTPS and retries that model request once with the usual HTTP retry rules. The lost attempt may also have reached
ChatGPT and counted against usage. Urd resends only model input, including any saved tool
results; it does not rerun tools or submit a new chat message. After the stream has started,
Urd keeps partial output and does not retry the request. The next eligible run in that chat
uses HTTPS instead.

ChatGPT maps system instructions to `developer` messages at the request boundary; the plan
Responses endpoint rejects `system` messages. Saved starting context and other routes keep
their original roles.

Failed requests retain their classification, HTTP status and available provider error message,
code, parameter and request ID. Known connection credentials are redacted before normalization
and truncation to 1024 characters. Raw response bodies, headers and inner exceptions are not
saved as diagnostics. Provider messages can still echo prompt content; treat these local error
records as private conversation data. Failed settlements expose the retained error through
snapshot, Stop and history reads, including after reopen; the browser shows it inline.
Earlier failures cannot recover detail that was already discarded.

Text streams incrementally. Executable calls, final completion and native context are
withheld until the positive native terminal, complete SDK iteration/disposal, cancellation
callback drain and final manager grant check all succeed. A changed binding cannot redirect
a stale client to a new endpoint; a rename is harmless. Already accepted completion does
not become invalid merely because the caller later replaces credentials.

Supported requests are text/function/reasoning exchanges, with `store:false` and full
history. Responses requests include encrypted reasoning for stateless continuation.
ChatGPT function declarations use the permitted `urd` namespace; this is offline wire
qualification, not live tool/discovery qualification. Unsupported content/options are
rejected rather than silently omitted, including named speakers, hosted tools, raw option
factories and explicit strict-function schema settings on the plan namespace path.
Protocol support for a reasoning effort does not establish support by a particular model.
For Copilot, the picker and request layer use only efforts advertised by that model that
its selected transport can send. If the selected effort is unavailable, use High when
supported, otherwise the first supported choice in picker order. With no supported choices,
Urd keeps the selected effort (High if unset), hides the picker, and sends no explicit effort.
This includes Copilot's Anthropic Messages transport, which does not send a thinking
configuration. Other providers' ID/name catalogs leave effort compatibility unknown;
no model-name heuristic fills it in.

Catalog reads resolve known OpenAI, Anthropic and Google model identities centrally; unknown
models remain family `other`. Official OpenAI and ChatGPT connections are OpenAI, Copilot uses
its vendor metadata when present, and otherwise identity comes from conservative model ID/name
patterns. An explicit saved family, including an explicit `other`, always wins. This metadata
does not enable a model or alter model policy.

Models allow image input by default. An explicit provider rejection that says the model does
not accept images can turn support off for that exact connection and model, but only after an
image request and only if there is no saved model setting. Learned image rejection records do
not become family overrides. A saved Images setting always wins. Generic request failures and
bad image formats do not change settings, and rejected requests are not retried with the image
removed.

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
This also applies to the recent history retained after compaction. Native payloads have a 4 MiB UTF-8 limit and
are rejected rather than truncated. The codec retains appended-definition representations
without implementing a discovery policy. Schema 7 stores this envelope in
`execution_provider_context`, atomically with successful request completion and tool-call
authorization. Context reconstruction restores it instead of flattening native history;
legacy responses remain supported. Tool results remain paired and historical effects are
never replayed to repair context. Private reasoning is not appended to public transcript text.

## Browser settings

The workspace gear opens a compact Settings panel following Pie's header/search/category
composition, initially with one **Providers** page. `source/ui/settings/Settings.tsx` owns
the shell; `source/ui/providers/settings/` owns connection forms and operation state.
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

Isolated captured-server Chromium checks covered create/edit/key/disconnect/remove,
catalog refresh, destructive confirmation, accepted Create with a lost acknowledgement,
close/reopen, duplicate guards, search, focus restoration, retained chat drafts, mobile and
short-height scrolling. OAuth UI transitions were intercepted with synthetic statuses;
this UI check made **no real sign-in or inference requests**. The earlier live backend
qualification below is separate. UI static checks, unit tests and the Vite build passed;
independent code and visual reviews approved. The later layout reorganization was checked
on desktop/mobile with stateful synthetic API responses, including rejected creation,
create during initial loading, close/reopen during creation, key clearing and removal.
Hostname setup and automatic status updates were also checked, including draft retention,
no polling after close, and no automatic mutations or model discovery.
The progressive-disclosure flow additionally covered back/search focus, hidden advanced
controls, API-key replacement, sign-in handoff/cancel/completion and narrow/short viewports.
Set-up-only membership was checked with no-auth locals, expired credentials, unknown reads,
resuming unfinished authentication, completing setup, disconnecting and pending creation
across close/reopen. These are membership rules, not an online health check.
These layout checks do not add backend or live-authentication qualification.
The temporary fixture process/database was
removed; shared workspace integration and palette/tab changes are coordinated separately.

## Usage and provider removal

A connection is mutable configuration, not the identity store for historical usage.
Submitted selections snapshot the connection ID, route, API, endpoint, requested model and
reasoning option independently of `provider_connections`. Removing or editing a connection
does not rewrite that snapshot or delete session receipts. Hostnames and display labels are
not unique accounting keys; recreating the same host must not merge distinct connections.

For chat requests, when a provider response reports usage, Core accumulates and persists
the usage details with that request's completion in `execution_requests.usage_json`. These
values are not exposed as a summary or price. Missing values remain unknown, never guessed from a live connection
or silently counted as zero. The submitted selection preserves its secret-free provider/API/
endpoint/model binding, but account attribution and provider-resolved model IDs are not
established by the current usage record. Credentials, OAuth registration, catalogs and native
response envelopes are not required for usage retention.

A compact post-closure summary still needs its own design and attribution contract; follow the
[compact post-closure summary policy](ARCHITECTURE.md#keep-small-usage-summaries-after-closure).
This does not require retaining conversations or adding a deleted-provider registry now.

## Qualification

2026-11-08: the provider-management checkpoint passed **453/453 tests**. A later shared-request
and native-session checkpoint, including live-discovered compatibility fixes, passed locked
restore and a zero-warning .NET 10.0.403 Release build in an isolated source archive.
Independent acceptance reviews approved the changes.

Offline tests exercise the actual Duende, Microsoft JWT and official OpenAI SDK paths
against socket-free synthetic transports, plus real local Kestrel and SQLite workflows.
They cover signed sign-in, refresh/disconnect races, stale results, current-schema storage,
reopen, terminal/error streaming and shutdown ownership.

Separately authorized live checks completed fresh ChatGPT OAuth and then qualified the
owner-selected `gpt-6-luna` Responses path: catalog retrieval, streamed text, a harmless
function/result round trip, SQLite continuation without repeating the effect, and public
Stop through cancelled settlement. The live tool check exposed a required namespace
description missing from the request; the fix passed its regression and the real round trip.
Revocation was acknowledged, local credentials cleared and the temporary ChatGPT database
deleted afterward. No existing credentials or personal chats were used.

The existing local Ollama 0.40.13 `qwen3.5:9b` also passed streaming, tool/result,
SQLite continuation and Stop through compatible Chat Completions. Its `reasoning` alias
is now preserved under its native wire name alongside support for `reasoning_content`;
the final continuation retained three reasoning-bearing envelopes without repeating the
lookup effect. Temporary harness data was removed; the borrowed Ollama service was not
reconfigured or stopped.

See [provider qualification](provider-qualification.md#live-shared-request-qualification--2026-11-08)
for exact evidence and limits. This is not blanket model/reasoning, forced-refresh, billing,
UI or failure-mode qualification.
