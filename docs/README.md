# Documentation

## Architecture

- [Overview](architecture/overview.md): product direction, system boundaries and governing decisions.
- [Sessions](architecture/sessions.md): lifetime, input, Stop, delegation and agent communication.
- [Execution](architecture/execution.md): model requests, tools, process ownership, MCP and web access.
- [Provider resilience and pause/resume](architecture/provider-resilience.md): agreed design and delivery plan.
- [Context](architecture/context.md): instruction discovery, pruning, starting context and compaction.
- [Transcript](architecture/transcript.md): replacement architecture, performance targets and delivery phases.

## Development

- [Backend](development/backend.md): SDK, storage, source navigation and local commands.
- [Server](development/server.md): hosting, data ownership, HTTP and event contracts.
- [UI](development/ui.md): shared browser workspace, toolchain and interaction behavior.
- [Testing](development/testing.md): local verification, coverage boundaries and code-shape rules.
- [Architecture audit](development/architecture-audit.md): source traces and owner decisions, including the CLI.
- [Implementation plan](development/implementation-plan.md): delivery order, dependencies and verification gates.
- [Error handling and diagnostics](development/error-handling-plan.md): working decisions, open questions and acceptance cases.
- [Provider integration](development/provider-integration.md): working comparison of provider libraries, account discovery, model metadata and streaming transports.

## Features

- [Providers](features/providers.md): connections, credentials, model selection and qualification.
- [Usage](features/usage.md): API-equivalent accounting, prompt-cache semantics and measurement limits.
- [Browser automation](features/browser.md): agent-owned pages, shared sign-ins and user handoff.
- [Transcript](features/transcript.md): rendering, navigation, resource bounds and remaining qualification.

## Releases

- [Release guide](releases/guide.md): building, packaging, isolated trials, installation and release gates.
- [VS Code distribution](releases/guide.md#vs-code-distribution): Marketplace packaging decision and preview gates.
- [Customization](releases/customization.md): shipped source, local changes and carrying edits to a newer release.

Visual proposals and their assets live together under [mockups](mockups/). See the
[conversation polish plan](mockups/conversation-polish/README.md) for the next design case
and comparison screenshots. A mockup is not implementation approval or evidence that the
feature is delivered.

## Maintaining these docs

Each topic has one owning guide. Keep current behavior, decisions that still govern work,
and unresolved work or qualification gates there. Link to the owner instead of copying its
contract into another guide. Distinguish requirements, delivered behavior and evidence.

Fold small research and qualification notes into their topic. Keep dated evidence only when
an active decision needs it; superseded plans and completed checkpoint logs belong in Git
history, not an archive directory. Prefer a section in an existing guide over a new file.
Use lowercase-kebab-case filenames, except the index `README.md`.
