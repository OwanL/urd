# Urd architecture audit — proposed review plan

This is a plan for a design review, not a list of confirmed defects or approval to rewrite Urd. The goal is to make the next few years of changes easier to reason about. The [error-handling plan](error-handling-plan.md) provides the first concrete test of the design. Behavioural investigations can supply examples; they do not substitute for reading the code.

## How we will judge the design

Start with the [system boundaries](../architecture/overview.md) and existing [code review criteria](testing.md#code-shape-and-review). Use [chess-swing](https://github.com/OwanL/chess-swing) to calibrate what the code should feel like to read. There, `PieceType` tells you how a piece moves without making you read each rule. `BoardHeuristic` applies a shared calculation without the individual factors knowing about one another.

For each area, try both reading a familiar operation and adding a plausible variation on paper:

- Can a reader find the entry point and understand the operation from the names and order of the calls? Show actual usage, not just a directory tree.
- Where does a rule live? Who can change the state it protects? Who starts, stops and settles work, including when the result is uncertain?
- What behaviour does a new implementation get automatically? Which existing classes must know its concrete type? Look for special cases scattered across callers, parallel flags and policies inferred from text.
- Are apparent duplicates actually the same rule? Would sharing them clarify the flow or hide a distinction? Look for unnecessary indirection as well as missing abstractions.
- Which parts should stay as they are? Keep simple local logic and deliberate exceptions when they have a clear owner. File size, age and author are not findings.

## Review passes

First agree the [diagnostic requirements and example usage](error-handling-plan.md) with the owner. Then run the wider scan with those examples in mind. Identify which classes can supply the facts, where common behaviour belongs and where it would be duplicated. Do not impose a logging framework before the scan.

Record the revision being reviewed. Distinguish committed source, concurrent edits and the running build. Start with a short map of dependencies and state owners; follow real operations across projects rather than assigning each folder a score. Use history selectively to understand why exceptions exist. Do not change the code during discovery.

| Area | Trace or change exercise | What to establish |
| --- | --- | --- |
| Sessions, execution and providers | Follow a streamed response rejected with pending work through replacement, cancellation or failure. Compare transport retry and session recovery. | Who owns a request, an attempt, the provisional response and each pending call? What prevents duplicated effects? |
| Tools, subagents, MCP and resource lifetimes | Add a hypothetical file-saving tool. Race Stop with a successful save; contrast a malformed call, failed cleanup and a child agent finishing. | Why does `ToolInvoker` recognise individual file tools? Can a new tool inherit the right guarantees without teaching every caller its type? |
| Context, compaction and auxiliary work | Trace starting context, tool visibility, title generation and compaction across a resumed session. | Which decisions genuinely need the session coordinator? Which operations have their own state and lifetime? |
| Storage, concurrency and usage | Follow admission, commit, publication and restart for a request with a late result. Trace usage accounting across retries. | Identify the authoritative writer, transaction and ordering rules. Which state can be rebuilt or must survive restart? |
| Server, clients and session commands | Lose the acknowledgement after Send commits. Reconnect or reload from another client. | Trace operation identity from browser to durable receipt. Confirm no duplicate submission and no false claim of success or refusal. |
| Transcript and workspace | Inspect a long streaming session in two clients while one reader scrolls and opens a detail. | Trace projection, HTTP/SSE, client state and rendering. Check bounded reads, retained data, focus and reading position. Measure if performance drives a recommendation. |
| Preferences, profile secrets and integrations | Follow an edited provider setting from UI to storage and active clients; contrast a browser-local draft. | Locate validation, ownership, propagation and privacy boundaries. Check how a new setting would inherit them. |
| Launcher, build management, VS Code and release scripts | Trace start, attach, failed trial and shutdown. | Who owns the process, selected build, data root and diagnostics? Check what is shared and what genuinely differs across hosts. |

## Owner decisions and delivery

1. Bring the owner a short map and the highest-value design questions first. For each finding show a concrete change that is awkward or unsafe today, the current call path with file references, the invariant to protect and evidence for the concern. Separate demonstrated defects from maintainability risks.
2. Review one related set of decisions at a time. Show current and proposed class responsibilities and a small before/after usage example. Compare keeping the current design, a local fix and a structural change where credible. State what disappears, the costs and what could regress. **Get the owner's design decision before structural implementation.**
3. Record accepted, declined and deferred changes with rationale and dependencies. Reconcile decisions with the owning architecture guides. Avoid growing a parallel specification here.
4. For accepted work, sequence small reviewable changes around behavioural checks. Preserve existing contracts unless changing them is explicitly agreed. Use local tests, owned profiles and the existing test budget. Keep mechanical moves separate from policy changes. Review the first implementation against the approved shape before repeating it elsewhere.

The review is complete when each area has an evidenced keep/change/defer decision, unresolved questions have owners, and agreed changes have a verification path. The number of classes removed or added is not a success measure.
