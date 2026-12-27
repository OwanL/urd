# Backend development

[Urd.Core](../../source/backend/) is an ASP.NET-free library. The [server](server.md)
composes it and owns the HTTP, event and CLI surfaces. For a change that crosses these
boundaries, start with [how a request moves through Urd](../architecture/overview.md).

## Prerequisite and commands

Run direct .NET commands **from `source/`** so SDK selection uses [global.json](../../source/global.json).
Use the exact SDK, not a change to the pin. [Build and package](../releases/guide.md)
resolve their own pinned tools; [full local verification](testing.md#verification) expects
installed dependencies. Coordinate restore and build outputs with other agents in the same checkout.

```sh
dotnet --version
dotnet restore Urd.slnx --locked-mode --disable-parallel -m:1 -nodeReuse:false
dotnet test Urd.slnx --no-restore --configuration Release --disable-build-servers -m:1 -p:UseSharedCompilation=false --filter 'FullyQualifiedName~DatabaseSchemaPauseTests'
```

Replace the example class or omit `--filter` to run the backend suite. Test projects and
fixtures live under [Urd.Backend.Tests](../../source/tests/Urd.Backend.Tests/). Use owned
temporary profiles, never personal sessions, credentials or OS keyrings.

| Check | Selection or prerequisite |
| --- | --- |
| Skip the browser-tool Chromium fixtures | `--filter 'Category!=BrowserToolLoopback'` |
| Real browser-tool loopbacks | `--filter 'Category=BrowserToolLoopback'`. A cold cache downloads pinned Chromium; set `URD_TEST_BROWSER_CACHE` to an absolute disposable directory for isolation. |
| Rendered web reads | Set `URD_TEST_LIVE_WEB=1` for `WebPageVisitorLiveTests`. The tests intercept fixture pages; they do not qualify public websites. Same cache setting as above. |
| macOS Apple silicon Bash supervisor | `UnixChatProcessesTests` exercises temporary launchd jobs, including detached descendants and abrupt host termination. No agent installation or administrator rights are needed. |
| Linux x64 Bash supervisor | `UnixChatProcessesTests` uses the managed helper by default. Set `URD_TEST_LINUX_APP` to the absolute staged `app/` from `urd build` to require the native helper. |
| [UI integration](ui.md#toolchain-and-checks) | Build the backend tests in Release first. To select isolated output, set `URD_TEST_SERVER_ASSEMBLY` to **`Urd.Backend.Tests.dll`**, not `Urd.Server.dll`. The fixture entry point uses a synthetic profile protector; it doesn't test production startup or native vaults. |

If a development server owns the usual Release files, leave it running. Add **both**
`-p:BaseOutputPath=bin/Verification/` and `'-p:DefaultItemExcludesInProjectFolder=bin/**'`
to build/test commands. The second keeps the Web SDK from recursively copying other outputs.
Normal `bin/`, `obj/` and test outputs are ignored. Restore uses the standard NuGet cache
or public feeds. A lock mismatch should fail, not upgrade packages silently.

### Updating dependencies

Only for a reviewed dependency change, edit the reference and regenerate locks from `source/`:

```sh
dotnet restore Urd.slnx --force-evaluate -p:RestoreLockedMode=false --disable-parallel -m:1 -nodeReuse:false
dotnet restore Urd.slnx --locked-mode --disable-parallel -m:1 -nodeReuse:false
```

Review the lock changes and test before committing. The SDK pin is a separate decision.

## Storage and migration

[UrdStore](../../source/backend/harness/storage/UrdStore.cs) exposes the domain operations
on `<DataRoot>/urd.sqlite`. Keep checks and writes for a single durable decision in
[one storage transaction](../architecture/overview.md#storage-owned-transactions).
Preserve stored enum values and JSON formats during refactors.

**Changing the durable schema:** follow [the data policy](../../AGENTS.md) even on development
builds. Schema 36 is the oldest supported version, not the current version.

1. In [DatabaseSchema](../../source/backend/harness/storage/DatabaseSchema.cs), bump
   `CurrentVersion`, update fresh creation and register the step keyed by the **previous**
   version. Version 0 creates the current schema with setup incomplete; the upgrade from
   36 preserves existing users' completed setup.
2. Keep the step SQL-only. [DatabaseMigrations](../../source/backend/harness/storage/DatabaseMigrations.cs)
   checks the entire chain and applies it and `user_version` together under the writer lock
   before use. Steps must not manage transactions, alter the version themselves, access a
   vault or change sidecar files. Refuse unsupported or newer databases; never reset or downgrade.
3. Test fresh creation, upgrade with representative prior data, failure **during** upgrade,
   unchanged prior version and data, retry and reopen. See [a rollback fixture](../../source/tests/Urd.Backend.Tests/storage/DatabaseSchemaPauseTests.cs)
   and the [frozen schema-36 smoke test](../../source/tests/Urd.Backend.Tests/storage/Schema36UpgradeSmokeTests.cs).
   Check downstream schema-dependent fixtures such as the [transcript diagnostic](ui.md#toolchain-and-checks)
   before using their results. Keep migration history in the steps and their tests.

For example, schema 73 → 74 rebuilds fold positions only where agent questions interrupted
current-history folds. Only those sessions advance `position_version`. The [migration test](../../source/tests/Urd.Backend.Tests/storage/transcript/TranscriptFoldPositionMigrationTests.cs)
checks rollback, preservation of folds, retry and reopen without a second increment.

User, tool and Markdown image bytes live in separate directories beside the database.
The instruction path index (`urd.sqlite.instructions.sqlite`) and [transcript render cache](../architecture/transcript.md)
are rebuildable. The encrypted session-cookie file is **not** a disposable cache; see
[profile key and recovery rules](../features/profile-secrets.md#migration-and-recovery-limits).

### Settings

Add profile-wide settings to [UserPreferences](../../source/backend/harness/preferences/UserPreferences.cs).
Validate changes in [PreferenceManager](../../source/backend/harness/preferences/PreferenceManager.cs)
and persist through `PreferencesStorage.Update`. `Read()` returns an immutable snapshot;
the store serializes updates and publishes only after persistence succeeds. Pass values to
consumers, not callbacks per setting. Working-directory fallback applies at session creation.
Existing list writes can overwrite a concurrent edit from another client; don't assume per-item
merging. See [where to save UI state](ui.md#where-to-save-state) for drafts and reading position.

### Transcript rendering

[Markdown rendering](../../source/backend/markdown-rendering/) owns parsing and source mapping;
[transcript projection](../../source/backend/transcript-projection/) schedules bounded formatting
and caching outside the harness. The host publishes viewport updates. Read transactions finish
before formatting; recheck source identity before publishing. Preserve the public label lookup,
`MessagePreview` and raw position readers (`TranscriptPositionedEntry`, `TranscriptPositionWindow`):
projected browser rows don't replace API consumers or raw-versus-folded query tests.

## Code-quality gate

[Directory.Build.props](../../source/Directory.Build.props) applies the .NET recommended rules,
build-time style analysis and pinned Sonar analyzer. Compiler and analyzer warnings fail Debug
and Release builds. [EditorConfig](../../.editorconfig) sets individual severities; not every
formatting preference is a build error. `dotnet test --no-build` skips this gate.

Fix findings. If an exception is necessary, name the rule, explain the invariant or false
positive and use the narrowest scope. Review new diagnostics on analyzer upgrades. To test the
gate itself, check that a deliberate violation fails with the expected rule ID in an isolated
fixture and that reverting it restores a clean build. See [test design and review](testing.md)
for the separate behavior and size checks.

## Local secret checks

These hooks belong to the upstream checkout, not the [editable release baseline](../releases/customization.md).
For a new Windows x64 checkout, run from the repository root:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .githooks/install.ps1
```

The installer verifies the pinned Gitleaks archive, installs it
under ignored `.tools/gitleaks/` and sets this checkout's `core.hooksPath` to `.githooks`.
It refuses to replace another hook setup. Other platforms need the native binary at
`.tools/gitleaks/gitleaks` and the same local hook setting.

The `.githooks/pre-commit` hook scans **staged changes**, not the working
tree or history. A finding, scanner error or missing scanner blocks the commit. Investigate;
don't bypass the check or add a blanket allowlist. Track only placeholders in `.env.example`
or `.env.template`. The hook also checks staged test files for [unjustified raw SQL](testing.md#test-design).
