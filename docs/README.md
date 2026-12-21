# Working on Urd

Read [AGENTS.md](../AGENTS.md) for repository rules. Use [the Urd skill](../source/backend/harness/context/skills/urd/SKILL.md)
for CLI and session investigation. For a code change, start with the relevant row below,
not the entire documentation tree.

**Check the target first.** `urd --help` describes the installed CLI. `urd status --verbose`
verifies the running profile. Neither identifies the source you're editing. Run `urd test`,
`urd build` and `urd package` from the intended checkout or pass `--source <root>`.
Use owned fixtures, not the live profile, for tests and upgrade trials.

## Find the right guide

| Task | Start here | Related boundary |
| --- | --- | --- |
| Follow a message from the composer to a reply | [Trace a Send](architecture/overview.md#trace-a-send) | [Session HTTP contract](development/server.md#session-http-contract) |
| Investigate a running session | [CLI, logs and read-only SQL](development/server.md#local-cli) | [Diagnostics](development/diagnostics.md) |
| Change Send, queueing or Stop | [Input and continuation](architecture/sessions.md#input-and-continuation) | [Stop, recovery and shutdown](architecture/sessions.md#stop-recovery-and-shutdown) |
| Change model turns or a built-in tool | [Execution](architecture/execution.md) | [Tool dispatch](architecture/execution.md#tool-dispatch) · [Files and Bash](architecture/execution.md#file-and-shell-tools) |
| Connect an MCP server | [Connection and tool permissions](architecture/execution.md#mcp-connections) | [CLI setup](development/server.md#configure-a-profile) |
| Debug a web read or browser task | [Search and public web reads](architecture/execution.md#public-web-search-and-reading) | [Signed-in browser and handoff](features/browser.md) |
| Change instructions, skills, tool discovery, pruning or compaction | [Context](architecture/context.md) | [Prompt-cache behavior](features/usage.md#prompt-cache-behavior) |
| Investigate a waiting agent or missing result | [Delegation and questions](architecture/sessions.md#bounded-delegation) | [Agent regression checks](development/testing.md#agent-behavior-regressions) · [CLI inspection](development/server.md#read-only-sql) |
| Add or debug a provider | [Connections, authentication and models](features/providers.md) | [Request lifetimes, retries and pauses](architecture/provider-resilience.md) |
| Investigate cost, tokens or cache reuse | [Usage and pricing](features/usage.md) | [Provider qualification](features/providers.md#qualification-and-open-gates) |
| Change SQLite or protected credentials | [Backend and migrations](development/backend.md#storage-and-migration) | [Profile keys, Linux services and recovery](features/profile-secrets.md) |
| Change host behavior or the CLI | [Server, local access and routes](development/server.md) | [Launchers and activation](releases/guide.md#profiles-and-activation) |
| Change the workspace, settings or drafts | [UI development](development/ui.md) | [Where to save state](development/ui.md#where-to-save-state) |
| Change history display or scrolling | [Transcript behavior](features/transcript.md) | [Projection, watches and viewport](architecture/transcript.md) |
| Compare UI alternatives | [UI fixtures and design studies](mockups/README.md) | [Conversation polish](mockups/conversation-polish/README.md) |

## Verify and deliver

- [Choose checks by change](development/testing.md#verification) · [Focused .NET tests](development/backend.md#prerequisite-and-commands) · [UI and Chromium](development/ui.md#toolchain-and-checks)
- [Review a change](development/testing.md#code-shape-and-review) · [Test budget](development/testing.md#test-scope-and-budget) · [Pre-commit checks](development/backend.md#local-secret-checks)
- [Build and run an isolated trial](releases/guide.md) · [Supervised switches and rollback limits](releases/guide.md#build-management-and-hot-swap) · [Carry edits forward](releases/customization.md)
- [Package a commit](releases/guide.md#build-a-maintainer-release-set) · [Native qualification](releases/guide.md#release-qualification-gates) · [VS Code distribution](releases/guide.md#vs-code-distribution)

## Maintain these docs

Keep a contract in one guide and link to it from callers. Update that guide with the change.
Name the source entry points and the checks that prove the behavior. Distinguish current
behavior from proposals and unverified targets. Preserve active decisions and open risks;
leave superseded plans, completed audits and run-by-run evidence in Git history. Mockups
are comparisons, not approval to implement a feature. Prefer a section over a new file;
use lowercase-kebab-case filenames except for `README.md`.
