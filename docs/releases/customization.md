# Customize and carry source

New packages include a local Git repository: `custom` is your branch and `urd-base` marks the exact shipped source, before first launch. No account, remote or network is required. Urd does not commit edits, and existing installs are not converted or reset.

## Review and recover

In the installed or extracted folder, use any Git client:

```sh
git status --short       # includes additions and deletions
git diff                 # unstaged tracked edits
git diff urd-base        # tracked changes since this copy shipped
```

Restore a deleted file, or deliberately discard its edits, with `git restore --source=urd-base -- path/to/file`. To retain work, stage only the intended files, review `git diff --cached`, and commit. The baseline recovers shipped source, not earlier uncommitted edits.

Use `urd build` to try local edits. It creates a new immutable `builds/<id>` folder on every platform; Windows includes that build's `Start.exe` there, not in a mutable `staged/` directory. Building neither activates it nor changes the `urd` command target. Commit edits before sharing: `urd package` requires a clean local checkout, packages all supported platforms by default (or one with `--target`), and writes archives under `packages/<version>/`. It does not publish to GitHub.

A local package captures a fresh source snapshot and gives its recipient one new release commit, not the builder's `.git`: prior commits, deleted objects, hooks, remotes, reflogs and personal Git identity are excluded. `scripts/.urd-base`, if present, separately records the builder's revision for provenance; use `urd-base` to recover shipped files. Runtime, chats, profile and build output are not in the baseline. Review authored source for secrets before sharing: a credential pasted into source is still source.

## Carry edits to a newer release

Install or extract the new release alongside the old one. To start clean, just use the new copy. To carry changes without a hosted repository, use Git Bash or a Unix shell:

1. In the old copy, review `git status --short` and commit the edits, additions and deletions to carry on `custom`. Uncommitted files do not transfer.
2. In the new, unmodified copy, confirm `git status --short` is empty. Set `old` to the old folder and inspect the changes:

   ```sh
   old='/path/to/old/copy'
   old_base=$(git -C "$old" rev-parse urd-base)
   git fetch --no-tags "$old" refs/heads/custom
   git diff --stat "$old_base" FETCH_HEAD
   ```

3. Replay onto a trial branch, leaving the new `custom` at its shipped baseline and the old copy untouched:

   ```sh
   git switch -c try-update FETCH_HEAD
   git rebase --onto custom "$old_base"
   ```

   Resolve and stage conflicts, then run `git rebase --continue`; or run `git rebase --abort` and `git switch custom` to return to the new baseline. Review merge-heavy branches separately.
4. Run `urd build`, then test `builds\<id>\Start.exe` on Windows or `./builds/<id>/Start.sh` on Linux/macOS with an owned temporary `--data-root <absolute-path>`. An explicit test profile does not change the permanent CLI target. To make the candidate the default target, start it successfully with the normal profile; it becomes the target only after readiness. Normal launches share that profile, so stop the current build before starting another directly. For an in-place trial, after one build run `Host.ps1 --standalone` from PowerShell on Windows or `./Host.sh --standalone` from the source root on Linux/macOS; choose the candidate, then Keep it or let rollback restore the confirmed build. If satisfied, run `git switch custom` and `git merge --ff-only try-update`.

Moving source does not move chats. Copy-local `data/` is ignored. Publishing to a remote is a separate deliberate Git action. See the [release guide](guide.md) for builds, activation and profile ownership.
