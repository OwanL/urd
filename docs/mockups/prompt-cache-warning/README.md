# Prompt cache warning

[Interactive mockup](index.html) · [Screenshot](preview.png)

This is the original visual study with synthetic numbers, not the current implementation.
[Usage and prompt-cache behavior](../../features/usage.md) owns the delivered warning,
provider reporting rules and remaining qualification.

## Visual intent

- Put a small amber triangle beside the context count. Open cache detail from the triangle
  by click or keyboard; leave the context button's Compact action unchanged.
- Keep the low-reuse signal separate from the context-capacity warning colour.
- Show the sampled totals and coverage in the warning detail. Do not change the existing
  Last turn and Session statistics to imply they use the same sample.
- Warn only on sufficiently measured, comparable continuations. Missing data is not zero,
  and low reported reuse does not identify its cause.

The original provider investigation and local replay measurements are in Git history.
They predate the delivered Copilot cache hints and warning eligibility checks; do not use
this prototype as a current provider contract or live acceptance record.
