# Local diagnostics

Verify the profile with `urd status --verbose`, then use [urd logs](server.md#log-windows)
for bounded counts and event names. For conversation and tool history use the
[Urd skill](../../source/backend/harness/context/skills/urd/SKILL.md). A tool failure in the
transcript is not necessarily a Urd fault.

## Shipped local diagnostics

The host writes structured JSON Lines to `errors.jsonl`, rotating one previous file to
`errors.previous.jsonl`. Each is capped at 1 MiB. Logging is best-effort: an unavailable log,
failed write or dropped queued event must not change a request, recovery, tool result or cleanup.
Do not interpret log counts as defect counts or missing events as success.

| Event | What it establishes (and what it does not) |
| --- | --- |
| `http-response-error` | A completed local or LAN HTTP response had status >= 400. Expected 4xx rejections are included; this is not a server-defect count. |
| `http-exception` | Middleware observed an exception and rethrew it. The record has surface, route template, status and exception type, not raw path/query, headers, body or exception message. |
| `provider-failure`, `provider-recovery`, `provider-warning` | Attempt outcomes and transport or stream metadata. A slow warning isn't a failure. Check the recovery stage: it can mean progress resumed or report the outcome of an HTTPS retry, including failure or cancellation. |
| `output-retraction`, `replacement-outcome` | A response-recovery decision and, when available, its replacement outcome. Correlate with `recoveryId`; an exchange returning is not proof its result was saved or tools dispatched. The replacement is tool-free; never infer tool replay. |
| `tool-rejected` | A main or child session rejected the shared `background` option because it was not boolean. `requestId` identifies the batch, not a particular call. Provider argument rejection is a separate reason on `provider-failure`. |
| `browser-software-rendering` | On shared browser launch Chromium reported software compositing or WebGL. The two flags identify the affected paths. This is not a launch failure or a continuous check. |
| `prompt-dispatch-uncertain` | A scheduled dispatch fault, with a redacted stage/disposition, exception type and short Urd method list. `fenceSession` and `faultRegisteredStart` describe distinct recovery actions; neither proves whether the input committed. |
| `session-metrics-read`, `transcript-sync-read`, `profile-secrets-prompt-queues` | An internal read/wakeup path failed; records contain an identifier where useful and exception type, not the private content. |

Provider stream activity contains sizes, counters, safe categories and SDK update type names, not
stream payloads or provider event names. For ChatGPT, `provider-warning` marks two minutes with
no model progress; bytes or heartbeat activity alone do not prove progress. A `stream-transport-timeout`
means no response bytes arrived during a pending HTTPS read for 45 seconds after streaming began.
`stream-idle-timeout` is the model-progress deadline. Match `usageId` to one `usage_requests.id`
for a provider attempt, not an entire session execution. See
[`ProviderDiagnostic.cs`](../../source/backend/harness/providers/ProviderDiagnostic.cs) and
[`ResponsesStreamActivity.cs`](../../source/backend/harness/providers/openai/ResponsesStreamActivity.cs).

The `ResponseDiagnostics` queue has 16 slots. It uses nonblocking enqueue for slow-stream
warnings/recoveries, output recovery, opaque/oversized output and provider argument-rejection
records, tool rejections and browser rendering fallbacks. A full or closed queue drops a
diagnostic without retry or direct fallback. Other provider/HTTP/dispatch events write directly
and can appear ahead of earlier queued records. Normal shutdown drains accepted diagnostics
before closing the log; a stuck write can delay shutdown.

Structured records are intentionally redacted: no chat, tool arguments/results, credentials,
URLs, headers or raw provider exception messages. This is not a guarantee about separate stderr
output. When a Windows launcher captures stderr, `server.log` appends independently and has no
`errors.jsonl` size/retention policy. Log files inherit platform filesystem permissions; no
additional ACL or umask hardening is established here. Treat records as local profile data, not
trusted input.

The implementation entry points are [`ServerErrorLog.cs`](../../source/hosting/server/ServerErrorLog.cs),
[`HttpErrorLogging.cs`](../../source/hosting/server/HttpErrorLogging.cs),
[`ResponseDiagnostics.cs`](../../source/hosting/server/ResponseDiagnostics.cs) and
[`ProfileLog.cs`](../../source/hosting/server/cli/ProfileLog.cs). Tests are in
[hosting](../../source/tests/Urd.Backend.Tests/hosting/) (`ServerErrorLogTests`,
`HttpErrorLoggingTests`, `LogCommandTests`) and [providers](../../source/tests/Urd.Backend.Tests/providers/).
When changing records, use sentinel secrets, a failing sink, bursts and rotation. Check
latency, redaction and that losing a record doesn't alter the operation's outcome.

## Still to decide

These are open gaps/proposals, not commitments or permission to broaden capture:

- `urd logs` returns counts and at most 50 event names/timestamps, not event details or recovery
  correlation IDs. A bounded, privacy-safe request/event reader remains unshipped; do not dump a
  whole log or use profile-wide SQL as a substitute.
- The shipped events are a pilot, not automatic recording of every internal fault or rejected
  tool contract. Review any additional cancellation, uncertain effect or fault at its decision
  point; ordinary tool failures and expected HTTP 4xx responses are not by themselves Urd faults.
- Wider logging policy, other output privacy/storage budgets and any shared rejection/exception
  refactor need separate review. Keep logs local, bounded and non-blocking where possible; never
  add transcript copies, raw values, telemetry or an incident lifecycle by inference.

### File tool aliases

An open [dispatch](../architecture/execution.md#tool-dispatch) acceptance case: missing or
duplicate matches from [FileEdits](../../source/backend/harness/tools/file-operations/FileEdits.cs)
can expose the generic parameter name. Test Claude `Edit` and Gemini `replace` for `old_string`,
and generic `edit` for `oldText`. Keep match locations, correction hints and the guarantee that
no write occurred. Read and write failures should name the invoked tool; Gemini read hints
should use `start_line`. Classify once, render with the invoked names and don't parse exception
text, rewrite literal user content or log a rejection twice.

### Failure attribution

Check `web_read`'s `failureSource` separately from [browser page status](../features/browser.md#snapshots-and-page-status).
A failed subresource doesn't establish that the main document failed. Verify both cases when
changing these results; they aren't reasons to log page contents.
