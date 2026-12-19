# Local server development

The local ASP.NET Core server composes Urd's Core, SQLite and provider manager; it is not a
second backend. Session routes cover creation, saved-ID listing, Send/receipt, addressed Stop,
slim snapshots, transcript watches, steering removal, manual Continue, not-sent inputs and
bounded content reads. Separate event routes provide server-sent updates for the browser workspace. Provider management and
its settings UI are integrated; production sessions borrow provider-managed clients. Startup
records interrupted work without replay. Prompts can queue during compaction, but there is no
general after-run queue.
Tool and background-completion rows expose compact labels and status, with model-facing
argument/result inspection loaded separately on demand.

## Run

Use the pinned SDK and locked restore described in [backend development](backend.md).
From `source/`, with `$dotnet` set to that SDK's executable:

```powershell
& $dotnet build Urd.slnx --no-restore --configuration Release --disable-build-servers -m:1 -p:UseSharedCompilation=false
$profile = Join-Path ([System.IO.Path]::GetTempPath()) ('urd-server-trial-' + [guid]::NewGuid().ToString('N'))
& $dotnet .\hosting\server\bin\Release\net10.0\Urd.Server.dll --data-root $profile --port 0
```

The example chooses a fresh temporary profile. The direct server requires both `--data-root`
and `--port`; either order is accepted. To reuse an owned test profile, supply its absolute path.
Do not use a live user profile for tests. The direct server does not accept `--isolated-profile`.

The `Start.exe` and `Start.sh` launchers instead default to the per-user OS profile and ignore
build-folder `data/`. For launcher-based tests, pass `--isolated-profile` for a fresh temporary
profile or `--data-root <absolute-path>` to choose or reuse one; these options cannot be combined.
Port `0` lets the OS select an available port; an explicit
port must be within `1..65535`. Unknown, duplicate or malformed options fail before opening data.
New chats on Windows and Ubuntu 24.04 x64 have file and shell tools. Windows uses Git for
Windows; Linux uses `/bin/bash`. The macOS trial does not enable these tools.

