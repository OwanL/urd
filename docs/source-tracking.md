# Track and update the source in your copy

Git is optional. You can run, edit, build and package Urd without attaching a repository.
For an update with no merge, install or extract the newer release **alongside** your current copy.
It has its own source, runtime and data; the old copy still works.

## See what you changed

Open a shell in the installed or extracted folder (Git Bash on Windows). Get the repository URL
or local repository path from the person who built the copy. Use your normal Git credential
manager for private HTTPS access; don't put a token in the URL. The repository must contain the **exact commit**
recorded in `scripts/.urd-base`. For a private trial, use the builder's local repository; an
unpublished commit won't be on a public remote. For example:

```sh
sh scripts/track-source.sh '/path/to/builder/repository'
git status --short
git diff
```

Setup fetches that commit, starts a local `custom` branch there and gives it a fixed tag,
`urd-base`. It only adds `.git/`: nothing is checked out, staged, committed or pushed.
Edits and deletions you made before setup appear immediately, and `git status` also lists new
files. Repository-only files aren't reported as deletions. Generated builds, the shipped runtime
and `data/` stay out of normal Git status. If this copy already has `.git`, use its existing
repository instead. If the base is missing or can't be fetched, setup stops rather than guessing.
Older trial artifacts without the helper or base file do not support this step.

Review new files before adding them. Stage tracked edits and deletions with `git add -u`; add
new source files by name. Check `git diff --cached` and commit when ready. `git diff urd-base`
compares all tracked source to the starting point, even after local commits. No command here
publishes your work. A base identifies the comparison commit, **not** a guarantee that the
packaged files were unmodified. If you package local commits, recipients need access to those
commits separately to attach Git; packages never contain history, remotes or credentials from `.git`.

## Try a newer release

1. Install or extract the new release separately. Read **its** `scripts/.urd-base` and verify
   the publisher/repository you trust. This workflow integrates a committed release. Uncommitted
   edits in someone else's package are not part of its commit.
2. In the **old** copy, finish or pause any work that edits files, commit your intended changes,
   and check that `git status --short` is empty. Fetch and inspect the new release before changing
   anything. Replace the example value with the complete new commit ID:

   ```sh
   new_release='paste-the-new-commit-id-here'
   git fetch --no-tags upstream "$new_release"
   git log --oneline HEAD.."$new_release"
   git diff --stat HEAD..."$new_release"
   ```

3. Try the merge on a separate branch. The `custom` branch still points to your saved work:

   ```sh
   git switch -c try-update
   git merge --no-edit "$new_release"
   ```

   If Git reports a conflict, resolve and commit it, or use `git merge --abort` and
   `git switch custom` to leave your saved work as it was. If the merge succeeds but you don't
   want it, `git switch custom` also returns to the old source. Don't use `git reset --hard` or
   `git clean` as update instructions.
4. Test with separate data. On Windows, run `Package.cmd`, extract its ZIP to a **new folder**
   and launch `Start.exe` there. Don't use `Run Staged Build.cmd` for an isolated trial: it
   activates a build against the current copy's profile. On Linux or macOS, run `./Build.sh`
   and launch `Start.sh` from the newly printed build folder. Merging source does not replace
   the running app, change installer registration or migrate chats. If satisfied, run
   `git switch custom` then `git merge --ff-only try-update`. You can delete the merged trial
   branch with `git branch -d try-update`.
