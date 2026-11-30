# Source history in your copy

New Urd packages come with a local Git repository. Before you edit or even launch the app,
`custom` is your branch and the `urd-base` tag marks the exact source that shipped. You don't
need an account, an upstream repository or a network connection. Nothing is pushed, and Urd
won't commit your edits for you. Existing installs aren't converted or reset.

## Review or restore an edit

In the installed or extracted folder, use any Git client. For example:

```sh
git status --short                     # includes new and deleted source files
git diff                              # unstaged edits to tracked files
git diff urd-base                     # tracked changes since this copy shipped
```

To restore a file you deleted, or intentionally discard edits to that one file, use
`git restore --source=urd-base -- path/to/file`. To keep your work, stage only the files you
want, check `git diff --cached`, then commit. A baseline lets you recover the **shipped**
source, not yesterday's uncommitted edits.

Packaging takes a fresh snapshot of the source being distributed. Recipients get **one new
release commit**, not the builder's `.git`: no previous commits, deleted objects, hooks, remotes,
reflogs or personal Git identity. `scripts/.urd-base`, when present, separately records the
builder's source revision for provenance; `urd-base` is what you use to recover shipped files. The runtime, chats, profile and
build output aren't in the baseline. Review authored files for secrets before sharing a package;
a credential pasted into ordinary source code is still source code.

## Bring your changes to a newer release

Install or extract the new release **alongside** the old one. If you don't want to carry any
edits over, just use the new copy. Keeping edits needs no hosted repository: you can replay
local commits directly from the old folder. In Git Bash or a Unix shell:

1. In the **old** copy, review `git status --short`. Commit the edits, additions and deletions
   you want to bring over on `custom`. Uncommitted files do not transfer.
2. In the **new, unmodified** copy, check that `git status --short` is empty. Set `old` to the
   old folder, then inspect what will transfer:

   ```sh
   old='/path/to/old/copy'
   old_base=$(git -C "$old" rev-parse urd-base)
   git fetch --no-tags "$old" refs/heads/custom
   git diff --stat "$old_base" FETCH_HEAD
   ```

3. Replay the edits on a trial branch. `custom` in the new copy stays at its shipped baseline,
   and none of these commands writes to the old copy:

   ```sh
   git switch -c try-update FETCH_HEAD
   git rebase --onto custom "$old_base"
   ```

   If a change conflicts, resolve it, stage the resolution and use `git rebase --continue`,
   or use `git rebase --abort` and `git switch custom` to return to the new release as shipped.
   The example is for ordinary local commits; review merge-heavy branches separately.
4. Build and test. On Windows use `Package.cmd`, extract the ZIP into a fresh folder and run
   its `Start.exe`. On Linux or macOS use `./Build.sh` and launch `Start.sh` in the newly
   printed folder. Pass a fresh absolute temporary `--data-root` for an isolated test. Without
   that override, normal launches use the per-user OS profile; stop the current build first.
   If satisfied, `git switch custom` and `git merge --ff-only try-update`.

Moving source doesn't move chats or change installer registration. Build-folder `data/` directories
are ignored. Publishing to a remote is a separate, deliberate Git action.
