---
name: customize-urd
description: "Use when the user wants to change Urd itself, rebuild their copy, try a staged build, or package their edits. Not for ordinary work on another project in Urd."
---

# Customize Urd

## Find the copy the user means

The chat's working directory may be an unrelated project. Check the user-named folder or current project first. A Urd source root contains `source/Urd.slnx`, `source/ui/package.json`, `scripts/build.sh` and `scripts/package.mjs`. For a portable or installed copy, this skill may be loaded from `<root>/app/skills/` or `<root>/custom/app/skills/`; check the root markers, don't assume every skill path identifies a release. If multiple copies fit or no root is clear, ask which one to change. Don't search the user's drive or change their default working directory.

Paths below are relative to that **source root**. Read its `AGENTS.md` and applicable instructions. Edit authored files: `source/ui/` for the browser UI, `source/backend/` for agent behavior, `source/hosting/` for the server and Windows launcher, and `source/vscode/` for the Windows sidebar that displays the same browser UI. Do not patch `app/`, `custom/`, `staged/` or generated bundles. A quick visible trial is a title change in `source/ui/index.html`.

Check `git status --short` if the copy has a repository. Preserve local edits. In new packages the `urd-base` tag marks the shipped source; no remote or commit is needed to build. For a trial that must leave this copy untouched, extract a clean private release or export the desired committed revision with `git archive` into a fresh writable folder. An archive of a commit omits uncommitted edits. Never recursively copy an installation or use its `data/` for testing. See `docs/releases/customization.md` for recovery or carrying changes to another release.

## Choose the smallest useful check

Use the project's targeted checks for the change (`docs/development/ui.md` or `docs/development/backend.md`). Staging and packaging are different outcomes; neither requires restarting Urd.

Run from the intended checkout or pass `--source <directory>`. Use `urd` from a fresh terminal after normal portable launch, or the trusted copy's `app/Urd.Server --cli` (`app\Urd.Server.exe --cli` on Windows). Do not launch a normal profile just to register the CLI.

- `urd build` stages the current editable source without activating it. Windows x64 writes `staged/` with matching source in `staged/snapshot/`. Linux x64 and Apple Silicon macOS write a new runnable folder under `builds/`.
- `urd package` builds Windows x64 ZIP and Linux x64 and Apple Silicon macOS tarballs from one **clean local Git commit**, not a stage. Use `--target win-x64`, `--target linux-x64` or `--target osx-arm64` for one. No remote or prior build is needed. If the checkout is dirty, stop and agree what to commit; never silently discard edits. Outputs include editable source, `SHA256SUMS` and `REVISION` under `packages/<version-or-dev-hash>/`. Existing sets are not replaced. Packaging does not sign, install or publish.

Windows builds and packages bundle the sidebar at `app/vscode/urd.vsix` without installing it. Test sidebar edits with disposable VS Code user-data **and** extensions directories, not the user's editor profile.

The shipped scripts resolve the exact SDK, Node and npm pins. Missing or different system versions are normal: a cold run downloads tools into a per-user cache and restores dependencies. Don't install global tools or change the pins. If the user requires offline work or no writes to ordinary caches, settle that constraint before starting; for a disposable trial keep tool, package and temporary caches outside the captured source.

For a long build, report the last observed phase, not a guess; wait for the exit code. On failure, identify the first failing step and error rather than retrying the entire build blindly. On success, use the **path printed by this run**. Check the changed behavior or artifact: for a packaged title edit, read both `source/ui/index.html` and `app/wwwroot/index.html` inside the archive. For a handoff, check archive integrity and give the path and SHA-256. An archive check is not a launch test.

For a headless Linux trial, run `./Start.sh --no-open --isolated-profile` as an ordinary user **from the newly built or extracted folder** and open the printed loopback address. Normal launches from every copy share the OS per-user profile and ignore copy-local `data/`; extraction alone is not isolation. Each isolated-profile invocation creates a fresh temporary profile. Use an explicit temporary `--data-root` when the caller must own or reuse that directory. Opening the UI checks the server; it doesn't exercise chat-controlled Chromium. For a browser-tool change, have a chat navigate and interact with a test page using its `browser` tool. See `docs/releases/guide.md` for the Unix workflow.

## Keep activation separate

On Windows, launch `staged\Start.exe` directly. It uses the per-user OS profile by default; pass `--isolated-profile` for a fresh temporary profile or `--data-root <absolute-path>` for an explicit profile. The root `Start.exe` and any legacy `custom/` build are unchanged. Build refuses to replace a running stage or an unrecognized staged tree; see the [release guide](docs/releases/guide.md#windows-trial). Stop any other host using the chosen profile before switching builds. Don't stop the server hosting the conversation; hand those steps to the user. For tests, use an owned synthetic profile. Don't install, launch against real data, transfer or publish a package merely because the build succeeded.
