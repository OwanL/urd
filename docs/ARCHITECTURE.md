# Urd architecture and feature decisions

## Status and scope

This is a living decision record, not a complete description of implemented behavior.
[Product direction](product-direction.md) owns purpose and strategic constraints;
[development guides](README.md#current-guides) own current operating instructions.
Bounded evidence retained here states its scope and limits.

The review includes feature value as well as interfaces, data models,
dependencies, class/module structure, ownership, coupling, failure behaviour
and performance. Pie provides the starting inventory; it is not a mandatory
parity checklist. Retaining, simplifying, replacing and removing features are
all valid outcomes when explicitly justified.

Only decisions recorded as agreed are settled. Review topics, observations
about Pie and recommendations do not select an implementation by themselves.

## Current module map

`source/backend/` is one `Urd.Core` assembly. Its `harness/` groups:

- `compaction/`: history compaction and context token budgets.
- `context/`: starting resources, discovery and pruning.
- `execution/`: model/tool execution and recording.
- `mcp/`: MCP connections and tool integration.
- `preferences/`: user preferences and defaults.
- `providers/`: provider connections, models and clients.
- `sessions/`: session lifetimes, state and transcript access.
- `storage/`: domain-aware SQLite operations and durable reads.
- `tools/`: agent tools and their runtime support.
- `usage/`: usage capture, token counting and pricing.

Core siblings `concurrency/`, `markdown-rendering/` and `tool-call-display/` provide
async locking, transcript Markdown processing and tool-call labels respectively.
These folders are not separate assemblies or strictly layered dependencies: storage
intentionally uses session, execution, provider and context types. `UrdStore` composes
focused storage classes around a `Database` with one SQLite connection and lock; this
is domain-typed persistence, not a generic persistence layer.

`source/hosting/server/` is `Urd.Server`, with minimal-API routes and the SSE
`SessionEventHub`; its project depends on Core. Server `Program.cs` is the host
composition root: it creates the store, providers, preferences, MCP connections,
`SessionManager`, event hub and Markdown service. `SessionManager` composes session
collaborators including `SessionToolCatalog` and `BrowserViewerAncestry`.
`source/ui/` is the Preact/TypeScript client, organized by features such as sessions,
providers, preferences and usage, and talks to the server over HTTP. The packaging-only
`source/hosting/launcher/` builds the `Start` executable via `scripts/portable.ps1`;
it is not in `source/Urd.slnx`.

## Terms used in the design records

- **Admission:** deciding durably whether to accept input; acceptance is not completion.
- **Settlement:** saving the final outcome after owned work and cleanup finish.
- **Fence:** prevent new or replacement work while an outcome or cleanup is uncertain.
- **Positive terminal evidence:** a provider explicitly reported successful completion;
  a closed stream or complete-looking tool arguments are not enough.
- **Native context:** provider-specific reasoning, identifiers and other data needed
  to continue a conversation, distinct from the user's visible text.
- **Current authority:** a tool must still be allowed when invoked, even if an old
  description remains in the model's context.
- **Qualification:** testing a specific route and scope, not a blanket compatibility claim.

## Review method

**Protect the owner's attention.** Preserve clearly useful, settled Pie
capabilities by default; do not turn the inventory into a checklist of requests
to reapprove obvious basics. Investigate routine implementation choices
independently. Ask only about genuinely ambiguous, consequential trade-offs,
conflicting requirements or meaningful changes/removals. Bring evidence, explain
the practical consequence in plain terms and recommend an answer. Feature value
remains open to challenge, but questioning it must earn the interruption.

**Recorded answers are constraints, not a reapproval checklist.** During alignment
audits, challenge assistant-added assumptions and actual contradictions. Do not
re-ask settled questions merely to reconfirm them. Reopening needs material new
evidence or an owner request to revisit that specific decision, not merely a
general request for an alignment audit. Explain the conflict, record answers as
they are given and consult them before asking again.

During this architecture review, use the main conversation for orchestration and
owner alignment, with bounded independent investigations running separately.
Research workers provide evidence and trade-offs, not implementation commitments.
Distinguish owner requirements from assistant inferences: a broad requirement
must not silently become a more restrictive architectural rule. Consequential
choices need alignment before being recorded as agreed.

For each area, establish:

1. **Value:** the user or agent outcome, evidence of use and the cost of losing
   it. Distinguish a useful capability from an unnecessarily complex mechanism.
2. **Model and ownership:** entities, identities, relationships and the single
   authority for each kind of state; distinguish durable state from live work
   and client presentation.
3. **Interfaces:** commands, queries, events and dependency direction, including
   who may initiate effects and which guarantees cross a boundary.
4. **Lifecycle and failure:** admission, concurrency, cancellation, partial
   failure, restart and recovery. Do not equate a lost acknowledgement with
   proof that an operation did not happen.
5. **Cost:** expected scale, latency, memory, I/O and maintenance burden. Mark
   unmeasured performance assumptions rather than presenting them as facts.
6. **Decision and evidence:** retain, simplify, replace, remove or defer;
   rationale, consequences and the behaviour that will verify the choice.

Resolve responsibilities and behaviour before choosing class hierarchies or
frameworks. A class, worker process or interface is a possible implementation
mechanism, not a feature in itself. Do not create abstraction layers merely to
mirror this review structure.

Broader feature, data and operational discovery must inform costly foundational
choices. A narrow prototype can strengthen a candidate without making the project
ready to select it. Focus owner questions on meaningful product trade-offs, not
on specifying routine implementation details or unnecessarily strict edge-case
guarantees.

## Review coverage

These topics are pending review, not a committed subsystem layout. Each may
span multiple decisions, and the inventory can grow as Pie is inspected.

| Area | Questions to resolve |
| --- | --- |
| Client and backend authority | Shared session state versus independent navigation, drafts, settings and concurrent client actions. |
| Sessions and conversation history | Session identity, branches/forks, turns, messages, attachments and LLM context versus displayed history. |
| Storage and recovery | Durable truth, transactions, indexes, large payloads, retention, restart and interrupted work. |
| Agent execution | Agent loop, admission, streaming, tool dispatch, cancellation, isolation and resource ownership. |
| Providers and LLMs | Provider adapters, credentials, LLM metadata/selection, request limits, retries, fallback, usage and pricing. |
| Guidance and resources | Bundled guidance, user/project context, named agents, skills, discovery and precedence. |
| Tools and integrations | Tool contracts, validation, result representation, side effects, shell/browser/computer tools and MCP. |
| Context management | Tool/skill selection and recovery, tool-result reduction/recall, history compaction and their distinct purposes. |
| Delegation and coordination | Bounded subagents; whether to support independently delegated sessions; request/reply, results, waits and any shared-resource coordination. |
| Deferred work | Timers, wakeups, event triggers, cancellation and restart expectations. |
| UI and transport | Shared frontend, host integrations, views, commands, streaming, synchronization, paging and reconnection. |
| Analytics and configuration | Accounting, observability, privacy, user settings and separation from execution-critical state. |
| Lifecycle and delivery | Backend startup/discovery, background controls, source customisation, development builds and packaging. Automatic updating is deferred; agent-guided upgrades remain user-managed. |
| Access and trust | Single-user local/remote access, credentials and permission boundaries; shared multi-user hosting is excluded, and sandbox isolation must not be assumed. |
| Verification and performance | Behavioural acceptance, representative workloads, failure testing and dependency/complexity costs. |

## Agreed architectural decisions

The existing strategic decisions remain in the README: a Urd-specific harness
without Pi or another complete agent runtime as its foundation; single-user,
local-first deployment; a shared backend with multiple UI clients; background operation
after UI closure; source-based customisation; Windows → macOS → Linux delivery;
and no Pie data-compatibility requirement. More detailed decisions will be recorded
here as the review progresses. Keeping LOC down is also a strict project
requirement; see the README's code-size constraint.

### C# backend and class design

**Decision (2026-11-03):** Use C# on .NET for the backend. The owner's rationale
is readability when strong class structures are designed deliberately. Backend
language comparison is settled; earlier shortlist recommendations are historical.

**Design direction:** Plan classes around Urd's needs, with clear responsibilities,
state ownership, relationships and lifecycle rules. Resolve those concerns before
committing to concrete class names or hierarchies. Strong structure means an
understandable model, not maximising class count, inheritance or abstraction layers;
the strict code-size requirement remains in force.

**Planned design work:** For each area reviewed, identify its core concepts and
behaviour, which classes own state and enforce rules, and how they collaborate.
Check the proposed structure against representative flows, including cancellation,
restart and closure where relevant. Record a concise class/responsibility sketch
as the design becomes concrete; introduce interfaces and shared abstractions when
actual boundaries or reuse justify them, not as a framework imposed in advance.
No concrete class layout is approved by this decision.

**Structure and naming:** classes and state ownership should determine files, not the
other way around. The owner rejected project-first and vague `systems/` layouts because
they hid actual responsibilities. Organize by component, without creating empty modules,
new managers or one project per concern. Keep authored guidance separate from its loading
code and user/project instructions. Execution owns the narrow model/tool loop; request/reply
communication is distinct from assignments and wakeups. Shared provider/MCP lifetimes and
backend usage capture do not become execution-owned just because they support agents.
Domain owners validate settings; a shared database does not imply a generic persistence
framework or change who owns a transaction.

Flat docs, optional pending `docs/scratch/`, `scripts/` for automation and no in-repository
experiments are accepted. The [experiment archive](product-direction.md#experimental-source-archive)
preserves provenance. Shared assets remain conditional. New application/settings/platform
areas can remain unfinished rather than being hidden in a generic bucket.

**Backend responsibility split (2026-11-11):** `source/backend/harness/` groups agent
machinery; `source/backend/markdown-rendering/` owns transcript formatting outside it,
and `source/backend/tool-call-display/` owns tool-call labels. The earlier harness-to-core
folder rename aligned with an assembly name but did not establish that all backend
responsibilities belong to the harness. Keep one `Urd.Core` assembly and the existing
namespaces/public APIs. Markdown consumes guarded transcript content reads; content
capture and revalidation retain session/history guards, with source assembly outside
those guards. Folder placement alone is not a dependency boundary.

**Clarification:** The original prohibition on harness dependencies on Markdown types was
too broad. The harness uses Markdown types for image imports and owns their storage and
lifetimes; it must not assemble display Markdown source.

The initial Core/Server/browser implementation now exists. The [session sketch](session-design.md)
retains proposed wider APIs; its scoped decisions and the selected Core-without-ASP.NET /
Server → Core boundary are not approval of every future class. Routine changes follow the
established implementation; new meaningful responsibilities and public contracts still
need scoped review. Exact tool pins are recorded in the development guides. Execution
topology, desktop host, wider provider coverage and public distribution remain open.

### ASP.NET Core hosting and HTTP

**Decision (2026-11-03):** Use ASP.NET Core with its standard Kestrel server for
backend hosting and HTTP. The standard hosting stack avoids a separate HTTP framework
without requiring MVC or a generic hosting abstraction.

The owner's acceptance criterion is working behaviour, not Microsoft's support
commitment for a particular deployment. The macOS production-hosting policy note
is not evidence that LAN/Tailscale connections fail and must not be treated as a
selection blocker. Verify the actual supported Urd workflows on each OS; remote
access on macOS remains intended scope. No macOS runtime test has been performed.

The current Server uses Minimal APIs and a page-level server-sent event stream;
[server development](server-development.md) records the implemented local and opt-in LAN
contracts. LAN hosting uses private IPv4, plain HTTP without sign-in, and is intended only for
trusted networks. Tailscale access, public packaging and process topology remain open. Agent work
retains its own lifetime rather than being cancelled by an HTTP request or client disconnect.

### MCP client library and revisiting library choices

**Decision (2026-11-04):** Use the official C# MCP SDK's
`ModelContextProtocol.Core` for MCP client protocol and transport mechanics.
See the [MCP library research](mcp-library-research.md) for the original comparison.
Qualify required servers and transports during implementation. Its MEAI abstractions
dependency does not select an LLM/tool loop or LLM exposure policy; the separate
`IChatClient` decision is recorded below. Urd retains connection lifetime, credentials,
permissions and discovery/exposure. Choose the stdio environment explicitly; default
inheritance can expose model/provider credentials. Verify list-change subscriptions if live
updates are selected. The inspected package version is not a locked dependency version.
[Bounded SDK qualification](mcp-qualification.md) exercises real Core 2.3.1 with
fake stdio peers: explicit 2025 handshake, result/error fidelity, current-authority
checks and local cancellation/disposal. Default 2026 negotiation/fallback,
real-server interoperability and production lifetime integration remain untested.

**General library-selection policy:** These are implementation directions, not
irreversible commitments. If a selected library proves cumbersome, unreliable or
requires disproportionate integration code, reconsider it and compare an alternative
approach against concrete evidence. Do not force Urd's design around a poor fit or
build interchangeable-backend frameworks merely to anticipate replacement. This
policy applies to selected libraries/frameworks generally, including ASP.NET Core.

### Browser-first delivery; develop from Pie until Urd is ready

**Decision:** Target the browser for the first usable Urd client. Pie remains
the development environment until Urd is ready for normal use. This removes
pressure to add desktop/editor integration immediately or cut essential features
just to begin developing Urd from itself. Desktop and VS Code clients remain
part of the destination; desktop host and host-specific integration remain open.

**Subsequent owner alignment:** deliver normal-use browser access on the backend
machine first, then LAN, then Tailscale. This sequence alone did not select
transport, client bootstrap or provider onboarding and is distinct from the smaller
fake-LLM technical slice.

**Local access direction:** keep Pie-like open-and-use access, with programs already
running on the backend PC trusted. No Urd account, pairing or remembered-browser
approval system. The Server listens on loopback by default and applies strict browser-request
checks. Optional LAN hosting binds private IPv4 addresses using plain HTTP without sign-in; it
is off by default and intended only for trusted networks. This is local trust, not individual-client
authentication or permission for arbitrary web origins. Application trust in a future
Tailscale/proxy setup is not selected. See [browser design](BROWSER-DESIGN.md) and
[server development](server-development.md#http-and-local-access).

### TypeScript and Preact for the shared UI

**Decision (2026-11-04):** Use TypeScript + Preact. After discussing the trade-off,
the owner answered “Yes, proceed with it.” Prefer ordinary browser components and
presentation logic reusable in later desktop/VS Code hosts, without inheriting
Pie's host-owned state or runtime machinery. This adds a Node source-build toolchain
alongside .NET; prebuilt UI assets do not require a Node application server.

[Browser design](BROWSER-DESIGN.md) records a bounded synthetic transcript/streaming
experiment and a small Blazor contrast, not a production performance comparison.
Real SQLite/agents, rich rendering, network access and host reuse remain unqualified.
**Build direction:** Vite with npm is the preferred, revisable route. Current Node,
SDK and package pins, CSS and client ownership live in [browser development](browser-development.md)
and the source. The early proposed client-state split was not approved as a whole;
implemented feature owners are not permission for a generic state framework.
The [portable Windows workflow](first-windows-release-plan.md#run-the-portable-trial)
is implemented; clean-machine qualification and public delivery remain open, as do the
desktop host, remote transport and later host integration.

### Operating-system rollout: Windows, then macOS, then Linux

**Decision:** Plan for all three operating systems in that order. This is distinct
from delivering browser, desktop and VS Code clients incrementally. Platform
versions, Linux environments, timing and detailed feature parity remain open.

Evaluate portability of the complete stack, not only its language/runtime:
backend and UI reuse, desktop hosts, credentials, shell/process management,
background controls, browser/desktop automation, packaging and local source builds.
OS-specific APIs are legitimate integration points, not evidence that the shared
core must be platform-specific. Early comparisons were Windows-centric and do not qualify the full rollout;
verify the complete retained capability set on each OS.

### Independent client navigation: conditional on minimal cost

**Decision:** Independent client navigation is worthwhile if it adds no more
than **100 implementation LOC** over a simple mirrored-selection implementation.
It is not important enough to justify substantial extra machinery.

**Scenario:** VS Code displays session A while a browser displays session B,
allowing multiple sessions to remain visible at once. Both clients still use
the same underlying backend and sessions.

**Rationale:** The benefit is simultaneous visibility, not collaborative editing
or a second execution backend. Pie currently mirrors selection across its
renderers; Urd need not inherit that choice if independence is cheap.

**Evidence, not a waived gate:** [Browser design](BROWSER-DESIGN.md#independent-navigation-cost-condition)
compared executable independent/mirrored variants: a normalized conservative
10 added lines demonstrated the condition for that synthetic prototype. Recheck
the complete production integration against the **100 incremental LOC** condition;
independence is not unconditional scope. Do not build configurable modes merely
to support both.

**Unsent drafts:** Choose whichever ownership is simplest. Separate drafts per
client are the preferred working default, not an unconditional requirement.
Cross-client hand-off of unfinished text/attachments is not required, and neither
is a choice of draft modes. Avoid synchronisation/conflict machinery merely to
share drafts. This does not select draft storage or reload persistence.

<a id="preserve-bucket-based-model-selection-for-agent-created-work"></a>

### Preserve bucket-based LLM selection for bounded subagents

**Decision:** Retain Pie's bucket system for bounded subagents. The selected
bucket expresses task complexity; configured LLM choices supply the actual
provider/LLM. This is an LLM-selection policy, separate from how sessions are
represented or stored internally.

The selected buckets are `small`, `medium` and `large`. **Keep bucket-only creation;
do not add an exact-LLM creation override.** Pie's independent-session bucket/settings
workflow is historical reference only; independently delegated sessions are not
selected for Urd (see [agent communication](agent-communication-design.md#selected-direction)).

**Rationale:** Preserve bucket selection for bounded work rather than expand its
interface. Internal session representation remains separate.

**Provider scope:** Primary sessions start with the current Settings default for
subagent and compaction providers. The session can change its own selection at any
time; descendants use that primary session's live selection. Automatic scope permits
available connections; an explicit list permits only those connections, and an empty
list turns off delegation and compaction. Changing the scope gates new work and does
not cancel children already admitted. The main chat model and primary-chat prepass
are selected separately.

**Runtime routing:** Primary-chat prepass uses the saved model choice for each
operation: an exact provider/model override or a saved bucket mapping. A subagent's
main model and each prepass call resolve from the bucket requested for that subagent.
They choose randomly among saved assignments for that tier that are available and
permitted by the primary session's current provider scope. Bucket assignments default
to high reasoning unless configured otherwise. Neither path derives a
runtime substitute from a catalog, switches tiers, widens scope or falls back to the
primary chat model. Stale or unavailable saved choices remain unavailable. Prepass
skips the call with a warning when no saved choice resolves. In-run retries and failover
are separate policies and are not introduced by selection.

**Setup suggestions:** After provider setup, the Providers tab previews cached
catalog suggestions for empty buckets. For each tier, a
suggestion uses the highest numeric version of Luna (`small`), Terra (`medium`) or
Sol (`large`) in that catalog, retaining its exact eligible model ID. Preview does not
save or alter a mapping; only explicit consent applies the exact previewed assignments.
A stale preview is rejected without mutation. Catalog refreshes and later provider changes
never fill or replace saved choices implicitly. Suggestions are setup assistance,
not runtime routing; see [provider management](provider-management.md#bucket-suggestions).

### Bounded subagents; independent agent-created sessions not selected

**Clarification (2026-11-16):** only bounded, invocation-owned subagents are selected;
independent agent-created sessions, follow-up assignments and their coordination are
not approved. See [agent communication](agent-communication-design.md#selected-direction).
The earlier proposal below is retained as history only; its creator-cleanup policy is
not selected.

**Earlier direction:** Both workflows earn their place in Urd; neither is being removed
as redundant.

- **Bounded subagent:** a focused delegated task with a direct call/result
  relationship to its caller and its own LLM context.
- **Independent agent-created session:** an ongoing conversation that can receive
  follow-up assignments, coordinate with other sessions and be steered by the
  user, rather than only returning one result from a helper call.

**Rationale:** They serve different work patterns: focused assistance versus
sustained parallel work. Both use the retained bucket-based creation policy.
This does not require separate agent engines or storage implementations. The
working `SessionBase`/`PrimarySession`/`SubagentSession` sketch below shares core
logic, without freezing APIs or every cancellation/ownership rule. The
creator-cleanup boundary below is part of this superseded proposal.

**Superseded creator-cleanup proposal:** The following Pie behavior was part of the
older independent-session direction and is not selected for Urd. Direct human steering,
creator authority, cleanup eligibility and running-session skips therefore have no
approved policy here.

### Owner decision (2026-11-07): Stop owns the bounded work tree

**Required product contract:** Stop in the main session must cancel its current
work, including tools, bounded subagents and all descendants of those subagents.
No owned work may silently continue or be reported as “Stopped” while still live.
This contract covers work owned by the bounded invocation; it does not select
agent-created independent worker chats or their Stop/close scope (see
[agent communication](agent-communication-design.md#one-bounded-task-owns-its-child-until-final-completion)).

Cancellation requested is not cleanup complete. Keep the session stopping/fenced
until owned work is confirmed stopped; admit no overlapping replacement. Future
tool/child implementations must own and join their nested work, forbid untracked
background work and reject late child admission after stopping begins. A cancelled
token or disposed handle alone does not confirm that an external process exited.

Stop is not close/delete or recovery: it neither deletes history nor reverses
completed effects, and uncertain results must not be replayed as though nothing
happened. The independent-worker close and creator-cleanup assumptions in the
earlier sketch are not selected policies for Urd.

**Implementation boundary:** Current runtime scope is primary-session/LLM work
and configured fake `AIFunction`s only. This records the required contract, not
implementation or qualification of bounded-subagent/process-tree cancellation.
No future classes or frameworks are promised.

### Keep conversation history linear

**Decision:** A session has a linear conversation, not a tree of revisitable
alternative branches. Editing an earlier prompt replaces the later conversation,
as Pie currently does. Do not inherit Pi's conversation-tree machinery for
branch-navigation functionality Urd has not chosen to offer.

**Rationale:** Simple ordered history is sufficient for the intended workflow
and reduces the state that storage, context construction and recovery must
interpret. In Pie, the UI does not expose branch navigation, and the edit path
rewrites the saved transcript before submitting the replacement prompt.

**Boundary:** This is history replacement only, not rollback. Editing or removing
conversation records does not undo filesystem, network or other external effects
already performed by tools. Exact mutation,
concurrency and interrupted-edit rules remain to be designed.

### Superseded direction: Retain assignments and results across backend restarts

**Earlier direction, not a current requirement (2026-11-16):** durable assignment records
and restart-spanning coordination are not selected. Bounded subagent results return through
their owning invocation; see [agent communication](agent-communication-design.md#one-bounded-task-owns-its-child-until-final-completion).

**Superseded decision:** Persist assignment records and their results, not only
conversation history. The records would retain enough identity, participant and status
information to establish which work was requested and what outcome was recorded.

**Rationale:** Sustained agent coordination should not lose its basic facts when
the backend restarts. Pie's coordinator-lifetime task registry does lose that
evidence; Urd will deliberately improve this behaviour.

**Boundary:** Remembering work is not the same as resuming execution. Stored
assignments are not permission to automatically repeat tool side effects.
Recovery must distinguish recorded results from unfinished or uncertain work;
the exact state transitions and resume controls remain to be designed. This is
not a commitment to a general workflow-replay engine.

### Responsiveness is a product-wide requirement

**Decision:** Urd must feel responsive throughout its UI. In particular,
clicking a session tab must reveal its actual text/content with minimal delay.
Session-load latency is a primary design criterion, not secondary polish.

**Measurement boundary:** Measure click-to-usable-visible-content, not merely
click-to-acknowledgement or click-to-loading-indicator. Distinguish warm sessions,
cold sessions and startup, and include long histories and large tool results.
Separate storage retrieval, decoding/projection, transport and rendering costs
so a fast query is not mistaken for a fast user experience. Numeric targets and
representative workload sizes still need to be established.

**Consequence:** Storage, data representation and UI delivery must be evaluated
together. Active streaming and background work must also be included when
checking responsiveness. This requirement does not select a storage engine or
approve a particular cache, paging or rendering framework.

### Practical crash recovery: coherent continuation, not exact loss budgets

**Decision:** Losing a reasonable amount of recent progress on a backend crash
is acceptable, provided the saved session remains coherent and can be continued
after restart. Losing a tool call that was still being drafted is an acceptable
example. The requirement is usable continuation, not preservation of every token
or a fixed maximum number of seconds of lost work.

A fatal shared-runtime crash may interrupt all active agents together. The owner
accepts that risk in favour of a simple, lightweight design; it is not a reason
to require per-agent isolation or complex crash supervision. Avoid crashes and
contain ordinary errors, but do not build an elaborate recovery framework or
require the owner to specify every persistence barrier. Choose straightforward
implementation mechanics against the practical requirement. No mandatory per-token checkpoint,
exact write-ahead protocol or whole-machine power-loss guarantee has been chosen.

The superseded assignment-persistence direction above is not required. A missing tool result
does not prove an external action never happened; recovery must not blindly
repeat potentially completed effects just to make the transcript look complete.

### Scale to substantial fan-out without treating estimates as limits

**Direction:** Support as many agents as is practical while remaining performant.

The deeper example below came from the superseded independent-session proposal; independently
delegated sessions are not selected (see [agent communication](agent-communication-design.md#selected-direction)).
Nested bounded subagents produce the same shape. The earlier speculative sizing examples were
up to 10 user-managed sessions, each spawning approximately four bounded subagents that could
themselves each run approximately four subagents.

Useful exploratory scenarios are therefore roughly **50 live agents** for direct
fan-out, and **210 live agents** for the deeper example (10 + 40 + 160). These
are workload examples, not hard caps, guaranteed capacities or a promise that
all agents issue provider requests simultaneously. Waiting, actively generating
and tool-executing agents impose different resource demands; saved/idle history
is another dimension entirely.

Evaluate memory, request admission, storage and UI responsiveness under fan-out.
Do not introduce an arbitrary global agent limit from these estimates, or assume
that supporting many contexts requires a process per agent or distributed
infrastructure. The provisional process model remains provisional.

<a id="keep-subscription-api-key-and-local-model-access"></a>

### Keep subscription, API-key and local-LLM access

**Decision:** Retain all three LLM-access methods:

- Subscription sign-in, such as ChatGPT or GitHub Copilot access.
- Provider API keys.
- Connections to local LLM servers, such as Ollama.

**Popular subscription support is intended scope**, not merely one arbitrary
vendor to satisfy the sign-in category. Prefer existing libraries for standard
authentication and token management rather than rebuilding those mechanisms.
This does not select a library or promise every LLM/vendor combination;
authentication alone does not establish subscription access to an LLM API.
Connecting to a local server does not mean building Urd's own LLM runner.
**Claude is API-access-only:** retain API-key access, not Claude consumer-plan
subscription integration. Other popular subscription routes still need their own
qualification; this exception does not remove the wider subscription requirement.
Remaining provider coverage and connection management are unresolved.

**Provider sign-in is direct, with locally managed credentials.** Reuse focused
libraries without introducing a required hosted identity/token broker such as
Auth0 Token Vault. The credential store and authentication of remote UI clients
remain separate, unresolved choices.

Removing Pi includes replacing its provider/auth interfaces, not only its agent
loop. Compare independent libraries and focused adapters before choosing this
layer; do not assume an SDK for API-key requests also handles subscription
sign-in. First-party harness ownership does not require hand-writing all provider
code, and these requirements do not select a language or SDK.

Current OpenAI documentation offers a public ChatGPT-plan Responses API flow;
Pi's existing Codex route is not the only option. GitHub's documented Copilot SDK
instead embeds its agent runtime, so it is not a neutral LLM client. These are
source findings, not qualified Urd integrations or a reason to select a library
prematurely.

[Provider qualification](provider-qualification.md) records the later focused
route/authentication findings. ChatGPT-plan Responses is a recommended first
integration, with Ollama also acceptable to the owner. Later separately authorized
ChatGPT and Ollama route/model checks are recorded in that report and
[provider management](provider-management.md#qualification); they do not qualify every
model, refresh case or billing behavior. Plan-route restrictions must not be inferred
from generic API-key Responses capabilities. The report now includes
[offline candidate OAuth/refresh evidence](provider-qualification.md#offline-auth-follow-up--2026-11-04),
not production dependency approval; live access, refresh identity/races, credential
storage and revocation remain separate gates.

### Keep small usage summaries after closure

**Decision:** After a session closes, keep only a compact usage summary, such as
tokens, estimated cost, time and errors. Do not retain the conversation or full
tool outputs as historical analytics. This preserves small totals and simple
comparisons without carrying forward Pie's broad capture/query machinery.

Keep analytics lean while a session is open too. The retained tool input/output
hover view does not require a separate historical analytics system. Results
still needed by another session remain available to that session; this policy
does not discard shared coordination facts that still serve live work.

**Evidence standard:** Look for actionable insights from real data, not merely
interesting counts or charts. For each finding, identify the decision it could
support, coverage and uncertainty, and the minimum data needed. Distinguish facts
from causal claims and identify questions the records cannot answer. The initial
bounded read-only investigation is complete; its findings and limits are recorded
under [analytics investigation](#analytics-investigation-observed-value-and-limits).

More detailed tracking would need a concrete use that justifies its cost; do
not retain it merely for parity. Exact summary fields, retention duration and
cleanup timing remain implementation/design work. This decision does not select
storage technology or authorize copying Pie's analytics process topology.

### Closed sessions are finished, not a resumable archive

**Decision:** Closure is final. Losing the closed session's conversation and tool
history is intentional, not merely hiding its tab; it is not retained for reopening.
Use snooze when returning later is intended. Do not add a readable/resumable
archive merely because storage could support one. The agreed post-closure record
is a small usage summary, not the conversation or full tool outputs. Any further
retention needs another explicit requirement, not a default assumption that all
history lives indefinitely.

This concerns closing a session, not closing a UI client: the agreed background
backend behaviour remains unchanged. The older assignment/result-persistence proposal
is not selected; bounded subagent results remain owned by their invocation rather than
creating resumable cross-session work. Exact cleanup timing,
including when shared facts are no longer needed, remains to be designed.

### Keep session snoozing

**Decision:** Keep snoozing; the owner finds it useful. An idle chat can be hidden
until later, then its tab returns. Snoozing is not closing: preserve the session
and its original readable history rather than applying closed-session cleanup.

Keep the distinction from both stopping work and scheduled agent follow-ups.
Snooze does not pause a running job, and restoring a tab does not itself start AI
work or take focus. Preserve the useful restart/early-restore behavior without
assuming Pie's exact presets, storage or admission machinery must be copied.
Interactions with pending work and follow-ups need a clear lifecycle rule; do not
silently bypass the existing idle-only safeguard.

### Compose starting context from shared and session-specific parts

**Owner direction (2026-11-11):** Follow Pi's general prompt-composition direction,
with a small shared base and separately composed parts that vary with session and
assignment context. Do not maintain a separate complete prompt for every role.
A primary session and bounded subagent can need different instructions while
retaining most of the same prompt. An independently delegated primary session is
not selected; a bounded subagent's task context does not create another session kind
or alter its invocation-owned lifetime.

A starting-context builder coordinates instruction contributions, environment facts,
capability catalogs and pruning utilities to construct the initial model context.
Keep composition distinct from source discovery, relevance selection, resource loading,
tool permission and session lifecycle. The builder can select the appropriate prompt
parts from explicit session/assignment facts; it must not become another session engine.
The owner-selected name is `StartingContextBuilder`, replacing `StartingContextManager`
(see the [naming decisions](pruning-plan.md#naming-decisions)). This renames the existing
component rather than adding a layer; it does not approve a class API or require a
generic prompt/resource framework.

**Owner direction (2026-11-15):** include instruction-document loading and pruning,
including `AGENTS.md` and append-system resources, in the context-preparation design
alongside tools and skills. Compare designs using real Pie task/file/catalog replays
before fixing class structure; see the [dated pruning evidence](pruning-classification-results.md).
Project instructions and skills are discovered under the working directory, without
requiring Git; see the [discovery rules](pruning-plan.md#project-resource-discovery).
Agent-facing Markdown instructions are in scope, including `AGENTS.md` and append-system
resources; other harnesses' files, such as `CLAUDE.md` and Copilot instructions, are excluded.
The implemented recognition rules, precedence and protection identities are described
in [backend development](backend-development.md#starting-context), with acceptance
coverage in `InstructionResourceDiscoveryTests`. The subsequent protection and
category-selection direction is recorded below. Skills are listed by name,
description and path when a chat starts, from project `SKILL.md` files and Urd's packaged
skills. Bodies are read on demand. Existing protected-capability and prefix-stability constraints
below still apply. The implemented builder persists exact boundary-scoped snapshots;
ordinary requests and reopen reuse them, while the first request after successful
compaction prepares a new selection. See [backend development](backend-development.md#starting-context)
for the implemented execution and restoration boundary.

**Replay checkpoint (2026-11-15):** no tested whole preparation bundle passed the
instruction-retention gate. Smaller context and faster preparation did not establish
a startup winner. This does not reverse the AI tool/skill-pruning direction below.
The [follow-up classification study](pruning-classification-results.md) isolates
fixed guidance and weights useful-capability losses more heavily. Conservative
parallel selection is a low-latency candidate, but no tested pruner establishes
superiority over keep-all under the primary asymmetric-loss criterion. These are
classification results, not task-success rates or proof of the subsequent design choice.

**Owner direction after replay (2026-11-15):** use parallel pruning conversations
for skills, additional instruction documents and tools, with basic exploration tools
and shared implementation. Each pruner defaults to the configured `small` bucket,
with a per-category specific-model override in user preferences, including local models.
Urd's built-in instructions, including its built-in working defaults/preferences,
are always included where applicable and bypass pruning. Additional instruction documents
remain candidates unless protected; this does not automatically protect every `AGENTS.md`
or append-system resource. The skill-list formatter uses the selected skills rather
than bypassing skill pruning. Existing instruction applicability and ordering still apply.
Preferences also supply protected-item settings; protected entries bypass selection
before inputs are built. The [default protected tools](pruning-plan.md#protection-happens-before-selection)
are editable; a saved list replaces the defaults. Each pruning conversation receives
its category-selection instructions, its candidates and boundary-specific task input:
the user prompt for a fresh session; the compaction summary alone for automatic
post-compaction resumption; or the summary followed by the new user message for manual
post-compaction continuation. Retained continuation context is omitted from pruner inputs,
not from the main agent's continuation. Tools with running background calls are protected
before post-compaction pruning inputs are built, independently of editable defaults.
Each conversation independently chooses exploratory reads. Do not add pruning-specific
budgets; existing execution permissions, limits, cancellation and cleanup still apply.
Pruning runs only on the first prompt in a fresh session and on the first message or
continuation after successful compaction, not on compaction completion alone or other
events. The [pruning plan](pruning-plan.md) owns these triggers, picker scope, working
proposals and remaining decisions. This is design work only, not implementation
approval or a settled class/API layout.

Prompt wording is a separate research task. Inventory other harnesses' fixed
instructions and dynamic additions without treating their presence as evidence that
Urd should copy them. Prefer small, general-purpose guidance over bloat and
workflow-specific overfitting. No complete external prompt has been selected.

### Keep AI-based tool and skill pruning, with protected core capabilities

**Decision:** Retain Pie's AI-based tool/skill catalog pruning. The owner reports
that it has been a great success. Do not replace it with only a small fixed core
and on-demand discovery; that replacement proposal was rejected.

Core/pinned/always-keep tools and skills remain available and are **excluded from
the candidate catalog before it is sent to the pruner**, not merely restored
afterward. Pie already implements this boundary and also enforces the protections
when applying selection results. Preserve useful discovery/recovery alongside
pruning; it is not a replacement for the retained selector.

Availability of skill metadata is distinct from automatically loading every full
skill body. Catalog pruning is also distinct from shortening tool results and
summarising conversation history. Do not conflate these controls or infer net
latency/token savings from the owner's positive experience. Retain the useful
behaviour without automatically copying all cache, retry and lifecycle machinery.

<a id="preserve-model-visible-prefixes-during-ordinary-continuation-and-discovery"></a>

### Preserve LLM-visible prefixes during ordinary continuation and discovery

**Direction (2026-11-03):** Preserve already-sent LLM-visible content during
ordinary continuation and dynamic capability discovery so Urd does not needlessly
invalidate provider prompt caches. Append-only conversation storage alone is not
sufficient: system instructions, tool definitions/order and provider serialization
also affect the cached prefix. This concerns cache eligibility, not guaranteed hits
or savings. Explicit history edits and compaction remain supported; exact reset
boundaries still need design, not a blanket immutable-session rule.

**Subsequent owner alignment:** an explicitly chosen idle LLM/provider switch
need not block for confirmation merely because the old provider's private reasoning
cannot transfer. This does not permit losing visible messages, tool results or
attachments, replaying tools, automatic provider fallback or widening billing scope.
No particular warning UI or running-turn change rule was selected. See
[discovery design](discovery-design.md) for the scoped owner answer.

**Project-instruction loading:** the owner first preferred ignoring edits until
explicit reload, then deferred exact loading/reload behavior to the simplest
implementation once the trade-off is concrete. Reload remains a simple candidate,
not a newly mandated per-chat feature or fixed scope. No watcher, live-loading
subsystem or frozen-forever session policy was approved. Ordinary prefix stability,
readable originals, deliberate context changes and current permission enforcement
remain distinct constraints; see [discovery design](discovery-design.md).

Pie freezes its native catalog and appends recovered tool descriptions, routing
calls through a fixed wrapper; see `docs/plans/IMMUTABLE-MODEL-CONTEXT.md` in Pie.
That is evidence of a working design path, not a requirement to copy the wrapper
or proof that all providers require it. Claude now documents beta
[mid-conversation tool definitions](https://platform.claude.com/docs/en/build-with-claude/mid-conversation-system-messages)
that can append tools without rewriting the earlier prefix, subject to provider
restrictions. This is documented capability, not a qualified Urd integration.

Shared LLM interfaces and optional loop libraries must be evaluated for stable
request construction, dynamic discovery and lossless handling of necessary
provider-specific content. A common interface must not erase these controls.
Check actual serialized request sequences before claiming compatibility; real
cache reuse needs provider evidence. The later interface and exposure decisions
below do not qualify every route. Cached descriptions must not override current
execution permissions.

**Follow-up alignment (2026-11-03):** Changing early tool definitions generally
loses prefix reuse across the later conversation, not necessarily the earlier
unchanged prefix or the old cache entry itself. Urd-specific savings remain
unmeasured. Continue dynamic tool discovery design and use its requirements to
inform LLM-layer selection.

**Owner alignment (2026-11-04): qualified native additions, otherwise an initial
stable wrapper.** Where the provider **and adapter** support qualified native
appended definitions, use them and omit the invocation wrapper from the initial
catalog. Otherwise include a stable wrapper from the start and disclose recovered
tools through appended context. Ordinary tool-list updates remain an alternative,
**not the selected fallback**. Initially selected native/core tools need not all
be wrapped. Both paths retain AI pruning/protected core entries and the same
current-permission execution path; preserve outer call and resolved tool identities.

This supersedes the earlier open fallback comparison, not the qualification gates.
Wrapper reliability, native-provider acceptance and cache savings remain unmeasured;
no generic discovery framework or particular beta adapter is approved. See
[execution evidence](execution-design.md) and [discovery design](discovery-design.md).
This tool-invocation wrapper is distinct from an LLM-client facade.

**Owner decision (2026-11-04): adopt `Microsoft.Extensions.AI.Abstractions` and
its `IChatClient` as Urd's shared LLM request/response interface.** This is the
chosen chat-library boundary for provider calls, not a requirement to force
provider-specific features through lossy representations. Urd may use thin
provider-specific adapters or retain native request/response data where needed.
The implementation can be reconsidered if concrete integration proves cumbersome
or a poor fit, under the general library-selection policy above. The researched
package version is not locked.

This interface decision does **not** select the full `Microsoft.Extensions.AI`
package, `FunctionInvokingChatClient`, provider-specific SDKs/adapters or
authentication flows. The separate provisional loop direction and exposure policy
are recorded here; neither follows automatically from `IChatClient`. The
[discovery design](discovery-design.md) records adapter/restart-representation gaps;
address them without silently broadening the interface selection.

### Keep original chat history until the session closes

**Decision:** Original messages remain readable while a session is open, even
after older conversation has been summarized for the AI. Context compaction
changes what the LLM works from; it does not erase the user's readable history.

These are different views of the session, not a requirement to duplicate every
message. Opening or switching a tab must not require loading the entire original
history; older content can be fetched as needed. This requirement informs future
storage/read-path comparisons without selecting a data engine.

An explicit edit to an earlier prompt still replaces the later conversation as
already agreed. At closure, the small-usage-summary retention policy applies;
compaction does not create a separate permanent archive.

### Keep tool input/output inspection on hover

**Decision:** Hovering a tool call to see its input and output is sufficient for
now. Keep that straightforward interaction; no additional inspection screen or
separate debugging feature has been requested.

The reference is Pie's existing hover interaction. Do not interpret this as
approval for a new capture/analytics system, or as a decision to remove useful
information from the existing view. Exact capture and representation mechanics
remain implementation questions; there is no need to make the owner decide them
through competing technical labels for this same interaction.

Finished bounded helpers also keep inspectable messages and tool calls until
the containing chat closes, rather than retaining only their final report.
This is useful baseline inspection, not another feature requiring confirmation.
Load child detail when requested instead of copying full nested histories into
ordinary tab updates. No close policy for independently delegated sessions is selected;
explicit history edits still replace the removed conversation as agreed above.

### Keep both website automation and desktop control

**Decision:** Keep both capabilities; they serve different jobs.

- Website automation can operate and inspect pages in a separate browser without
  taking over the user's mouse.
- Desktop control can operate applications, browser controls outside the page,
  file dialogs and other Windows UI that website automation cannot reach.

This retains useful outcomes, not Pie's specific libraries, packaging or process
adapters. Their dependencies and implementation cost still need review. Preserve
agreement with the user before visible desktop interaction unless the request
already includes it; retaining the feature is not blanket permission to use it.

### Scheduled follow-ups survive restart and run automatically

**Decision:** Remember scheduled follow-ups across backend restarts and run them
automatically when due, without requiring the user to resume them manually.
Preserve their intended deadlines; a follow-up that became due while the backend
was stopped can run after it returns. No follow-up is dispatched while the
backend is off.

This applies to sessions that are still open. A follow-up targeting a closed
session must be cancelled/discarded rather than reopening that session. Do not
copy Pie's ability to restore a closed timer target after restart.

This is an explicit future request, such as checking a build later, not permission
to blindly replay unfinished commands or duplicate a delivery whose outcome is
uncertain. Recovery must distinguish a due request known never to have been
dispatched from an already-admitted input or ambiguous effect. Admit a due request
once through normal session admission; if its input is already committed, recover
that input rather than creating another. If dispatch may have occurred but its
result is missing, preserve uncertainty and never automatically replay the effect.
Correlating the due registration with input admission in one transaction where
possible can close a local duplicate-delivery window, not guarantee exactly-once
effects. Delivery/recovery mechanics remain to be designed. Approval covers
delayed follow-ups, not automatic inheritance of Pie's broader combinations of
timer, user-input, session-finished and command-polling conditions.

## Working hypotheses, not settled commitments

### C#/.NET still needs resource and local-build evidence

The backend language is settled above. Low harness CPU/memory cost, installation,
library reuse and maintenance remain requirements. Source-bundled customisation
must work on users' own machines; prebuilt-release convenience does not establish
that the source-build workflow is acceptable. The accepted
[source-distribution direction](product-direction.md#bundle-source-with-published-builds)
requires matching editable source and build instructions with distributable builds,
including modified source in custom packages. It does not require repackaging every compile
or settle public packaging, SDK/cache bundling or activation for future installed releases.

Earlier language shortlists are superseded; no language stereotype establishes
resource superiority. Tiny Go/C# feasibility probes did not measure product
resources, maintenance, provider integration, source builds or portability. Further
qualification should focus on the selected C#/.NET backend.

<a id="provisional-direction-a-narrow-urd-owned-modeltool-cycle"></a>

### Provisional direction: a narrow Urd-owned LLM/tool cycle

**Owner alignment (2026-11-04):** Prefer a small Urd-owned cycle over `IChatClient`
rather than adding full MEAI for `FunctionInvokingChatClient` now. In the bounded
comparison the library saved only **20 owned probe lines**; the owner considered
that insufficient reason for the dependency. This is **not a production LOC or
maintenance estimate**. Reconsider if real integration recreates substantial
library machinery; reuse focused libraries and Abstractions helpers where useful.

[Execution design](execution-design.md) now also exercises the real Responses
adapter + terminal guard + Urd loop + harmless tool through SQLite reload and
continuation. This closes the bounded local composition gap using a **whole-history
test envelope**, not the actual session/message-row owner. Process-kill recovery,
production streaming/cancellation and live-provider acceptance remain unqualified.
Positive provider-terminal evidence must precede tool dispatch; complete-looking
arguments, HTTP success or stream EOF alone are insufficient. Persistence/native-item
handling remains Urd-owned.

Use one execution path for both session kinds, not per-provider/session-type loop
subclasses. This provisional direction is not a final API or scaffold approval.
Earlier research's mandatory-custom-loop assumption was an assistant inference;
current direction follows comparison and owner preference, not “first-party” alone.
No Pi or complete Codex/Copilot agent runtime is introduced; package pins and
provider integrations remain separate qualifications.

### Begin with one backend process unless evidence justifies separation

A single process for the server and agent execution is the current working
default, **not a locked architecture decision**. It could remove routine
coordinator/worker IPC and cross-process ownership machinery. Ordinary
provider/tool failures must still be contained to their operation; a fatal
process failure would interrupt all active sessions. The owner accepts that shared
fatal-failure risk rather than requiring complex isolation/recovery machinery.
This accepts a trade-off, not the process topology itself.

Revisit the boundary when actual isolation, blocking work or performance needs
justify it. External commands and selected integrations can still run in their
own processes. Keeping the option open is not a reason to implement both
execution models or add speculative process-abstraction layers now.

A disposable launcher check established basic exclusive-owner and attachment
mechanics on Windows/NTFS only. macOS/Linux locking is **not qualified**: the
inspected .NET 10 Unix implementation maps `FileShare.None` to advisory `flock`,
and unsupported or disabled locking cannot be treated as exclusion. Successful
open alone is not portable proof of a single owner. Qualify the actual target
runtime and filesystem before relying on this lease; packaged daemon lifetime,
authentication and shutdown policy also remain open.

### Session structure and communication: owner-reviewed working sketch

**Alignment (2026-11-04), not frozen APIs:** the owner roughly accepted a small
shared session hierarchy and explicitly selected `PrimarySession` after rejecting
`ChatSession`/`ConversationSession`. `SubagentSession` was considered clear;
`SessionBase` or visibly explicit base naming was preferred. The working sketch is:

```text
abstract SessionBase
├── PrimarySession       ongoing
└── SubagentSession      bounded task → result
```

Both share core execution/history rules without separate engines. A composed
`SessionExecution` represents temporary active work; its name/API and exact base
scope remain provisional. Titles, compaction and pruning use shared LLM I/O,
not additional full-session subtypes. [Session design](session-design.md) owns the
responsibility/lifetime walkthrough and acceptance proposals. It separates durable
session history, live execution and client presentation; finished work, explicit task
results and final closure are not interchangeable.
[Disposable flow tests](session-design.md#7-disposable-session-flow-qualification)
exercise guarded admission/Stop, edit/close and an earlier assignment-record prototype,
including owned-child exit/reopen. That historical prototype does not select durable
assignments or validate the hierarchy, bounded-child lifecycle, HTTP/client integration
or composition with the native execution fixture. Independently delegated PrimarySessions
are not selected; bounded delegation follows [agent communication](agent-communication-design.md#one-bounded-task-owns-its-child-until-final-completion).

**Relationships and closure:** bounded children are owned by their invocation; a
final result completes the call and child addressability, while the transcript remains
inspectable. No independently delegated PrimarySession, creator-cleanup or assignment-worker
policy is selected. The current `ask_agent` surface addresses an agent by immutable title
(or the `parent` relationship alias); GUIDs remain internal storage keys. Placeholder
titles are not addressable. See [agent communication](agent-communication-design.md#addressing).

Older grouping/detachment sketches are not selected. The revisable
[`Urd.Server → Urd.Core` boundary](session-design.md#5-coreserver-project-boundary--selected-revisable)
remains: Core owns session/execution/storage logic without ASP.NET; Server owns hosting,
HTTP entrypoints and composition. Fine file/folder layout and exact APIs remain
unapproved, and the coarse example does not authorize production scaffolding.

**Recovery review — delegated simplicity, not an owner-selected interface:** after
unclear examples, the owner said “whatever is simplest”. The revisable working
recommendation is to retain an uncertain effect as unknown, never automatically
replay it, and allow a fresh instruction once old owned work has actually stopped.
Do not add a reconciliation-only chat lock or wizard. This was not separately
confirmed by the owner; exact controls remain implementation work. Stop/settlement,
stale-write fences and reconciliation of ambiguous Send receipts still apply.
A new instruction does not prove the old effect succeeded or authorize repeating it.

**First-checkpoint sequencing remains engineering planning.** The owner did not
approve the proposed idle-only Send restriction for the fake-LLM checkpoint;
normal-use steering and follow-up input remain retained. Do not turn that test-stage
detail into another owner questionnaire or a product feature cut. Choose the bounded
checkpoint within a concrete, structurally aligned implementation plan, not by
promoting the draft or fixtures into implementation permission. See
[the scoped review](session-design.md#8-resumed-inputrecovery-review--2026-11-05).

<a id="model-call-reuse-and-composition-design-alignment"></a>

### LLM-call reuse and composition: design alignment

**Alignment recorded 2026-11-03:** Reuse common LLM-request mechanics for agent
work and auxiliary LLM calls such as title generation and compaction. Prefer
composition: title generation uses LLM I/O rather than inheriting from it.
**Follow-up alignment (2026-11-04):** use the configured request-only `IChatClient`
directly for shared execution and auxiliary operations where it fits. The owner
accepted this after rejecting an unclear `ModelRequestExecutor` name; no mandatory
`ModelClient` facade replaces it. Thin provider adapters can implement the selected
interface as needed. `TitleGenerator` and `HistoryCompactor` remain working operation
names; the pruning operation now has the selected name `StartingResourcePruner`
([naming decisions](pruning-plan.md#naming-decisions)). These do not establish approved
APIs or full session types. The later title-failure decision below supersedes the
earlier first-prompt-excerpt fallback proposal.

**Owner extension (2026-11-15):** title generation joins the parallel prepass alongside
pruning. It receives the user prompt, may independently explore with `read`/`bash`, and
emits a session title with a strict maximum of **25 characters including spaces**.
It defaults to the configured
`small` bucket with its own provider/model override, using the same preference semantics
as pruning. Tool-capable title generation needs the shared turn mechanics, not just a
request-only call. Title generation runs only after the first message of a session,
never on subsequent messages, post-compaction continuation or reopen/restart. Once
pruning has settled safely, unfinished title work does not delay the main agent; it
publishes separately through guarded metadata updates and remains owned cancellable
work. Invalid title output allows one corrective response; if still invalid or generation
fails, use the first user prompt truncated to 25 characters (superseding the earlier
unchanged-placeholder decision), without blocking the main agent or
retrying on a later message. Duplicate titles receive the lowest available ` (n)` suffix
within the 25-character maximum. Placeholder titles are not addressable; once final, the
immutable title is the model-facing address and GUIDs remain internal storage keys. See
[agent communication](agent-communication-design.md#addressing). Urd has no manual
session-naming flow, and this feature does not add one; the
[prepass plan](pruning-plan.md#parallel-title-generation) owns title integration details.
This expands the design scope, not implementation approval.

Keep LLM invocation, the LLM/tool execution cycle and session state/lifetime
as distinct responsibilities. This does not require three framework layers or
make every auxiliary call a session. Reuse error/retry/fallback mechanisms while
keeping operation-specific policies explicit: title-generation failure is tolerable
because the first-prompt fallback produces a final title, failed compaction must preserve
usable context, and delegated fallback approval
must not silently apply to a user's selected chat LLM. Cancellation should not
be swallowed as a missing title; request retries must not replay completed tools.

Design only enough class structure to establish responsibilities, state ownership,
lifetimes and important failure behaviour. Use concrete flows to test the design
before specifying every method, interface or subclass. Prefer focused libraries
and .NET facilities for routine mechanics rather than recreating them beneath
custom wrappers. A small class with one useful operation can be sufficient.

Shared client use does not mean a process-wide serial executor or shared mutable
request state. Provider fidelity, caller-specific retry/fallback policy and
cancellation still need qualification. Request-only auxiliary calls such as compaction
do not acquire the tool loop. Pruning and title generation permit `read`/`bash`
exploration; the [structural proposal](pruning-plan.md#high-level-structure-proposal)
therefore reuses tool-turn execution without making either operation a full session type.
[Execution design](execution-design.md) records evidence and remaining gates; provider
integrations remain separately qualified.

### Provider-specific context choices

**Owner alignment (2026-11-08):** For now, prefer the standard/lower-context
option where a provider documents distinct choices; do not automatically opt into
extended context. Leave room for a later low/high-context selector, but do not add
unused request fields or infer modes from model names. This does not authorize
silently trimming history, imposing a guessed token cap or adding Copilot support.

Keep advertised model limits, selectable provider modes, Urd's context budget and
usage-based pricing separate. A larger available window does not by itself mean a
more expensive request; lower-context speed/cost advantages are provider-specific,
not guarantees. Future supported context or processing settings belong in the
immutable request selection and its exact-retry/active-execution checks, with
explicit adapter mappings rather than an unrestricted options bag. Their UI and
implementation remain deferred; the first chat selection uses connection binding,
model and reasoning effort, fixed while the execution is working.

[Copilot documents default and 1M context choices](https://docs.github.com/en/copilot/reference/ai-models/supported-models#models-with-extended-capabilities),
including newer GPT-5.6 Luna/GPT-6 offerings. Its
[pricing thresholds](https://docs.github.com/en/copilot/reference/copilot-billing/models-and-pricing#pricing-tables)
and OpenAI's [context-length and processing prices](https://developers.openai.com/api/docs/pricing)
are distinct from evidence of a portable request parameter. Specific hardware
selection and exact future request mappings have not been qualified for Urd.

### Image attachments: files with stored references

**Direction (2026-11-04):** Keep retained image bytes as files in Urd's managed
attachment directory, with references and metadata in persisted message records.
Prefer stable attachment identities mapped to relative paths rather than absolute
paths scattered through history. Retained attachments should not depend on an
original external file remaining in place. Resolve references when serving the UI,
building provider requests or supplying paths to tools; a local path alone does
not expose image content to a remote LLM. Clean up files only when retained
references no longer need them, including references from other sessions. The transcript database itself is
selected in the storage section below; a general large-artifact policy beyond
attachments is not selected.

### Session storage: shared SQLite

**Decision (2026-11-04):** Use **one shared SQLite database** as the store for
transcripts and session metadata. Durable assignment/result records are not selected;
bounded subagent results return through their owning invocation. See
[agent communication](agent-communication-design.md#one-bounded-task-owns-its-child-until-final-completion).
The working layout is message rows with a derived bounded-preview metadata table (the harness
family-1 shape); large image/binary artifacts remain files with stored
references per the attachment direction above, not blobs in the database.
Default durability remains WAL with `synchronous=NORMAL` as the working setting.
**Clarification of the existing process-crash contract, not a new owner requirement:**
database transactions whose commits have returned survive process crash/reopen;
live output not yet committed can be lost. This distinguishes saved database state
from provisional progress rather than promising preservation of every streamed token.
System crash or power loss is outside that guarantee: see
[SQLite's synchronous documentation](https://www.sqlite.org/pragma.html#pragma_synchronous).
No per-token fsync, numerical loss budget, attachment-file atomicity or exactly-once
external effects follow; these words do not qualify every failure mode.

**Workload and guarantees.** The store must serve click-to-visible newest-window
reads, paged navigation, LLM-context range reads, incremental appends and
per-batch streaming writes, suffix-replacing edits, final-closure deletion and
many-session fan-out — under a single backend process. For the process-crash/reopen
boundary above, committed database state reopens intact: a transactional record is
absent or complete, never partially applied. Live delivery alone is not a commit acknowledgement.
Edits replace history only and never roll back external effects; recovery does
not invent, reorder or duplicate records. A missing acknowledgement does not
prove that a transaction failed or that retrying it is safe.

**Selection rationale.** In a synthetic Windows store-operation probe, bounded
recent reads were both sub-millisecond: per-session JSONL measured 0.17 ms and
SQLite 0.07 ms median for 210 identities with short histories. The differentiator
was the extra file coordination work, not read speed: message-plus-summary append
measured 1.91 ms for files versus 0.23 ms for SQLite; the historical prototype's
assignment-record update 1.59 versus 0.13 ms; suffix edit 3.42 versus 0.63 ms;
and reopen/list/recent-read 42.98 versus 1.22 ms. The file prototype rewrote shared metadata and reconciled session tails
on reopen; it was not an optimized lower bound. These measurements explain the
choice of one transactional store over custom cross-file coordination, not a
production performance claim or click-to-visible UI comparison.

A primary transcript layout split between SQLite metadata and ordinary payload
files would add two-store atomicity risk; managed attachment bytes remain files
under the separate reference policy above. Per-session databases would also
separate session changes from shared coordination records. Urd keeps a narrow
first-party storage owner rather than an ORM, event-sourcing platform or
interchangeable-backend framework.

**Consequences and revisit conditions.** Large-result reads may justify changing
rows to content blocks within SQLite; the engine choice is not reopened for that
alone. WAL growth/checkpointing, vacuum or cleanup costs at representative large
histories, and sustained concurrent-writer behavior remain unqualified. A reduced
adapter check passed two independent writer connections appending 100 records
each, but it did not measure sustained contention, fairness, multiple backend
processes or live-agent capacity. Revisit the engine only if actual workloads show
pathological WAL/cleanup cost or a concurrent-writer failure; do not treat the
reduced check as production qualification. Schema, driver pinning and process
placement remain ordinary design work.

The reduced adapter's later validation also exercised one writer with two readers
and injected process exits around transactions. Its corrected preview path passed
bounded snapshot, empty-message and Unicode checks, while separate `PageOlder` /
`ReadRange` snapshot races remained in that experimental contract. None of this
promotes the adapter to the production domain model or qualifies power loss,
attachment cleanup, sustained contention or end-to-end UI latency.

## Feature discovery: first pass

These observations describe inspected Pie source, not agreed Urd scope or proof
of live usage. Paths below are relative to the Pie checkout identified in the
reference section. This is not yet a complete dependency or lifecycle audit.

| Capability found in Pie | Data and responsibility worth reviewing for Urd |
| --- | --- |
| Compose, submit while busy, edit pending/earlier messages, interrupt | Conversation changes, queued input, drafts and pending attachments have different lifetimes today. Composer drafts/attachments are host runtime state; do not automatically copy that ownership into multi-client Urd. |
| Questions and attention | Inline `ask_user` cards, prompt responses, waiting markers, sounds and window attention. Pending prompts are live state today; decide the useful offscreen-agent experience before designing its transport. |
| Session organization | Tabs, pins/groups, snooze and restore, manual titles and optional LLM-generated titles. Snooze hides an idle chat and restores its tab later; it does not pause running work. These are separate conveniences, not one indivisible session-management feature. |
| Transcript and execution inspection | Paged history, expandable tool inputs/results, lazy child details and LLM-produced/LLM-received inspection. Exact execution detail can have very different size and retention needs from the visible conversation. |
| Guidance and discovery | Context documents, append guidance, named agents/roles and skills; main/child composition and resource precedence. Separate authored resources from the live prompt assembled from them. |
| Provider accounts and LLM access | API keys, supported subscription logins and local/OpenAI-compatible endpoints are distinct access needs. Much provider/auth behavior comes from `pi-ai`, behind Pie-owned management interfaces; removing Pi includes replacing those seams. API protocol families are not the same thing as login methods. Provider coverage and replacement libraries remain to be reviewed. |
| Tool/skill selection | The owner confirms successful use and explicitly retains AI-based catalog pruning with protected core entries. Checked-in defaults are not usage evidence. Pie's recovery discloses hidden tools for a wrapper rather than mutating the frozen native catalog; that implementation constraint is not automatically Urd's. |
| Result reduction and history compaction | Deterministic output rewriting with raw recall is distinct from catalog selection and from summarizing old conversation. Result reduction is enabled in checked-in defaults and excludes `read`; the mechanisms have different data and fidelity needs. |
| Files, shell, web, MCP, browser and desktop tools | Different dependency and effect boundaries: Pi-supplied core tools, Pie's warm-shell override/fallback, managed web/MCP packages, browser automation and Windows desktop integration. Dropping Pi does not make these integrations free. |
| Delegation, coordination and deferred work | Bounded subagents use the shared agent execution; independently delegated sessions are not selected. Request/reply is selected, including sparse coordination between primary agents. Direct sibling messages, broadcasts, agent-wide discovery, shared task boards/resource coordination and durable wakeups are not selected requirements. |
| Cost and performance visibility | Session usage/estimated cost and speed indicators, plus aggregate charts. An estimate is not necessarily an invoice; incomplete observations must not silently become zero. |
| Historical analytics and queries | Automatic fresh capture includes provider settlements, executions, tools/file facets, activity spans and capability/feature observations, with separately addressed detail. Agent queries extend well beyond the small UI counters. Urd's agreed post-closure scope is much smaller: compact usage summaries, not detailed history. |
| Privacy, retention and deletion | Pie's private-session close deletes associated history/analytics; normal closure/expiry includes a separate gated policy. Source implementation is not proof that the gate is active, and neither policy has been selected for Urd. |

Pie's LLM-exchange inspector concerns a tool call: provider-normalized name
and arguments before execution, and the final tool content confirmed consumed
by a successful provider response. It is not an original-HTTP-byte capture or a
complete LLM-request log. Keep this session-debugging capability distinct from
historical analytics and from ordinary formatted tool cards when reviewing value.

### Analytics investigation: observed value and limits

A separate read-only investigation examined the owner's canonical Pie analytics,
followed by independent review and a small local diagnostic check. Aggregate
figures came from one snapshot of a multi-week dataset; missing usage/outcomes
and unclassified test/development activity limit the conclusions.

- Counts of tool outcomes, LLM calls by purpose and measured retry waits gave
  leads for investigating failures, delegated workload and pauses. They did not
  establish waste, LLM quality, successful task delivery or a concrete fix.
- File-change counts represented attempted, unverified edits. Queried pruning
  and initial-context observations lacked size-effect measurements; they did
  not establish whether those features helped. That is missing evidence, not
  proof that the features are useless.
- A deliberately small sample of 12 retained failed shell-command results was
  checked. Local text-pattern classification found a few ordinary file/permission
  diagnostics, but established no root cause or justified improvement. It was not
  a representative sample or an evaluation of every rich-detail use.

**Outcome:** The owner chose small usage summaries after closure, without
retaining conversations or full tool outputs. This investigation did not
demonstrate a need to inherit Pie's broad file/activity tracking, permanent
detailed payloads or general historical-query machinery. That is not proof that
all richer analysis is useless. Keep open-session tool inspection separate; no
data engine or detailed capture protocol is selected by these findings.

The report, queries and sanitized evidence remain in the owned local investigation
directory `%TEMP%\urd-analytics-investigation-jLnBHj\`; private runtime data and
raw tool bodies have not been copied into this repository. These are bounded
research observations, not production acceptance or a full analytics value audit.

### Source anchors

- Interaction and inspection: `application/lib/protocol/webview.ts`,
  `application/frontend/composer/`, `application/frontend/transcript/`,
  `application/frontend/session-tabs/`,
  `application/backend/composition/completion-attention.ts`, and
  `docs/contracts/STATE_CONTRACT.md`.
- Questions, titles and deferred work: `harness/tools/ask-user/`,
  `docs/contracts/SESSION-TITLES.md`, `docs/contracts/DEFERRED-TRIGGERS.md`, and
  `docs/contracts/AGENT-SESSION-CONTROL.md`.
- Guidance/tools: `harness/agent-instructions/README.md`,
  `harness/tools/README.md`, `harness/tools/catalog/index.ts`,
  `harness/tools/warm-bash/README.md`, and
  `harness/tools/package-integrations/web-access/README.md`,
  `docs/operations/PLAYWRIGHT.md`, and `docs/operations/COMPUTER-USE.md`.
- Provider/auth boundaries: `harness/model-providers/management/auth-port.ts`,
  `harness/model-providers/management/pi-auth.ts`,
  `harness/model-providers/management/contracts.ts`, `models.yaml`, and
  `harness/pi/packages/ai/src/utils/oauth/index.ts`.
- Context controls: `harness/tool-and-skill-selection/README.md`,
  `harness/tool-and-skill-selection/settings/config.ts`,
  `harness/tool-and-skill-selection/lifecycle/register.ts`,
  `harness/agent-instructions/skill-selection/skill-policy.ts`,
  `harness/tools/selection/tool-policy.ts`,
  `harness/tools/invoke-tool/recovery.ts`,
  `harness/tools/result-processing/README.md`, and `settings.defaults.json`.
- Analytics: `docs/contracts/ANALYTICS_IMPLEMENTATION_CONTRACT.md`,
  `harness/agent-instructions/skills/query-analytics/SKILL.md`,
  `application/frontend/analytics/`, and
  `application/backend/analytics-views/`.

### Consequences for the review, not implementation decisions

- Do not infer a feature is unused because it is optional or disabled by default.
  Ask about the outcome the owner values after establishing what the source does.
- Separate capability from machinery. Useful historical queries do not require
  copying Pie's recorder/helper/process topology; useful shell execution does
  not automatically require its warm pool and SDK fallback.
- Keep the three context controls distinct. AI-based catalog pruning is now
  explicitly retained; simplify its implementation without silently replacing it
  with discovery alone or conflating it with result reduction and compaction.
- Inspect actual feature data needs before selecting storage: prompts/drafts,
  assignments, raw LLM/tool detail, historical accounting and private deletion
  do not all have the same owner or lifetime.
- Provider adapters/admission, startup/delivery, full cross-client lifecycles and
  detailed data volumes remain incomplete discovery areas.

## Reference observations

Initial inspection used Pie commit
`cc82abb0f317f31341d3a6f12aa1545f6be1fbea`; this identifies evidence, not a frozen
parity target. Relevant paths are in the **Pie repository**, not Urd:

- `docs/architecture/ARCHITECTURE.md`: current runtime/process responsibilities,
  state flow, dependency ownership, storage and delivery.
- `docs/contracts/STATE_CONTRACT.md`: client/session authority, synchronization,
  LLM selection and recovery guarantees.
- `docs/contracts/AGENT-SESSION-CONTROL.md`: session coordination semantics.
- `harness/agent-instructions/README.md` and `harness/tools/README.md`: guidance
  and tool responsibilities.
- `harness/tool-and-skill-selection/README.md` and
  `docs/contracts/TOOL-RESULT-PRUNING.md`: distinct context-management mechanisms.

Plans and implementation details require checking against current source and
qualification status. A Pie implementation constraint is not automatically an
Urd requirement.