The interactive `browser` tool and `web_read` share a pinned Chromium install, not a user profile.
On Windows and Linux x64 the first browser call provisions it; later calls reuse the managed cache.
Linux needs the packaged Playwright Node driver's shared libraries (including `libatomic.so.1`),
Chromium's OS libraries, and a host that permits the Chromium sandbox for an ordinary user.
Starting the server or opening its UI does not launch Chromium or verify those prerequisites.
If Chromium reports `No usable sandbox!`, the download is not the failing step. On a stock
Ubuntu 24.04 guest, reproduce as an ordinary user and check the guest kernel log for an
AppArmor denial at launch time. [Ubuntu restricts unprivileged user namespaces](https://documentation.ubuntu.com/release-notes/24.04/#unprivileged-user-namespace-restrictions);
a container refusal alone does not establish that AppArmor blocked the desktop executable.
Keep the default policies and Chromium sandbox enabled during qualification.

For a new profile, the UI shows Urd setup before the workspace. Setup requires a
provider, assignments for all three model buckets (accept suggestions or configure them manually),
and an explicit default working directory. It saves the same default edited in Settings → General;
that preference applies only to new sessions and does not edit a current chat. Completed profiles
retain Settings for later provider, bucket or default-directory changes. Existing profiles whose
preference is unset keep the legacy fallback: new sessions use the process working drive's root
(for example `C:\`), not the launch folder or data root. Set the default in Settings → General, or
with `POST /api/preferences/working-directory` using
`{ "workingDirectory": "C:\\dev\\repos\\your-project", "expected": null }`. Copy `expected`
from `GET /api/preferences` → `savedWorkingDirectory` (null if unset). `workingDirectory` is the
effective path, including the root fallback. Posting a null `workingDirectory` resets the default.
The path must be an existing absolute directory. Working-directory preference changes apply only to new sessions.

`GET /api/preferences` also includes nullable `compactionTriggerTokenCount`.
`POST /api/preferences/compaction-trigger` accepts `{ "compactionTriggerTokenCount": 40000, "expected": null }`
or an explicit null for Automatic, and returns the full preferences snapshot. Missing values,
non-integers and counts outside 1–2,147,483,647 return 400 without saving. This preference applies
at the next compaction check in existing sessions. Automatic defaults to 150,000 tokens, including
for unknown model windows. Known windows cap the effective count to leave model headroom. Retained
history is capped at half the effective count and 20,000 tokens, excluding the summary.
See [history compaction](../architecture/context.md#history-compaction).

`GET /api/preferences` includes `maxSubagentDepth`, a nonnegative integer defaulting to 4.
A depth of 0 disables delegation. `POST /api/preferences/subagent-depth` takes
`{ "maxSubagentDepth": 2, "expected": 4 }`. Both sliders require the prior saved value as
`expected` and return 409 if it changed.

`GET /api/preferences` includes `ui: { alwaysAnimate, attentionSounds }`. A null field means no
explicit choice; the effective defaults are false for Always animate and true for sounds.
`POST /api/preferences/ui` atomically updates only the supplied boolean fields and returns the
full snapshot. At least one setting must be supplied.

`GET /api/preferences` includes `hiddenModels`, the profile's list of `{ connectionId, modelId }`
identities hidden from model pickers. `POST /api/preferences/hidden-models` takes
`{ models: [{ connectionId, modelId }], hidden: true | false }`, adds or removes those identities
without replacing other choices, and returns the updated preference snapshot. Hiding only changes
picker visibility; it does not change existing selections or provider availability.

Settings → Model buckets sets the models for each tier. Settings → General → Subagents sets
the subagent and compaction provider defaults for **new** chats. The browser edits one tier with
`POST /api/preferences/model-bucket/edit` using `{ "bucket": "small", "expected": [], "models": [{ "connectionId": "…", "modelId": "…" }] }`.
Under the preference write lock, the server compares `expected` with the saved list, including
order and reasoning effort. On 409 the browser reloads preferences without replaying the edit.
`POST /api/preferences/model-choice` takes `{purpose, expected, choice}`. Use the previous choice
for that purpose as `expected`. Stale directory, choice, bucket and source-rule edits return 409.
`POST /api/preferences/subagent-providers` replaces the default provider selection. The composer’s
Subagents control changes only its own chat using `GET` and `POST /api/sessions/{sessionId}/subagent-providers`.
The two write routes for provider selection accept `{ "connectionIds": null }` for all saved
connections, an explicit connection-ID list, or `{ "connectionIds": [] }` to disable delegation
and compaction.
Session routes return the chat's `connectionIds`; the defaults route returns the full preferences.

Before its first accepted message, a chat can override its own directory with
`POST /api/sessions/{sessionId}/working-directory` and `{ "workingDirectory": "C:\\path" }`.
The response contains the normalized `workingDirectory`; invalid paths return 400, missing
sessions 404, and locked/busy/fenced sessions 409. `canChangeWorkingDirectory` in the live
snapshot reports eligibility. Any accepted input locks the directory, even if provider setup
fails before transcript content appears; stored snapshots alone never grant this capability. The directory is not a sandbox: tools have the server
user's full access, without per-call approvals. Existing sessions with an empty frozen tool list
remain readable and tool-free. On Windows, optional `--git-bash` selects an absolute Git Bash
executable instead of locating Git for Windows automatically. Shells receive a startup snapshot of the server environment
and run non-login `bash -c`.

On Ubuntu each Bash call has its own supervisor. The call can finish while its background
children continue; closing the chat stops them. Stopping an unfinished call affects only that
call, including descendants that have changed process group or session. If the server dies,
its private pipe closes and the supervisor cleans up. This is not a sandbox: commands run as
the server user. Killing the supervisor itself can orphan descendants; if Urd cannot confirm
cleanup, it reports a failure rather than claiming those processes stopped.

The direct development command does not open a browser. The [portable Windows trial](../releases/guide.md) has a separate `Start.exe` launcher.
To include the browser in a development build, first run `npm run build` in `source/ui/`; the Server build
stages that bundle into `wwwroot`. Backend-only builds need no npm step.

After SQLite opens and Kestrel binds, stdout contains exactly one readiness record,
for example:

```json
{"event":"urd-ready","origin":"http://127.0.0.1:56123"}
```

Use the actual printed origin, not this example or a guessed port. Startup and framework
messages go to stderr (`server.log` when started through the Windows launcher). Invalid
arguments exit with code `2`; startup/run failures exit with code `1`.

The server writes HTTP, model streaming, tool option and scheduled prompt dispatch failures to
`errors.jsonl` in its data directory. It keeps one previous file, `errors.previous.jsonl`.
Each file is capped at 1 MiB. Provider entries distinguish HTTP from WebSocket, include
the request stage, and record an HTTP status only if one was received. If available, they include
safe exception categories such as DNS failure or connection reset. For ChatGPT over HTTPS,
`stream-transport-timeout` means no response bytes arrived during a pending read for 45 seconds
once streaming had started. Urd may retry that request once. `stream-idle-timeout` means
no model progress for ten minutes of provider reads, even if heartbeats arrived. Urd pauses
that request without an automatic retry.

After two minutes without ChatGPT model progress, a timer on a pending WebSocket read or
the next HTTPS body read emits `provider-warning` (`stream-slow`). This marks a slow attempt,
not a failed provider. The next model update emits
`provider-recovery` (`stream-progress-resumed`); this is not proof of completion. These
records and both stream timeouts carry `streamActivity`. Match `usageId` to `usage_requests.id`
for one attempt, not a whole execution. Timings are monotonic milliseconds: `headersMs` and
`firstUpdateMs` are offsets from the exchange start; `modelIdleMs` counts time spent waiting
for model progress, measured just before a recovery update resets the clock. Compare body
reads, bytes, SSE comment lines and `lastByteAgoMs` with SDK and model update counts and
last SDK type names. Bytes alone do not establish model progress. Check `sdkTerminal` for a
terminal update before a stalled drain. No stream payloads or provider-supplied event names are logged.

On Responses WebSockets, `webSocketReused` refers to the connection, not the request prefix.
`webSocketContinuation` indicates an attempted `previous_response_id` and `webSocketFrameBytes`
counts outgoing JSON bytes, not confirmed delivery. `bodyBytes` counts received message data,
not the SDK bridge's SSE framing or ping/pong traffic. `headersMs` marks the local bridge
returning its stream, not an HTTP response or provider acknowledgement. `skippedAfterSend`
means automatic recovery was withheld because the outcome was uncertain. For a safe HTTPS
retry, match `retryingOnHttps` to the outcome by `recoveryId`.

For oversized Responses output, `completedOutputLimit` describes the item that crossed
16 MiB. These are bytes of re-encoded output items, not network traffic. Only main
session exchanges can produce the following recovery events. Match them to the
`provider-failure` by `recoveryId`. A later attempt after compaction can reuse a request ID.

- `output-retraction` gives the decision. `noPendingTools` refers to the start of the read,
  not the eventual fate of background work. Only `retracted` permits a replacement.
- `replacement-outcome` describes that one exchange without tool offers. `completed`
  means the exchange returned. `save: accepted` means the session recorder accepted
  the result. It does not prove a new commit or tool dispatch. `uncertainAfterInterrupt`
  cannot distinguish a skipped write from a completed save.
  `repeatedRecoveryId` links a second size failure, not another replacement.

Responses can also report `argumentRejection` on the existing `provider-failure`.
`missingArguments` means the SDK supplied no arguments. It does not tell you why.
`invalidArgumentsJson` and `argumentsNotObject` identify checks on completed output.
Chat Completions does not set this field.

In main session execution, `tool-rejected` with `reason: backgroundOptionNotBoolean`
means a tool accepts the shared `background` option but its value was not a boolean.
The request ID identifies the batch, not a specific call. Other validation failures
and auxiliary tool runs do not produce this event.

Size, replacement, retraction, argument rejection and slow-stream warning/recovery records use
the queue. Timeout failures are still written directly.
A full or closed queue drops the new diagnostic. Missing records do not establish success or failure.
Other writes still share the same file and can appear ahead of earlier queued records.
Normal shutdown drains the queue before releasing the profile. A stuck write can delay shutdown.

`prompt-dispatch-uncertain` identifies a scheduled dispatch fault, not a rejected enqueue.
`fenceSession` means dispatch had no new start signal to fail and requested recovery.
`faultRegisteredStart` means it failed the newly registered start after releasing the
session lock. Neither tells you whether the input was committed. The record includes
the session ID, Core module build ID, stage, exception type and up to five Core method names.

The log does not contain request bodies, chat text, headers, URLs, or provider exception
messages. It cannot see requests that never reach Urd, including browser-side connection failures.
Ctrl+C requests graceful shutdown. The run returns successfully only after its HTTP
and Core shutdown operations both finish; it has no forced cleanup timeout.

On Windows, a ready server shows a notification-area icon (via
[H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon)); `--no-tray` disables it, and the
test launchers pass it. The tooltip shows the served address. Clicking the icon opens a menu:
**Open** launches the address in the default browser; **Stop Urd** requests the same graceful
shutdown as Ctrl+C. The icon is removed after shutdown finishes. Tray failures go to stderr
and never stop the server. On Windows 11 the icon is shown on the taskbar rather than in the
hidden-icons overflow, unless it has been hidden in Settings → Personalization → Taskbar.

## Local CLI

Use the installed `urd` command, or a CLI-capable `Urd.Server --cli` followed by a command.
CLI dispatch happens before server initialization; profile lookups use a local OS channel, not
HTTP or a second server.

- `test`, `build` and `package` use the nearest enclosing Urd checkout. `--source <directory>` selects
  an exact checkout root. Only use a trusted checkout: these commands run its scripts and
  return their exit code. Tests require Linux x64. Building creates a new immutable `builds/<id>`
  folder but does not activate it. `package` requires a clean local commit; see
  [targets and versions](../releases/guide.md#build-a-maintainer-release-set).
- Append `--data-root <absolute directory>` to select a profile. Without it the command uses the
  invoking profile in Urd Bash and the OS user's profile in other shells. The working
  directory never selects a profile.

Profile commands use local IPC and verify OS peer identity against the selected profile's
exclusive lock; a PID, HTTP response or matching port alone is not sufficient. Linux x64 has
runtime test coverage. Windows uses a same-user named pipe; macOS uses a local channel and
requires a confined open-file-description (OFD) lock. If the macOS filesystem cannot establish
that lock, the profile service may still start but profile CLI commands fail closed as
unverifiable. Missing proof means **unknown**, not stopped.
SQL and other profile reads require a live host; there is no offline fallback.

| Command | Result |
| --- | --- |
| `status` / `open` | Print the verified loopback origin. `open` also requests the default browser. |
| `status --verbose` | Target, server version, setup checks, credential storage, supervision and log availability. |
| `builds` | Current build, schema, trial and at most 100 catalogue entries. No raw build output. |
| `logs` | Counts and the latest 50 timestamped event names in a [time window](#log-windows). No details or `server.log`. |
| `sql --help` | Read-only SQLite examples for the running profile and its two optional caches. |
| `settings` / `settings --help` | Read preferences or discover edits to scalar settings, model choices and instruction sources. |
| `providers --help` | Manage provider connections, credentials, sign-in and model catalogs. |
| `mcp --help` | Connect, inspect and remove remote MCP servers. |
| `onboarding status` / `onboarding complete` | Inspect or complete the same setup checks as the UI. |

Run `urd` without arguments for an overview. `urd providers`, `urd mcp` and `urd onboarding`
list their subcommands. `urd settings` reads preferences; use `urd settings --help` for its commands.
Help works offline, including `urd providers add --help`. Profile configuration commands print JSON.
Failures go to stderr with exit 1 (failed or unverified) or 2 (usage). A lost reply does not imply
failure to save. Inspect the profile before retrying. If the CLI and running server disagree on
the protocol, use the CLI bundled with that server. There is no HTTP fallback.

### Log windows

```sh
urd logs --since 24h
urd logs --since 7d --summary
urd logs --since build
urd logs --since lifetime
urd logs --since 2026-12-20T06:00+13:00 --until 2026-12-20T08:00+13:00
```

`--since` is inclusive and `--until` is exclusive. Timestamps require `Z` or an explicit
UTC offset. With no bounds, `urd logs` reads all retained events up to now. A duration is a
positive whole number of seconds (`s`), minutes (`m`), hours (`h`), days (`d`) or weeks (`w`)
ending at `--until` (default: now). A day is 24 hours, not a calendar date.

`build` starts when the supervisor recorded the running build as ready, including a trial
before confirmation. It isn't the build's compilation time. `lifetime` starts when the current
server process launched, including startup. Use it when there is no supervisor.

`total` and `counts` cover all matching events in the two retained structured logs, not just
the newest 50 shown in `events`. `--summary` skips the list. `oldestAvailable` is the earliest
recognised timestamp before filtering. A window can reach further back than retained history.
`available: false` means neither file could be read. `incomplete` flags unreadable, oversized,
unknown or partial records; `omitted` also flags a shortened event list. Missing events do not
prove a request succeeded.

### Configure a profile

Start a [verified portable release](../releases/guide.md) with `./Start.sh --no-open` (leave
the terminal open) or `Start.exe --no-open`. If PATH has not updated, substitute the matching
`./app/Urd.Server --cli` or `.\app\Urd.Server.exe --cli` for `urd`. For an existing profile,
verify it with `urd status --verbose` first. Do not start another copy just because verification failed.

Example for an existing local Ollama installation with a tool-capable model:

```sh
urd status --verbose
urd settings set workingDirectory /absolute/project
urd providers list
urd providers add ollama                       # only if needed; copy the returned id
urd providers refresh <id>                     # starts or joins a fetch; copy operationId
urd providers refresh-status <operationId>     # wait for completed; stop on failure
urd providers models <id>                      # read cached models without fetching
urd providers suggestions <id>                 # inspect before accepting
urd settings sources                           # review instructions and skills
```

Pass the **reviewed** suggestions JSON unchanged to `urd providers confirm <id>` on stdin.
Alternatively, explicitly fill each of `small`, `medium` and `large` with an ordered list of
selectable provider/model pairs. One model can serve all three. For example, in Bash, replacing
the placeholders with the actual connection ID and model ID:

```sh
printf '%s' '{"expected":[],"models":[{"connectionId":"<id>","modelId":"<model>"}]}' | urd settings bucket small
```

This example requires an empty bucket. For a replacement, copy the exact ordered list from
`urd settings buckets` into `expected`. For `settings model-choice`, use `{expected, choice}`
with the previous value from `urd settings` → `modelChoices`. For `settings sources ignore`,
use `rules` from `urd settings sources` as `expected`; only the edited category is compared.

For `settings set`, pass the saved scalar with `--expected <value>`. Omitting it expects an
unset preference or the default depth (4), **not** an unconditional write. Use `savedWorkingDirectory`,
not the effective fallback. For example, `urd settings set workingDirectory default --expected /old/path`
clears that directory only if it is still saved. `default` also resets `compactionTriggerTokenCount`.
After a conflict read the current value and review the change; don't retry automatically.

Check `urd onboarding status` and run `urd onboarding complete`,
then `urd open`. Completion records setup, not successful inference. `urd providers test <id> <model>`
is an explicit live request that may incur charges.

For OAuth, `urd providers sign-in <id>` returns the private user handoff; use
`urd providers sign-in-status <attempt-id>` to check it. Refresh the catalog separately when
needed. `providers refresh` returns `{operationId, connectionId}` without waiting for discovery.
`providers refresh-status` reports `running`, `completed` or `failed` with a reason on failure.
It never starts work. Results expire after ten minutes, after 64 newer results, or on server
restart. An unknown ID is not proof of success; check `providers models` before requesting another refresh.

To edit a custom provider, send `{expected, settings}` to `providers configure <id>` on stdin:
`expected` is the full `connection` from `providers inspect`, and `settings` has the same fields
as `providers add-custom`. For a name-only change use `providers rename <id> <name> <expectedName>`.
For an API key, check `urd providers inspect <id>` and have the user supply the key
through a protected pipe from a trusted secret source to `urd providers set-key <id> <endpoint> <api>`.
Never put credentials in arguments, URLs, chat, ordinary JSON or shell history. Credential storage
must be available. `disconnect` clears local credentials and reports revocation separately;
`remove` deletes the local connection, not the remote grant. Binding changes can cancel active
requests and clear saved credentials and models.

`urd mcp connect <url>` starts a remote connection. Check `urd mcp status <attempt-id>`;
use `urd mcp handoff <attempt-id>` only when the user needs the authorization URL.
`urd mcp connect-secret --help` describes protected input for static credentials.
`urd mcp reconnect <server-id>` reuses the saved binding. Cached tools aren't necessarily
available to an active run. LAN hosting pauses MCP agent access.

### Read-only SQL

Start with `urd sql --tables` and `urd sql --schema execution_tools`. Use one query argument
or pipe one statement to `urd sql`. For example:

```sh
urd sql 'SELECT name, count(*) AS calls FROM execution_tools GROUP BY name ORDER BY calls DESC LIMIT 10'
```

The default database is `urd.sqlite`. Put `--cache` (rendered transcript packs) or
`--instructions` (indexed paths) before the query or discovery option to inspect one cache.
Missing caches are unavailable, not empty. Inspection never creates or rebuilds them.

**This is raw profile-wide access**, including other chats, tool output and credentials as
stored, potentially in plaintext. SQL never calls the vault or decrypts fields. Bash commands
and results can enter history and model context. Prefer `urd logs` for recent diagnostic events.
In Linux Urd Bash or Windows Git Bash, use single quotes or a quoted heredoc so SQLite receives
the literal `$session` parameter. It filters by the current primary or child session ID, not an
access boundary. macOS has no Bash tool/session binding for this parameter.
`urd sql --help` includes a current-history prompt query. Assistant text is chunked; closing a
primary deletes detailed history. This is not a transcript archive.

JSON contains `version` (SQLite `user_version`, or formatter version for `--cache`), `columns`
and `rows`. Row arrays follow column order even for duplicate names. Blobs use `{"base64":"…"}`.
Exit 0 means a complete result, including zero rows; 2 means usage error and 1 means failure.
The limits are 16 KiB per encoded request, 64 KiB per encoded response and 500 rows. Narrow
large queries with filters, `LIMIT` or `substr()`. No offline fallback or automatic startup.

The server admits one query per profile without queueing. A one-shot reader isolates SQLite's
48 MiB heap cap from chat storage. SQLite checks a 750 ms execution budget; the server stops
the reader on disconnect, shutdown or a 1.5 second deadline and waits for exit before replying
or draining the profile. These deadlines cannot bound a blocked filesystem operation.

### Command setup

A default-profile portable launch, or a default-profile source host launched with
`Host.sh --standalone` / `Host.ps1 --standalone`, registers `urd` for new terminals if it is
missing. The installed command is a stable entry point: after a supported launch reaches
readiness, it targets the serving build. Staging never changes the target; rollback restores the
confirmed build. Explicit `setup` repairs a missing target but does not retarget a valid command.
The CLI executable reports its own identity with offline `urd --version`; this does not query the
running profile.

Inside an Urd chat shell, Urd prepends its bundled `agent-bin` CLI to that shell's PATH when
no unrelated `urd` command takes precedence. This does not change the parent shell or install a
command for other applications. Permanent setup is skipped for an explicit `--data-root`,
`--isolated-profile`, managed-service launch or `URD_SKIP_CLI_SETUP=1`; that environment variable
also skips the chat-shell PATH change. Use `urd remove` to remove the installed PATH entry and
opt out of automatic registration. An existing unrelated `urd` is not replaced.

- Windows registers a per-user shim under `%LOCALAPPDATA%\Urd\bin` and adds that directory to
  the user PATH. Open a fresh terminal after first setup.
- Unix registers a per-user shim in `~/.local/bin`. If it is not already on PATH, setup edits a
  supported shell startup file: Bash, zsh or fish. macOS Bash uses a login file. Open a fresh
  shell after a PATH edit.

If `urd` itself is unavailable, run `./app/Urd.Server --cli setup` from a Unix package root or
`./builds/<id>/app/Urd.Server --cli setup` from its source checkout. On Windows, use
`.\app\Urd.Server.exe --cli setup` or `.\builds\<id>\app\Urd.Server.exe --cli setup` from the matching root.
`urd remove` removes the PATH entry and opts out of automatic registration. On Unix it deletes its shim and target;
on Windows the running `urd.exe` cannot be deleted, so removal leaves the owned dispatcher and
its SHA-256 ownership hash in place but deletes its target pointer. The dispatcher is inert until
a later explicit setup restores a target. Resolve user edits before retrying setup or removal.

### Host control

In host state, `currentBuildId` selects the build even before startup. `currentBuildReadyAtUtc`
records when the host saw that child's `urd-ready` event. It clears before the next ordinary
launch. A trial uses its own readiness time until Keep promotes it. Missing or null means
no evidence of readiness. A timestamp does **not** verify the files on disk, another launch
outside the host, or who controls a stopped profile.

Use `Start.exe` / `Start.sh` for a portable launch or `Host.sh --standalone` /
`Host.ps1 --standalone` for an interactive supervisor. From the source root,
run `urd build` once first. `Host.sh` is for Linux and macOS; `Host.ps1` is for Windows. Both
select the same `builds/<id>` layout and default to port `8765` and the per-user profile. Both
accept `--data-root`, `--port`, `--builds-root`, `--source-root`, `--state-file`, `--no-tray`,
`--startup-timeout-seconds` (45 seconds by default), `--trial-timeout-seconds` (180 seconds by
default) and `--git-bash`; paths must be absolute. See the
[release guide](../releases/guide.md#build-management-and-hot-swap) for the complete flow.

The CLI neither manages processes nor decides build trials. Use **Settings → Builds** under
a supervisor to try, keep or roll back a build. An unconfirmed trial rolls back; restoration
covers the database and browser-cookie snapshot, **not deleted chat images**. Recover an
interrupted trial with the original host and state file before starting directly. Don't
substitute a newer build or bypass a service manager. See `urd builds` for the current trial.

## HTTP and local access

- Public `GET /health` or `HEAD /health` returns **204**, without a body or private state.
  Health and API GET requests with a body are rejected with 400. Unknown paths receive
  404 after admission checks; unsupported methods receive 405.
- The local listener is explicitly IPv4 `127.0.0.1`. Default appsettings, environment and URL
  configuration providers are not loaded; they cannot add listeners or change the data root.
- Local requests require a loopback peer and Host `127.0.0.1` with the actual served port.
  Opt-in LAN hosting binds private IPv4 addresses separately. It accepts private IPv4 peers and
  matching bound hosts. LAN access is plain HTTP without sign-in; use only on a trusted network.
  Omitting the port is valid only for HTTP's default port 80. Forwarded headers are ignored.
- Origin may be absent. If supplied, it must exactly match the request's allowed origin;
  foreign, `null`, multiple and noncanonical origins receive 403. There are no CORS
  grants, credentials or cookies.
- Every `/api` request also requires exactly one `X-Urd-Client: browser`, including reads
  and unknown API paths. This non-secret marker blocks ordinary foreign browser requests,
  not native programs. API responses use `Cache-Control: no-store`, including rejections.
- Before readiness and once shutdown admission closes, the gate returns 503. These checks
  restrict ordinary foreign browser access, not trusted native/local programs.
- Built HTML/static assets pass the same gate, without the private API marker. HTML uses
  `no-store`; hashed `/assets` files are immutable. Missing assets and unknown API paths
  remain 404, not an HTML fallback.

`GET /api/hosting/lan` returns the current listener state (`enabled`, `origins`), the saved
choice (`remembered`), and a nullable `startupError`. `POST /api/hosting/lan` accepts
`{ "enabled": true }` or `{ "enabled": false }` and returns the same status. These routes are
available only on the loopback listener with the normal browser API marker and the local
origin. Settings → General and the tray share the same listener control. If automatic restore
fails, Urd remains local and reports the failure without clearing the saved choice.

## Profile setup HTTP contract

The browser checks setup before mounting the workspace for a new profile. `GET /api/setup` returns
`{required, providerConfigured, bucketsConfigured, workingDirectoryConfigured}`. The browser saves
provider, bucket and directory settings through their existing APIs, then posts `{}` to
`POST /api/setup/complete`; it returns the same status when complete and 400 while a requirement is
missing. Refresh reads persisted status and resumes at the first unmet step. Completion is a
profile-level marker: it does not remove Settings or make later configuration recovery require setup
again. Schema 36 profiles migrate already complete; see [backend development](backend.md)
for the schema 37 migration.

These routes use the existing loopback, Host/Origin and browser-marker API gate and no-store policy.
They add no authentication or provider sign-in behavior; setup status/completion themselves make no
provider calls.

## Session HTTP contract

| Method and path | Request / successful response |
| --- | --- |
| POST `/api/sessions` | Legacy visible empty chat: `{}` → 201 `{sessionId}`; Location names its snapshot |
| PUT `/api/sessions/{sessionId}/preparation` | `{workingDirectory, connectionIds}` → 200 `{sessionId, status}` for a new or exact prior preparation; 409 for conflicting reuse, 410 after closure |
| GET `/api/sessions/{sessionId}/preparation` | 200 `{sessionId, status}` for a live preparation, 404 if never prepared, 410 after closure |
| POST `/api/sessions/{sessionId}/close` | Empty JSON object `{}` → 204 after permanent closure; 404 if absent, 409 if work is active or cannot be confirmed stopped. Does not stop an active execution. |
| GET `/api/sessions?cursor=...` | Optional opaque string cursor → 200 `SessionIdPage` (`sessionIds`, `nextCursor`, optional first-page `latestLlmSelection`); includes snoozed chats |
| GET `/api/sessions/snoozed` | 200 `{now, sessions}` with server time and unexpired `{sessionId, until, title}` entries in deadline order |
| POST `/api/sessions/{sessionId}/snooze` | `{until}` snoozes an idle primary chat; `{expectedUntil}` restores the observed snooze early. 204 on success, 409 for busy or conflicting state. |
| PUT `/api/sessions/{sessionId}/user-images/{imageId}` | Raw PNG, JPEG, or WebP (up to 10 MiB) → 200 `{imageId,width,height}`. The same ID and bytes may be retried. |
| GET `/api/sessions/{sessionId}/user-images/{imageId}` | 200 stored raster bytes, or 404 if not found in that session |
| POST `/api/sessions/{sessionId}/message-submissions` | `UserMessageSubmission` → 200 `UserMessageReceipt`, Accepted **or** Refused |
| GET `/api/sessions/{sessionId}/message-submissions/{submissionId}` | 200 receipt or literal JSON `null`; 409 if an edit removed the input |
| GET `/api/sessions/{sessionId}/message-submissions/{submissionId}/presentation` | 200 `{markdown, images, truncated}` preview of an accepted input; 404 for a missing or refused submission |
| POST `/api/sessions/{sessionId}/prompt-queue` | `UserMessageSubmission` → 200 durable queue receipt; 409 if the ID was reused with different input |
| GET `/api/sessions/{sessionId}/prompt-queue` | 200 `{sessionId, entries, held}`; each entry has its original `submission` |
| GET `/api/sessions/{sessionId}/prompt-queue/{submissionId}` | 200 receipt with `queued`, `dispatched`, or `removed` status; 404 if unknown |
| DELETE `/api/sessions/{sessionId}/prompt-queue[/{submissionId}]` | 204; removes all or one unclaimed prompt, without changing already claimed requests |
| POST `/api/sessions/{sessionId}/message-edits` | `MessageEditSubmission` → 200 `MessageEditReceipt` after Stop/settlement and committed replacement |
| GET `/api/sessions/{sessionId}/message-edits/{operationId}` | 200 committed edit receipt or literal JSON `null` |
| POST `/api/sessions/{sessionId}/executions/{executionId}/stop` | `{expectedAction: "interrupt", expectedResumeOperationId?}` or legacy `{expectedAction: "endPaused", expectedInterruptId?}` → 200 `StopReceipt` for Requested or Settled; 404 NotFound; 409 Unavailable or Stale |
| POST `/api/sessions/{sessionId}/continuations` | `ContinuationSubmission` → 200 `{sessionId, operationId, executionId}`; 409 when stale or unavailable |
| GET `/api/sessions/{sessionId}/continuations/{operationId}` | 200 retained receipt or literal JSON `null` |
| POST `/api/sessions/{sessionId}/message-submissions/{operationId}/interrupt` | Empty JSON object `{}` → 200 `OperationInterruptReceipt` targeting the exact direct Send |
| POST `/api/sessions/{sessionId}/continuations/{operationId}/interrupt` | Empty JSON object `{}` → 200 `OperationInterruptReceipt` targeting the exact Continue or Resume |
| POST `/api/sessions/{sessionId}/prompt-queue/{operationId}/interrupt` | Empty JSON object `{}` → 200 `OperationInterruptReceipt`; holds an undispatched prompt's queue or interrupts its exact admitted generation |
| POST `/api/sessions/{sessionId}/prompt-queue/interrupts/{interruptId}/resume/{operationId}` | Empty JSON object `{}` → 200 `{operationId, interruptId, status: "released" \| "stale"}`; compare-clears the exact queue-only hold |
| GET `/api/sessions/{sessionId}/prompt-queue/resumptions/{operationId}` | 200 retained queue Resume receipt or literal JSON `null`; read-only, never replays release |
| POST `/api/sessions/{sessionId}/prompt-queue/resumptions/{operationId}/interrupt` | Empty JSON object `{}` → 200 `OperationInterruptReceipt` targeting the exact queue Resume |
| POST `/api/sessions/{sessionId}/executions/{executionId}/pending-inputs/{submissionId}/remove` | Empty JSON object `{}` → 200 boolean; false if already claimed, retired or unavailable |
| POST `/api/sessions/{sessionId}/compactions` | `ManualCompactionRequest` → 200 `CompactionReceipt`; 409 when admission is unavailable |
| GET `/api/sessions/{sessionId}/compactions/operations/{operationId}` | 200 receipt or literal JSON `null` |
| DELETE `/api/sessions/{sessionId}/compactions/operations/{operationId}` | Empty body or `{}` → 200 cancelled receipt; 409 when not queued or already started |
| GET `/api/sessions/{sessionId}/compactions/{compactionId}` | `expectedHistoryRevision` → 200 `CompactionSummary`, or 404 |
| GET `/api/sessions/{sessionId}/snapshot` | 200 slim `SessionSnapshot` |
| GET `/api/sessions/{sessionId}/agent-time` | 200 sampled `SessionWorkingTime` for all descendants of a primary session, or literal JSON `null` when there is no descendant time to report |
| GET `/api/sessions/{sessionId}/activity?executionId=...` | 200 bounded live `ActivityNode` for the requested primary execution, or literal JSON `null` when unavailable |
| POST `/api/sessions/{sessionId}/activity/cancel` | `{rootExecutionId,sessionId,executionId,requestId,callId}` → 200 `{requested:true}` on admission; 409 when the exact call is no longer cancellable in that primary execution tree |
| GET `/api/sessions/{sessionId}/user-questions` | 200 pending `ask_user` calls from this primary session |
| POST `/api/sessions/{sessionId}/user-questions/{questionId}/answer` | `{answer}` → 200 `{answer}`; 400 for invalid text, 409 if no longer pending |
| GET `/api/sessions/{sessionId}/markdown-images/{executionId}/{messageId}/{key}` | `historyRevision` and an image key from the assistant Markdown projection → 200 managed raster bytes, or 404 if unavailable |
| GET `/api/sessions/{sessionId}/prepass/{boundaryId}/{category}` | `historyRevision`, optional `candidateOffset` and `resultOffset` → 200 paged `PrepassDetails`, or 404 |
| GET `/api/sessions/{sessionId}/tool-calls/{requestId}/{callId}` | `expectedHistoryRevision`, `returned`, `full` → 200 `ToolCallTranscript`, or 404 |
| GET `/api/sessions/{sessionId}/not-sent?cursor=...` | Optional opaque cursor → 200 page of known-not-sent inputs |
| GET `/api/sessions/{sessionId}/content` | Segment-local cursor → 200 `MessageContentPage` |

### New chat preparation

The browser's local draft has no session until its first Send attempt. PUT chooses a nonempty
GUID that is both the preparation identity and the session ID. Both fields are required. An
explicit `workingDirectory` must be an existing fully qualified directory when first prepared;
`null` takes the host's validated default at that point. Runtimes without directory tools keep
legacy no-directory behavior. `connectionIds` is `null` for Automatic, `[]` to disable delegation
and compaction, or an explicit list of unique nonempty connection IDs.

Exact PUT retries compare the original normalized directory (including `null`) and ordered
connection list, without revalidating directory existence or applying current defaults. Reusing
an ID with different values or calling PUT on a legacy session ID returns 409. GET is read-only
and does not report legacy sessions. Both routes return `status: "prepared"` before first
acceptance and `status: "visible"` after it. A closed preparation returns 410 and retains only
its GUID, not settings, attachments, or receipts. There is no automatic expiration.

Use ordinary addressed routes for snapshot, provider scope, eligible directory edits, user images,
Send and receipts. Settings changes do not modify the original preparation request. At first
Accepted Send, the input admission transaction also makes the new chat discoverable and appends
it to the shared workspace layout; `session-created` and layout invalidation follow commit.
A refusal does not do this. The preparation status does not establish the outcome of an
individual submission; reconcile that with its exact receipt. Reload/reconnect can GET the
preparation; a 404 alone does not settle an in-flight PUT. Only an explicit retry repeats the
original PUT under the same ID. Never fall back to legacy create to retry an uncertain preparation.

### Session commands and reads

Direct Send (`message-submissions`) accepts empty or whitespace-only text even without
images. It can start a run. A new `prompt-queue` entry requires non-whitespace text or at
least one image; otherwise it returns 400 without a receipt. Both routes require a non-null
text string and allow image-only input with valid attachments and an image-capable model.
The browser requires text or images even on first Send. Retry with the original ID and exact
input, including whitespace.

Stop requires the action observed by the caller: `interrupt` for owned work, or the legacy
`endPaused` action for a drained saved run. The UI uses Interrupt/Resume only. Ending a cold,
explicitly interrupted run also requires `expectedInterruptId`; a delayed command cannot end a
later checkpoint of the same run. This terminal action preserves a queue-only hold, even if the
queue is empty. Quota/outage-only terminal stops do not require an interrupt checkpoint. A settled
terminal retry is a no-op. A stale action/state pairing returns 409 and does not perform the other action. Requested interrupt receipts include
an `interruptId`, persisted on the primary interrupted pause and exposed in its snapshot.
Stop acknowledgement means the interrupt intent was saved, not that cleanup has drained.

Operation-addressed Interrupt does not wait for the initiating Send or Resume response. Its
receipt is `{operationId, status: "prevented" | "requested" | "stale", executionId?, interruptId?}`.
`prevented` retains a pre-admission veto: a delayed direct Send is refused with `stopping`, and a
delayed Continue/Resume is rejected without starting work. `requested` acknowledges a committed
execution interrupt or queue-only hold, not completed cleanup. A queue-only receipt has an
`interruptId` but no execution ID; the current checkpoint is exposed as `promptQueueInterruptId`
in snapshots and `held` in the queue view. Queued inputs remain queued, including a delayed enqueue
that arrives after its Interrupt. `stale` cannot affect a newer execution or control generation.
Unavailable/storage failures are not reported as stale. Exact retries return retained decisions;
they never repeat provider or tool effects. Redispatch does not rewrite an input's original
execution-generation mapping. Inputs admitted before schema 72 have no safely inferable mapping;
operation Interrupt may therefore return stale for those inputs. Clients may refresh authoritative
state to expose a separately addressed action, but must not retarget the stale command.

Queue-only Resume has a client-generated operation ID and requires its exact hold ID. Reusing
that operation with a different hold conflicts. Interrupt can veto an unadmitted release, re-hold
its still-waiting queue, or interrupt the exact generation reached by its first eligible dispatch.
An empty release finishes immediately and cannot bind to a future unrelated Send. Snapshots expose
`promptQueueResumeOperationId` only while that exact release remains interruptible; it is omitted
once the release is empty, settled, superseded or revoked by restart. Clearing a queue does not clear
its hold; the user can Resume an empty held queue. Held checkpoints survive restart. Restart
re-holds surviving captured prompts even after a release partially dispatched, without allowing
that old release to target a later execution generation.

Continue requires `resumePaused`. When `true`, `expectedLastExecutionId` names the paused execution
and `expectedInterruptId` targets its explicit interrupt checkpoint. The receipt returns the same
execution ID. Resume can be accepted during cleanup without clearing the pause or starting an
overlapping driver. `pendingResumeOperationId` identifies the saved intent in snapshots, and
`activeResumeOperationId` identifies the resumed driver after handoff. Stop must send the matching
`expectedResumeOperationId` for either state; null only matches an initial, unresumed owner.
Superseding a pending Resume changes the interrupt checkpoint. Explicit-interrupt Resume requires
`expectedInterruptId` even after cleanup; ordinary Continue and provider-pause resumption omit it. When `resumePaused` is `false`, the target must be the latest
settled execution and the receipt returns the operation ID of the new run.

Message submissions and edits can include up to eight ordered `imageIds` from their session.
Omitting `imageIds` on an edit preserves the original attachments; `[]` removes them from the replacement.
User transcript entries expose the image IDs and dimensions without embedding image bytes.

[`SessionRoutes.cs`](../../source/hosting/server/SessionRoutes.cs) owns the route inventory;
[`SessionClient.ts`](../../source/ui/sessions/SessionClient.ts) supplies the browser query shapes.

Session snapshots include `canCompact` and `compactionUnavailableReason` as live admission
hints. An eligible active session can accept one queued manual compaction, exposed by
`queuedCompactionId`; `manualCompactionId` identifies a running manual compaction. The POST
rechecks admission in Core and returns 409 when unavailable. Exact retries return the queued or
retained receipt, while reusing an operation ID with different input conflicts. A queued receipt
has `queued: true` and its execution ID is the operation ID; it becomes a normal execution receipt
when started. The queue is in memory and is lost on shutdown, revision replacement, or terminal
Stop on a saved tree without a driver. Interrupt alone does not cancel a separately queued compaction. A Send accepted during manual
compaction returns the future conversation's execution ID. While compaction runs, the snapshot
reports that ID as `queuedInputExecutionId` alongside its `pendingInputs`. Address input removal
with that ID and Stop with the current `unsettledExecutionId`. The queue becomes active at
compaction settlement unless cancelled or fenced; recovery preserves receipts without replaying
queued prompts.

Activity reads describe only the current owned primary execution and its live delegated children. A node
includes its session and execution IDs, the current phase if known, and active calls. A call may carry its
owned child node. The tree is bounded; `additionalCount` indicates omitted work, not the total number of
omitted descendants. The activity response does not include raw tool arguments or output, and it never
reads saved history. The cancel route revalidates the entire ownership path to the call. Admission signals
that call only and does not imply settlement; cancellation of a delegation also stops the subtree it owns.
Calls that cannot safely be cancelled individually are read-only (`canCancel: false`).

While an owned execution is parked waiting for background tools, its snapshot can include
`backgroundTools`: up to 16 active call names (one per call) and `additionalCount` for those omitted.
It does not include arguments, output, or calls inside delegated sessions. A title-only wait is
reported separately as `auxiliaryWait` (phase label and start time) without counting it as working time.
Live subagent call lookups include `phaseLabel` when the owned child reports a phase.

Only primary sessions can call `ask_user`. Pass `question`, optional `context`, and `choices`
(up to six suggestions; an empty array allows a custom answer only). The tool returns exactly the submitted answer.
By default the caller waits; the harness option `background: true` lets it continue and receive
the answer later. Pending questions are live state, scoped to the primary session and announced
through watched-session changes.
Stopping the owning call removes the question; restarting the server does not restore it.

Tool inspection requires explicit `returned` and `full` booleans. Previews (`full=false`) cap
each field at 65,536 characters and report truncation; Copy requests full text. `inputTokens`/`outputTokens` estimate each full field
with o200k, scaled from its first 65,536 characters. Image references render without reading image bytes.

GET `/api/files/directories` lists immediate subfolders for an optional absolute `path`;
omitting it lists Windows drives (or the filesystem root elsewhere). An optional `filter`
matches folder names case-insensitively. The response is `{path, parentPath, directories,
truncated}`, with `{name, path}` directory entries, deterministic ordering and a 200-entry
limit. Filtering narrows truncated listings. Invalid queries return 400, missing folders 404,
inaccessible folders 403, and filesystem read failures 503. These bounded, cancellable reads
use the normal browser API gates; they neither reveal files nor change preferences.

POST `/api/files/reveal` accepts `{path}` with an existing absolute path and returns 204
on Windows. It starts Explorer directly without a shell; missing paths return 404.

### Workspace tabs

`GET /api/workspace/tabs` returns `{revision, tabs, pinnedCount}`. `tabs` contains every visible
primary session ID, including snoozed and legacy empty sessions, with the pinned group first.
Unaccepted preparations are absent. Unarranged and new sessions append in creation order;
a preparation enters that order when its first Send is accepted. `POST /api/workspace/tabs` accepts `{revision, sessionId, pinned}` to set a
pin, or `{revision, sessionId, beforeId}` to move within the current group (`null` means the end).
The server returns the current snapshot on success, or 409 with that snapshot if the revision is
stale or a referenced tab no longer exists. Invalid bodies return 400. The revision advances only
when an arrangement changes, not when sessions are created or closed. The layout is stored in the
host profile; the API does not carry active selection, drafts or reading position.

### Browser event stream

`GET /api/events` opens a transient server-sent event stream. Its `connected` event provides
stream and process-boot IDs and advertises `rowSplices` and `providerHealthHints`. Treat absent
capabilities as unsupported on that stream.

For event streams the host prefers gzip when the client gives gzip and Brotli equal weight:
frequent flushes compress much better with gzip. Ordinary responses keep the framework preference
for Brotli.

Register a page's open and watched session IDs with
`POST /api/events/{streamId}` using `{open, watched}`. For each registration the server
subscribes before returning success and sends an initial `status` for every registered open
session, including its published `title` (or null) and `hasPendingUserQuestion`. An unknown ID
gets `unavailable` without blocking other registrations. A watched session that exists also gets
an initial `change` hint for consumers of the bounded read APIs. The browser transcript
registers open tabs for status, and uses a separate transcript watch on the same stream for ordered
transcript data. Later `status` events update tabs when execution status, the published title, or the presence of
pending user questions changes, even for unwatched tabs. Question text is not included.

Watched sessions also support standalone `tool-draft` events for clients without transcript
watches. Each carries `session`, `boot`, `version`, `executionId`, `requestId`, `callId`,
`entryId`, `name`, `order`, `state`, `argumentBytes`, `head`, `tail` and an optional nullable
`field`. Track each call by execution, request and call ID. `drafting` and `drafted` are live;
`promoted` and `discarded` remove the draft. The current browser uses transcript frame
`drafts` instead, not both streams. Drafts belong to the frame's session. An omitted or null
list leaves drafts unchanged; an empty list clears them after frame assembly.

The optional `metrics` registration set is a subset of `open` and cannot overlap `watched`.
It identifies background tabs eligible for the Working sessions menu. A candidate receives
`session-metrics` only while running, waiting, or compacting without a pending user question.
The push carries `session`, `boot`, a compact `metrics` projection (working-time anchor, admission
fence, context count/source and window), `usage` (totals and completeness), and independent
`snapshotFailed` / `usageFailed` flags. A failed source retains its last value if one was read;
the next invalidation or a new subscriber retries it. Neither transcript state nor usage detail
is included. Pure text appends do not invalidate these metrics.

One host reader shares results across pages. Status is queued first from tab metadata alone.
Each registration batches its newly qualifying interests after queuing initial statuses. They start
without a coalescing delay and share bounded storage reads for timing/context and lifetime usage.
Neither the status stream nor the registration response waits for metrics. A source that fails the
batch reports only its own failure without issuing individual initial reads. Later snapshot hints
and committed usage changes coalesce, including a trailing read for invalidations that race any
read. Later usage reads use the unbounded session summary (`detail: false`), preserving its
attribution, estimate and completeness semantics. Each page queues only the latest metrics update
per session and drops pending metrics when a tab stops qualifying. The host drops queued work and
cached values when the last interested page unsubscribes.

Each watched `change` carries cumulative `structureVersion`, `snapshotVersion`, `questionsVersion`, and
`transcriptRemovalVersion` watermarks, so coalescing cannot hide a change to the
transcript, snapshot or question list, or a removal of transcript rows. `snapshotVersion`
advances for every structural change and for snapshot-only changes such as working-time phase
transitions, but not for a pure tail append. These watermarks are scoped to the server boot and
replayed on registration. The removal watermark
advances only when provisional transcript entries are actually removed, not for appends or
weight changes. Question
reads do not depend on the status boolean: adding or removing a question advances its watermark
even if other questions remain pending. Registration replay forces a fresh read of both.

A nonempty append to the open text tail can include a `tailExtent` with exact entry
identity, history revision, exclusive segment index and absolute row weight. This is a hint
for watched consumers, not a transcript payload. The browser transcript watch reconciles transcript
changes with ordered snapshots and splices instead.

`session-created` hints are emitted at legacy creation or at a prepared chat's first Accepted
Send, never for preparation alone. The host-wide `sessions-changed` event is a coalesced
`{}` invalidation after a primary chat becomes visible or closes. It reaches every page,
including those not registered for that chat. Clients reconcile membership from a complete
saved-ID read. The separate host-wide `workspace-tabs-changed` event also carries `{}` and
invalidates shared order and pins after a committed arrangement, discovery addition or closure.
A host-wide `workspace-tab-returned` event carries `{sessionId, revision}` when a completed
chat moves to the end of the regular tab order. It precedes that chat's idle status so the tab
can return in the right place immediately. Clients reread the layout if a revision is missing.
Tab arrangement does not invalidate membership. Host-wide `attention` events carry only
`{kind: "question"}` when a primary question becomes pending or `{kind: "completion"}` when
a primary conversation run completes successfully without more work starting immediately.
They are live-only, not replayed on registration or reconnect, and pending events of the same kind
may coalesce. A hidden page drops its session subscriptions but keeps the host-wide stream for
chimes until the browser freezes or closes it. The client allows 15 seconds for the initial
`connected` event, including HTTP headers. Heartbeats keep the established stream active; an
unacknowledged registration independently times out and reconnects with the latest open/watched
set. Events are not durable history. Legacy change notices do not carry message payloads. On
reconnect, the browser rereads saved IDs and shared layout. The existing local API marker and
gates apply.

A host-wide `provider-health` hint with empty data wakes health reads when a provider goes down
or starts queueing requests, and when a slow-stream warning starts, changes its projected
pause time or clears. Hints can coalesce and are not replayed. Read `/api/providers/health`
when connecting or returning to the page, and continue refreshing while down or queueing.
Each provider's `slowStreams` lists the owning primary chat `id`, distinct `agentCount` and
earliest projected `pauseAt`. Slow streams are not queued requests and do not by themselves
warrant polling.
Without `providerHealthHints`, keep polling even when healthy.

#### Transcript watch

`POST /api/events/{streamId}/transcript` sets or clears the page's single transcript watch.
Use `version: 4` and an increasing `command`. If advertised, set `rowSplices: true` on a watch to accept
`window.rowRange` in deltas. Like `replaceRange` for blocks, it gives `start` and `deleteCount`
against the previous sequence's rows. Insert the multipart batch's concatenated `window.rows`
there. Without `rowRange`, `window.rows` replaces the whole list. Snapshots always supply all rows.

A watch names a registered primary session or supplies its registered primary `root` when
watching an owned child. This includes retained
children after their run has ended. It supplies a target (tail, source anchor, indexed fraction
or adjacent cursor), optional viewport and fold information, and bounded reuse hints. The
server checks current ownership and registration before reading or publishing. The stream
carries bounded snapshot/splice frames and recovery hints; see
[transcript architecture](../architecture/transcript.md).

The browser uses this watch unconditionally. The old Markdown lease, history, position summary
and position-navigation routes are removed. Reload old tabs after upgrading; there is no query
switch or legacy-route fallback.

Current vocabulary: there are no legacy route/member aliases.
A submission body is `{submissionId, expectedHistoryRevision, text, llmSelection}`.
A receipt is `{sessionId, submission, acceptance, refusalReason, executionId}`, retaining
that entire original submission, including its complete selected connection binding.
`acceptance` is `accepted` or `refused`; accepted receipts have an execution ID, refused
receipts have a refusal reason and null execution ID. Stop receipts and
`SessionExecutionResult` use `executionId`; snapshots use `unsettledExecutionId` and
`MessageRef` (including nested content cursors) uses `executionId`.
The vocabulary cleanup preserved saved IDs, revisions, SQL identifiers and decisions.
The current schema stores frozen selection, transcript metadata, request usage, known
send-attempt provenance and not-sent tracking. See [backend development](backend.md)
for the current schema and the schema 36 upgrade baseline.
Session routes retain
their local admission gates, status mapping, no-store and read-cancellation rules. Historical
wire checks covered the renamed receipt, Stop, snapshot and cursor fields and rejected legacy
routes and required field names.

### Steering removal and Continue

Pending previews include `canRemove`; removal addresses the exact execution and submission.
It never stops the run, changes the accepted receipt or creates a not-sent warning. A false
reply means removal did not win; reread the snapshot instead of assuming it was removed.

`ContinuationSubmission` is `{operationId, expectedHistoryRevision, expectedLastExecutionId,
llmSelection, resumePaused, expectedInterruptId?}`. Admission atomically checks the target and eligibility reported by `canContinue`.
For a settled tail, the accepted execution ID equals the operation ID. For a paused tree,
use `unsettledExecutionId` as `expectedLastExecutionId`; the receipt returns that existing run, which
keeps its saved model selection. A newly accepted prompt can resume a provider pause, but never
an explicit user interrupt.
A paused primary snapshot includes `pauses` with `reason` (`outage`, `quota` or `interrupted`) and
`agentCount`. Provider pauses include `providerId` and `providerName` and do not stop healthy work.
For `outage`, optional `streamTimeout` distinguishes `model` from `transport` timeouts. Ordinary
outages and old checkpoints have neither subtype. `interrupted` covers the whole tree and has no provider identity. The `status` SSE event carries
these same notices. Exact original retries return
the retained receipt, including after history edits or restart, without starting again; changed
reuse conflicts. A null lookup alone does not establish rejection. Continue adds no user row or
hidden user prompt. Failed/cancelled/dangling assistant-tail omission affects model context only,
not transcript history or prior tool effects. There is no general after-run dispatch.

### Earlier-message editing

`MessageEditSubmission` is `{operationId, message, text, llmSelection}`; `message` is the
exact user `MessageRef`, including its history revision. Core validates it before stopping
anything, fences competing admission, joins the current execution, and atomically replaces
the target and later history with a new accepted input. The receipt is
`{sessionId, operationId, historyRevision, executionId}`. It establishes replacement, not
successful completion of the new response. The selected model/reasoning settings are frozen
at Save, not inherited from the edited message.

The same operation and payload return the same receipt without starting another execution;
a changed payload under that ID conflicts. Receipt lookup may return null while Stop is
still settling, so null never proves rejection. Disconnect does not cancel admitted editing.
Before replacement commits, a restart leaves the old conversation (and interrupted work)
intact. After commit, normal execution recovery applies; it never repeats the edit or tools.
Shutdown fences and joins editing too, without admitting a replacement after shutdown begins.

Kept messages retain their IDs under a new history revision. Removed text, response/tool
bodies, native provider context and obsolete summaries are erased from the logical store;
compact command identities/hashes and usage remain. Removed Send receipts return 409 rather
than exposing deleted text or allowing an old Send to recreate it. History replacement does
not undo external tool effects. There is no branch archive or undo.

See [backend development](backend.md) for the current schema and schema 36
upgrade baseline. Never reset or automatically activate a build against an active profile
as part of verification.

### Frozen LLM selection

New Sends require `llmSelection`; [`LlmSelection.ts`](../../source/ui/providers/LlmSelection.ts)
owns its browser shape and [`LlmSelection.cs`](../../source/backend/harness/providers/LlmSelection.cs)
owns validation. It includes connection, model ID, reasoning effort, family, image support
and a nullable context window. `connection` is the full saved secret-free `ProviderConnection`,
including route, API, endpoint and authentication kind, not credentials. A stale/removed binding is not replaced
by a lookup or fallback. The provider factory runs lazily outside admission/storage
locks; inability to create/use the selected client settles the execution as Failed,
not as a fabricated refused admission.

Null effort requests the provider default. Explicit standard values are `none`,
`low`, `medium`, `high`, `extraHigh`; validation is not a claim that a particular
model supports every effort. The execution freezes the choice through every tool
and steering continuation. Busy steering may tolerate a connection display-name
change, but any operational choice change durably refuses `selectionLocked`.
Idle switching preserves visible history; native-context compatibility remains the
provider layer's responsibility.

Snapshots include `latestLlmSelection`, taken from the initiating submission of the
current or most recently settled execution, independent of the transcript page. During manual
compaction, the first queued Send freezes the next run’s selection, reported separately as
`queuedInputLlmSelection`. Subsequent queued Sends must match it. Receipt selection JSON is
required; an empty session still reports null.
Exact retries resolve the original decision without replaying work. A reused ID with
changed text, revision **or any original selection member** remains a 409 conflict.

Listing calls `SessionManager.ListPrimaryIdsAsync` and returns at most 60 IDs in newest-created
order, without handles, summaries, titles, history loading or execution. Legacy empty and retained
unsettled chats are included; unaccepted preparations are excluded. Omit `cursor` for the newest page; copy `nextCursor` unchanged
until null. It is an opaque positive Int64 ordinal encoded as an invariant decimal string,
not a JSON number. Supplied empty, malformed, nonpositive or overflowing cursors return 400;
a valid cursor with no remaining entries returns 200 with an empty page, not 404.
Boundary deletion does not invalidate continuation; new creations require refreshing page one.
Pages are per-query committed views, not a frozen multi-page snapshot. The existing local
loopback/Host/Origin/client-marker/no-store gate and no-body GET rule apply; shutdown/storage
failures remain 503. Core's schema-5 ordering metadata and atomic create are described in
[backend development](../architecture/sessions.md#ownership-and-retention).
Legacy rows use a fixed descending binary-ID fallback, not recovered creation chronology.
The first page includes `latestLlmSelection` if there is a saved human-initiated primary run or
explicit Continue. It is ordered by run creation, not session creation, and omits compaction and
agent-initiated runs. This reads existing run data; it adds no mutable preference or recovery.
The browser uses the transcript watch for transcript metadata.

POST and preparation PUT require JSON. Encoded bodies are limited to 128 KiB, including chunked requests;
Core no longer applies the old separate 16 KiB submission-text cap. Missing required submission members,
null text, empty/malformed GUIDs and invalid cursors are rejected before admission.
JSON uses camelCase properties and enum names, string GUIDs and integer revisions.

The submission presentation is a temporary preview, not a receipt or a replacement for the
committed transcript. It contains transcript Markdown blocks and image references. If the text
exceeds 64 KiB of UTF-8, the encoded blocks exceed 256 KiB or formatting hits a limit, the
preview returns `truncated: true` with empty `markdown` and retains the images.

Not-sent GET accepts an optional opaque positive-ordinal cursor and returns bounded previews.
The workspace does not offer a resend action for these inputs.
Content GET requires `executionId`, `messageId`, `role` (`user` or `assistant`),
`historyRevision`, `segmentIndex` and `utf8Offset`. Offsets are bytes, not string indices.
Snapshots contain slim current facts; transcript metadata uses the watch and content uses bounded reads.
Closed, final-output and settlement facts remain distinct; see [Core](backend.md).

In another terminal, set `$origin` to the actual readiness origin and choose
`$connectionId` and `$modelId` from your configured provider/catalog. This sends a
real request and may incur provider usage; use the isolated browser fixture for
offline checks instead.

```powershell
$headers = @{ 'X-Urd-Client' = 'browser' }
$chat = Invoke-RestMethod "$origin/api/sessions" -Method Post -Headers $headers -ContentType 'application/json' -Body '{}'
$view = Invoke-RestMethod "$origin/api/sessions/$($chat.sessionId)/snapshot" -Headers $headers
$connection = Invoke-RestMethod "$origin/api/providers/$connectionId" -Headers $headers
$selection = @{ connection = $connection; modelId = $modelId; reasoningEffort = $null; family = 'other'; supportsImages = $false }
$submission = @{ submissionId = [guid]::NewGuid().ToString(); expectedHistoryRevision = $view.historyRevision; text = 'Hello'; llmSelection = $selection } | ConvertTo-Json -Depth 8
$receipt = Invoke-RestMethod "$origin/api/sessions/$($chat.sessionId)/message-submissions" -Method Post -Headers $headers -ContentType 'application/json' -Body $submission
$receipt # A durable admission decision, not a completed answer.
```

Status events update tab status. The [transcript watch](#transcript-watch) supplies the active
chat. Bounded reads remain available through `/content` for text.
The chat prompt queue persists input separately from execution admission and is shared by all
windows. A receipt is not a provider delivery receipt. The queue preserves arrival order and
waits for execution capacity; a live run still accepts up to eight nonterminal input deliveries.
Tool results precede steering at the next safe request boundary. Manual compaction delays dispatch
and an explicit Interrupt holds it until Resume. On failed settlement, provably unclaimed queued
steering survives for a later run; claimed inputs are not automatically resent. The active chat
uses `promptQueueVersion` in session snapshots to invalidate the queue read when entries or the
held state may have changed. It is a session-lifetime hint, not an operation receipt; a new
event connection reads the queue again. The direct `message-submissions` route keeps its existing
admission receipts for clients using immediate admission.
History entries include tool names and execution status. Inspect arguments/results on demand
at `/api/sessions/{sessionId}/tool-calls/{requestId}/{callId}` with explicit `returned` and
`full` flags. For a started background subagent, `returned=false` reads the start acknowledgement.
`returned=true` reads the report as soon as it is saved, even while the parent is streaming.
Inspection neither publishes the completion nor delivers it to the parent model.
With `full=false`, reads retain at most 65,536 UTF-16 code units per field
without splitting a surrogate pair. They stop once truncation is known, without measuring the
remaining text or parsing inspection-only details. `truncated` means either field has more text.
The nullable `inputTokens` and `outputTokens` estimate complete fields only; a truncated or
unavailable field returns `null`. `full=true` returns the complete model-facing text and its
estimates. `projectionFinal` means the model-facing image projection is fixed for this history
revision. Copy can reuse a complete preview only when that flag is true and the tool payload
has finished.

Stop addresses the observed execution ID, never a replacement: `Requested` acknowledges committed
intent, not finished cleanup. Interrupt saves the checkpoint and preserves pending steering.
Only the legacy explicit `endPaused` action terminates a saved paused tree; an Interrupt request
does not silently become terminal after cleanup. `Settled` includes the saved terminal outcome.
A repeated Interrupt acknowledges the same intent; a checkpoint-fenced re-interrupt can cancel
a pending Resume. Missing/wrong-session executions return
404; an unresolved unowned execution returns 409 with an `Unavailable` receipt, without mutation or
fake settlement. Poll snapshots for stopping, pause notices and saved settlement. Core signals
local cancellation even if the Stop write fails, fences admission and returns 503 rather than a
false durable acknowledgement. The driver, not the HTTP request, joins callbacks and LLM/tool
cleanup. An interruption does not save late results over its checkpoint; started calls without a
committed result are marked uncertain. Callback faults leave fenced/unsettled work.

Snapshot `requiresRecovery` distinguishes a session fault from a temporary admission fence.
It does not mean cleanup has finished or that the last execution is safe to replay. If a final
save fails after verified cleanup, `canCloseAfterFailure` and tab status `faulted-can-close`
allow explicit permanent closure. Only the specific drained run can be deleted without a saved
outcome; an unowned run or interrupted cleanup is not eligible.

Errors: 400 malformed input/cursor, 413 oversized body/text, 415 non-JSON POST or unsupported charset,
404 missing session/message/execution, 409 conflicting submission identity, stale content revision or unavailable Stop,
503 shutdown admission/storage failure. Submission conflicts are classified by Core's
`UserMessageConflictException`, not exception text or every `InvalidOperationException`.
For direct Send and enqueue, 400 means malformed input or a known validation failure.
Unexpected argument or JSON errors from Core return 500: the submission may have committed.
None of these errors—or an absent receipt—proves an earlier Send was durably refused.
Only a receipt matching the session and entire original submission resolves unknown admission.
An explicit retry repeats the exact ID/text/revision/selection; no server mutation retries occur.
Lost legacy creation acknowledgement remains unknown. Listing can rediscover visible IDs, but cannot
associate any returned ID with that unacknowledged legacy create or justify automatic retry.
Do not automatically create another chat to hide that uncertainty.

## Data and lifetime

`Program.RunServerAsync(ServerOptions, Action<Uri>, CancellationToken)` owns one run.
`ServerOptions` validates paths/ports without I/O. The run creates the explicit directory,
opens `urd.lock` with exclusive sharing, then opens `urd.sqlite` and composes one store,
session manager and provider manager. Production sessions bind the frozen selection through
`ProviderManager.GetModel`. Execution-specific [transport](../architecture/provider-resilience.md#connection-and-request-lifetimes)
ends with the run. The manager owns the shared clients.
Constructors and health/read requests do not start LLM work. An internal overload
accepts an owned client factory only for controlled composition tests; it is not a
CLI fake-provider mode. Those clients are disposed only after successful drain.

Request cancellation applies to bounded session/provider reads, plus event-stream lifetime and
event registration. It does not cancel accepted LLM work. A read's `RequestAborted` owns only
that read; cancellation may abandon its guard wait or precede the synchronous SQLite read, not
interrupt a query already in progress. Create/Send return after admission and Stop after intent
acknowledgement, without waiting for settlement. Stop body
validation may use request cancellation, but no `RequestAborted` token enters Core Stop; closing
a connection does not own cancellation of the session.

A second Urd host for that directory fails before opening SQLite. The lock file is retained;
its open handle, not its contents or a PID, conveys ownership. Separate data roots can run
concurrently. This cooperative lease does not prevent another native program from directly
opening SQLite. Never delete a live data directory or its lock file to bypass ownership.

On stop, admission closes first. Core session shutdown and HTTP stop/drain are initiated
and both are awaited without the caller's cancellation token or the host's default timeout.
Only a successful drain permits application/store/client disposal and lease release.
Startup or readiness-callback failures also enter cleanup. A drain failure is reported and
the CLI exits unsuccessfully without explicitly disposing resources beneath uncertain work.
The stop token requests shutdown; it is not a deadline or permission to abandon cleanup.

Normal reopen preserves saved history and does not replay work. Opening a store alone does
**not** recover orphan executions. Host startup explicitly recovers them under the directory
lease before creating sessions: retain saved pauses, fail other unfinished runs, distinguish
unstarted calls from uncertain effects, and preserve committed results. Missing results are never
repaired by rerunning tools. Accepted but still-pending Resume intents are revoked while their
receipts remain readable. If Resume already cleared the pause before an abrupt crash, ordinary
unfinished-run recovery applies; only provably unclaimed queued prompts can return to dispatch.
Normal shutdown checkpoints active trees so they stay paused.
The addressed Stop command interrupts the owned tree, including provider-paused descendants,
and preserves its unclaimed prompt queue. Separate independent worker chats continue. Once
the checkpoint is saved, Resume can be requested immediately and resumes that execution only after
safe cleanup. The legacy terminal End API cancels it and releases queued prompts into fresh work;
the UI does not expose this separate action. See [session design](../architecture/sessions.md#stop-recovery-and-shutdown).
Stop cannot undo effects or forcibly kill arbitrary in-process functions. Processes retained by
completed shell calls survive Stop until chat/backend shutdown.

## Verification and review

See [testing](testing.md) for coverage and deliberate reductions. Route checks use real Kestrel/SQLite, but do not qualify live providers, arbitrary tools, subprocess termination or subagent cancellation. Review `source/hosting/server/Program.cs`, `ServerOptions.cs`, `LocalBrowserGate.cs`, `SessionRoutes.cs`, `EventRoutes.cs` and `ProviderRoutes.cs`; hosting tests are under `source/tests/Urd.Backend.Tests/hosting/`.
