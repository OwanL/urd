---
name: urd
description: "Use for Urd itself: investigating sessions, agent behaviour or tool calls, using the Urd CLI, or changing, testing, building and packaging Urd. Not for ordinary work on other projects in Urd."
---

# Urd

Start with `urd --help`. In a portable copy, use `./app/Urd.Server --cli --help` (`.\app\Urd.Server.exe --cli --help` on Windows). The CLI, running server and source checkout can be different builds.

## Investigate a running session

Profile commands target a verified running profile. Use `urd start` to resume a previously enrolled launch. The working directory never selects a profile. Append `--data-root <absolute directory>` to select one. Commands default to the OS user's profile, except `urd sql` in Urd Bash, which defaults to the invoking profile.

`urd doctor` checks connectivity and log availability. `urd logs` lists recent server events, not the conversation. For prompts and tool calls, see `urd sql --help`, `urd sql --tables` and `urd sql --schema execution_tools`.

SQL is read-only and profile-wide. In Urd Bash, single-quote the query so SQLite binds `$session` to the current chat or subagent. To count tool calls in its current history:

```sh
urd sql 'SELECT t.name, count(*) AS calls, count(t.error) AS errors
FROM execution_tools t JOIN execution_runs r USING (run_id)
JOIN sessions USING (session_id, history_revision)
WHERE r.session_id = $session GROUP BY t.name ORDER BY calls DESC LIMIT 10'
```

## Change and test Urd

Paths below are relative to the intended Urd source root, identified by `source/Urd.slnx` and `source/ui/package.json`. Read its `AGENTS.md`. Edit `source/ui/` for the browser, `source/backend/` for agent behaviour, `source/hosting/` for the server and launcher, or `source/vscode/` for the sidebar.

Use `docs/development/ui.md` or `docs/development/backend.md` for focused checks. Run checkout commands from that tree or pass `--source <root>`:

- `urd test` runs the full suite on Linux x64 with dependencies installed.
- `urd build` stages edits without activating them. For a fresh trial, run `Start.exe --isolated-profile` on Windows or `./Start.sh --isolated-profile` on Unix from the printed build folder.
- `urd package` creates archives from a clean Git commit, not the staged build. See `docs/releases/guide.md` for targets and release steps.
