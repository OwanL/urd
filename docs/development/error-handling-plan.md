# Error handling and diagnostics — working plan

Design discussion, 2026-12-12. Decisions below guide the work; proposals are not implementation commitments.

## Decisions

- Diagnose Urd, not the agent's judgement. The session is the evidence for agent behaviour and guidance reviews while it is available. Do not build a second transcript to keep that evidence after a session closes.
- Record unexpected faults, broken contracts at Urd's boundaries, and the decisions and outcomes of recovery. A failed tool result alone is **not** a logging policy.
- Keep logs local, rolling and bounded. Keep routine successful operations and stream chunks out of the default log. Logging must not change the outcome of the operation. Bound what an investigating agent reads separately from what Urd retains.
- Record sizes, safe categories and item metadata, never private response content, chat, tool arguments or results, credentials or raw exception messages. Malformed input is not an exception to this rule.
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

## Logging design discussion

Agree the information needed and compare the code a developer would write before the wider scan. Choose the final class boundaries during that review, before implementation. The following are illustrative options, not current APIs.

Consider a valid tool name with an invalid `background` argument. Today `ToolInvoker.StripBackgroundOption` rejects a non-boolean. The caller should still get useful validation feedback; the diagnostic should not contain the supplied value.

| Option | Example at the recording boundary | Consequence |
| --- | --- | --- |
| General logging | `logger.LogWarning("Rejected {Tool}: {Reason}", tool, reason);` | Familiar and flexible. The next caller can pass a raw argument or exception. Templates can drift across sites. |
| Named diagnostics | `diagnostics.Record(new ToolRejected(call, ToolRejection.InvalidBackground));` | `call` here is a safe identity, **not** an invocation object. Limit accepted events and fields. Centralise filtering, names and output. |
| Named diagnostics plus development probes | Same permanent record, plus e.g. `probe.Write("Reached argument validation");` during an isolated repro. | Adds another output path if built in. Compare with temporary instrumentation under the existing `diagnose` skill before adding it. |

The choices are about what callers can express, not whether the host uses .NET logging internally. Named methods or source-generated .NET log methods can also express a constrained vocabulary. Do not require each tool to record its own failure. Classify once at validation, record at the owning boundary, and reuse that classification for appropriate feedback. A malformed provider response may never reach that boundary; avoid recording the same rejection twice.

## Acceptance cases for the design

1. From logs alone, explain which completed output item exceeded 4 MiB, what happened to the provisional response, whether a replacement succeeded and what became of pending calls. Preserve the existing limit, at most one tool-free replacement for this case, and no tool replay. Missing evidence must not look like success.
2. A hundred empty searches produce no diagnostic noise. A malformed call and a fault saving a result are distinguishable without disclosing input or output. A new tool benefits from the same handling by default.
3. An agent can answer “what is failing?” then “what happened to this request?” across rotations without dumping a file or querying the profile database. Test with a noisy route, an incomplete chain and a partial final line. Bound rows and bytes and indicate omissions.
4. Verify on synthetic profiles with sentinel secrets and forced logging failures. Measure overhead on the normal path and under bursts. Keep unrelated work, live data and the existing harness audit untouched.

## Still to decide

- Scope and order of the first end-to-end change; which refactors pay for themselves.
- Diagnostic fields, correlation, privacy across outputs, storage budget, repetition and retention rules.
- Expected cancellation versus failure, uncertain effects, safe recovery and what the user should see.
- Reader and skill workflow, portability, verification and rollout.
