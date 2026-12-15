---
name: urd-cli
description: "Use when managing urd builds, investigating bugs or agent behaviour relating to urd, when reviewing live transcript and urd databases"
---

# Urd CLI

Start with `urd --help`. If `urd` isn't on PATH, use a trusted copy's `./app/Urd.Server --cli` (`.\app\Urd.Server.exe --cli` on Windows). The command and running server can be different builds.

- **Source:** `--source <root>` selects the checkout whose scripts run. `build` stages edits; `package` archives a clean commit. See `customize-urd` for builds, trials and packaging.
- **Profile:** On Linux x64, append `--data-root <absolute directory>` for a specific profile. The checkout doesn't select it. `status` verifies the URL; failure doesn't mean Urd is stopped. Never interrupt the host running this chat. Check `settings` or `builds` before retrying an unconfirmed change.

## Investigate a session

`doctor` checks connectivity and log availability. `logs` gives recent event names and times.

See `urd sql --help` and `urd sql --schema <table>` if in need of querying live databases (read only). Select only what the task needs.

In Urd Bash, SQL defaults to the invoking profile. `$session` identifies the current chat or subagent; it doesn't restrict access. Single-quote the query so SQLite binds it. Start with counts for the current history:

```sh
urd sql 'SELECT t.name, count(*) AS calls, count(t.error) AS errors
FROM execution_tools t JOIN execution_runs r USING (run_id)
JOIN sessions USING (session_id, history_revision)
WHERE r.session_id = $session GROUP BY t.name ORDER BY calls DESC LIMIT 10'
```
