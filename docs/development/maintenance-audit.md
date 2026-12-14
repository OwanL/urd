# Urd maintenance audit

Static review of `3f83415d` (15 December 2026). **In progress.** This is a working document, not a change list. Only this file is being edited. Concurrent work outside that revision is not under review.

## How to read the findings

- Keep supported behaviour and test coverage. Prefer deleting an unnecessary concept or making an invariant explicit over shaving lines. No points for terser syntax or moving complexity into a framework.
- Estimates are **net physical lines saved**, after replacements and caller changes. Positive numbers mean fewer lines. These are planning estimates, not measured diffs. Count overlapping proposals once, separate production from tests and tooling, and require a net reduction overall.
- Dead code needs evidence across callers and indirect entry points. A bug needs a real trigger, a trace through the relevant guards, a wrong observable result and evidence of what should happen instead. Verification suggestions are for later; no builds, tests or live profiles are part of this pass.
- Scope: authored application, tests, tools, scripts and examples. Exclude generated output, dependencies and vendored assets. Paths are relative to the repository or the section's stated root.

## Findings
