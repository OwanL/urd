# Urd

Urd is a lightweight, first-party agent workspace, starting with software development.
It rebuilds Pie's settled product direction without depending on Pi or another complete
agent runtime. The aim is less code and coupling, not a different product for its own sake.

The C# backend owns durable sessions, provider connections and tool execution in a shared
SQLite store. An ASP.NET Core host serves the Preact workspace in the browser and Windows
VS Code sidebar. Urd is single-user and local-first: loopback is the default; optional LAN
hosting has no sign-in and belongs only on a trusted network.

## Using Urd

Chats support model selection, streaming replies, input while busy, Stop, image attachments,
inline message editing, snoozing and on-demand tool inspection. Agents can use file and shell
tools, delegate bounded work, search the web and drive browser pages. Select the globe on
the composer's upper-right edge to join an agent's browser and take over when needed.

Closing an idle chat permanently deletes its conversation and tool history. Snooze keeps it
for later; closing the browser or quitting Urd does not delete open chats. Editing a message
replaces the later conversation but does not undo tool effects. Reopening never replays work.
See the [UI guide](docs/development/ui.md) for workspace behavior and
[browser guide](docs/features/browser.md) for browser handoff.

## Command line

Run `urd --help` in a fresh terminal, or use `./app/Urd.Server --cli --help` from a
portable copy (`.\app\Urd.Server.exe --cli --help` on Windows). `urd --version` reports the
CLI executable's version offline. A normal first launch registers `urd` on PATH when needed.
Start the selected copy with `Start.sh` or `Start.exe`. Check `urd status --verbose`, then
use `urd providers`, `urd settings`, `urd mcp` and `urd onboarding` with `--help` to
[configure the running profile](docs/development/server.md#configure-a-profile) without a browser.
`urd build` stages a build without activating it; `urd package` archives a clean Git commit.

## Start here

- [Documentation](docs/README.md): the topic index.
- [Urd skill](source/backend/harness/context/skills/urd/SKILL.md): investigate sessions and tool
  calls, or edit, test, build and package Urd.
- [Build and release](docs/releases/guide.md): local builds and packages, maintainer release
  archives with `urd package`, platform targets, Windows installation and isolated trials.
- [Carry your changes forward](docs/releases/customization.md): review the shipped source
  baseline and bring local commits to a newer release.
- [Development](docs/development/backend.md): backend commands;
  [server](docs/development/server.md) and [UI](docs/development/ui.md) guides cover the host
  and workspace.
- [Providers](docs/features/providers.md): connections, credentials and model settings.
- [Architecture](docs/architecture/overview.md): product direction, boundaries and open decisions.

Build the UI before the Server when staging browser assets. Verification stays local;
see [testing](docs/development/testing.md). Do not use a user's live profile or provider account
for tests without separate authorization. Schema 36 is the durable-data baseline; newer
versions require automatic, recoverable migrations, never a reset or downgrade.

## Contributing

Follow [AGENTS.md](AGENTS.md). Keep first-party code small, readable and responsive, with
shared backend behavior across clients and source-based customization rather than an
extension platform. Tests and helpers must not exceed application source size.

**Cross-platform contract:** keep user-visible behavior the same on Windows, macOS and Linux,
including builds and hot-swaps. Use native OS plumbing only where needed to provide that shared
behavior. Cross-publishing or portable fixtures do not qualify native support; state exactly
which platforms and flows have been tested.

Settled Pie behavior is a reference, not a mandatory parity checklist. Preserve useful
capabilities; challenge complexity with evidence rather than silently cutting scope.
Research and old approval records are not permission to implement unrelated proposals.

Urd uses the [GNU AGPL v3 license](LICENSE).
