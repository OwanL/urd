# Error handling and diagnostics — working plan

Design discussion, 2026-12-12. Decisions below guide the work; proposals are not implementation commitments.

## Decisions

- Diagnose Urd, not the agent's judgement. The session is the evidence for agent behaviour and guidance reviews while it is available. Do not build a second transcript to keep that evidence after a session closes.
- Record unexpected faults, broken contracts at Urd's boundaries, and the decisions and outcomes of recovery. A failed tool result alone is **not** a logging policy.
- Keep recording simple. Write individual events with existing safe identifiers where available. No outage tracking, cross-agent grouping or new incident lifecycle. Filter and count when reading. Avoid logging routine polls in the first place.
- Return expected rejections as structured results (e.g. `return InvalidArgument(Offset, BelowMinimum);`). Throw for unexpected faults or when an operation must abort, such as a corrupt provider stream. Do not use exceptions for ordinary input validation. Apply the convention at relevant boundaries rather than rewriting every tool up front.
- Keep logs local, rolling and bounded. Keep routine successful operations and stream chunks out of the default log. Logging must not change the outcome of the operation. Bound what an investigating agent reads separately from what Urd retains.
- Record sizes, safe categories and item metadata, never private response content, chat, tool arguments or results, credentials or raw exception messages. Malformed input is not an exception to this rule.
- Unexpected internal faults include build identity, stage, exception type and a short Urd-only stack by default: up to five method names nearest the throw site from Urd assemblies, where available. No source paths, raw stacks, argument values or third-party frames. Do not capture stacks for expected rejections. Prefer useful original names for async methods; missing frames are acceptable.
- Follow the [session failure ownership decision](../architecture/sessions.md#failure-handling) when dividing responsibilities between `SessionLoop`, `SessionExecution` and the individual session types.
- Combine named, structured diagnostics with automatic recording through shared operation behaviour. An implementation describes a rejection or fault once. The shared path supplies identity and records it without a logging call in every tool or provider. This does not require every operation to inherit from a logging base class.
- Make the flow readable in one place, give each decision a clear owner, and make common safeguards automatic for new operations. Refactoring for all three is in scope. Prefer names that explain the domain over generic layers that just forward calls.
- Teach agents how to inspect logs in the existing `customize-urd` skill. Prefer a simple existing command if adequate; use a small tested script if the alternative is maintaining a program in prose. No decision yet on the reader implementation.

## Which events matter?

| Situation | Default treatment |
| --- | --- |
| Valid grep with no matches, failing project tests, ordinary missing target | Session result only. Even a poor choice by an agent is not a Urd fault. |
| Malformed arguments, incompatible tool declaration, invalid provider response | Record the rejected contract and stage, not the values. Count failures rejected before tool invocation too. |
| Unexpected internal exception, result save or cleanup fails | Record the fault where its meaning is known. Preserve the original outcome if a later step also fails. |
| Provider failure followed by recovery | Link cause, decision, attempt and final outcome. A failed attempt is not necessarily a failed session. |
| Repeated HTTP errors, routine cancellation, timeouts, uncertain external effects | Set specific rules below before implementation. Do not infer a defect from a status code alone. |

## Design examples and current seams

Review the structure with the owner as part of the [wider architecture audit](architecture-audit.md). These are starting points for investigation, not approved extractions.

- `AgentTool` describes the tool. `ToolInvoker` already provides a shared invocation path. `SessionToolExecution` owns scheduling and recording. A provider can reject malformed arguments in `ProviderStreamState` before any tool runs. Do not classify faults by parsing `ToolOutput.Text` or by counting `IsError`.
- `SessionExecution.SendLlmRequestAsync` currently mixes preparation, tool selection, streaming, retraction and replacement. The provider knows what failed; the session knows whether work is pending. Logging should observe those decisions, never make them.
- `ProviderRequests` combines tracking in-flight work with streaming retry policy. Review that separation alongside session recovery; preserve the rule that a rejected response cannot dispatch tools.
- `ServerErrorLog` rotates `errors.jsonl` at 1 MiB and retains one previous file. The launcher's `server.log` stderr path appends independently. A cap or privacy rule in one does not protect the other. The host already uses .NET logging as well as structured diagnostics.

## Example: rejected tool arguments

A file tool can return `InvalidArgument(Offset, BelowMinimum)`. The shared invocation path has the call identity and can record `diagnostics.ToolRejected(identity, rejection.Reason)` while the caller gets useful feedback. These are example call sites, not approved APIs.

Classify once at validation. If the provider already rejected the call, do not record the same rejection at every layer. Recovery decisions and outcomes are separate facts. Never serialise the full outcome, exception or invocation context as the diagnostic.

### File tool aliases

Low-priority acceptance case ([harness audit issue 18](harness-audit.md#18-file-tool-variants-leak-generic-oldtext-parameter-names-in-error-messages)) for [tool dispatch](../architecture/execution.md#tool-dispatch): test missing and duplicate matches through Claude `Edit`, Gemini `replace` and generic `edit`. The first two report `old_string`; generic `edit` keeps `oldText`. Preserve match lines, correction hints and the guarantee that nothing was written. Check that read and write failures also name the invoked tool and Gemini read hints still use `start_line`.

Keep the failure reason separate from the wording. Render it once with the invoked variant's names, without parsing exception text, changing literal user content or logging the failure twice.

## Acceptance cases for the design

1. From logs alone, explain which output item pushed the response over 16 MiB, what happened to the provisional response, whether a replacement succeeded and what became of pending calls. Preserve the existing limit, at most one tool-free replacement for this case, and no tool replay. Missing evidence must not look like success.
2. A hundred empty searches produce no diagnostic noise. A malformed call and a fault saving a result are distinguishable without disclosing input or output. A new tool benefits from the same handling by default.
3. An agent can answer “what is failing?” then “what happened to this request?” across rotations without dumping a file or querying the profile database. Test with a noisy route, an incomplete chain and a partial final line. Bound rows and bytes and indicate omissions.
4. Verify on synthetic profiles with sentinel secrets and forced logging failures. Measure overhead on the normal path and under bursts. Keep unrelated work, live data and the existing harness audit untouched.
5. Force a starting-resource selection failure in each category. Identify the category, fallback and outcome without logging candidate content. Distinguish fallback from a save or cleanup fault.

## Approved local diagnostics pilot

The [local `errors.jsonl` log](server.md#run) now covers the three approved cases:

- **Uncertain queued dispatch:** a redacted `prompt-dispatch-uncertain` event replaces the raw exception trace. It distinguishes fencing the session from failing a registered start. Neither proves whether the database committed.
- **Oversized Responses output:** the size record, main exchange retraction decision and any tool-free replacement outcome share a recovery ID. Provider completion is not an accepted save. Missing evidence is not success.
- **Argument rejection:** Responses marks the existing provider failure when call arguments are missing, fail JSON parsing or are not an object. Main session execution separately reports rejection of a non-boolean shared `background` option. Each check supplies its own reason. No classification by exception message or result text.

**Delivery decision.** Use one small background queue for oversized-response and invalid-argument records only. If full or closed, skip the new diagnostic without waiting, retrying or falling back to a direct write. Never drop a chat message or tool result. Other events still write directly to the same file and may contend with the background writer. File order need not match event order. On normal shutdown, drain accepted records before releasing the profile; stalled I/O can delay shutdown.

Keep the existing 1 MiB file and one previous file. Record only sizes, categories, outcomes, timing and local correlation IDs. For unexpected internal faults, include build identity, exception type and at most five Urd method names. Never include chat, arguments, results, credentials, paths or exception messages. No new reader, endpoint, telemetry or UI.

**Access checked; preserve current permissions.** In a Linux fixture, both files were `0644` with umask `022` and `0666` with umask `000`. Other accounts able to reach the files may read them, and with permissive settings may also write them. The owner accepts that existing readers can see the additional redacted metadata. Do not broaden access, assume the records are trustworthy, or change file or directory permissions. This check does not establish Windows ACLs, access on other filesystems or the contents of the separate `server.log`.

Do not log routine cancellations. If cancellation ends an already recorded recovery, record the observed outcome without inferring external effects. Logging failure must not affect execution, retries or cleanup. Test redaction, rotation, failed writes and normal-path costs on owned profiles.

## Still to decide

- Which refactors pay for themselves beyond this pilot.
- Privacy across other outputs and any wider storage budget.
- Which other cancellations and uncertain effects warrant diagnostics or user feedback. Preserve the [execution guarantees](../architecture/execution.md#running-a-call).
- Reader and skill workflow, portability, verification and rollout.
