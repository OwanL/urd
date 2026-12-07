# Closing a session

A broad set of ideas for making a session close feel like finishing something, plus the hand-off to the next chat and ordinary tab switching. The [session close studio](../../source/ui/tests/mockups/session-close/) uses Urd's real tab strip and transcript. The chats are fixtures.

## Try it

From `source/ui`, run `npm exec -- vite tests/mockups/session-close --host 127.0.0.1` on its own loopback port. Close a tab or click another tab. **Replay close** reopens the last closed chat and closes it again. **Reset chats** restores every tab. To link to a combination, use `?close=` with a close concept, `?switch=` with a switch style, and `?glide=off` to keep the active highlight still. The **Glide** button sets the same option.

Each close concept has a letter, so it's easy to refer to. Every close uses the selected concept. Closing the active tab also uses the selected switch to bring in the next chat.

## Close concepts

- `today`: Urd today. The tab disappears and its neighbours jump into the gap.
- `plain`: a short fade while the neighbours ease into the gap.
- `seal` (default): a green check draws across the tab, then the tab tucks away.
- `sparks`: a small burst from the close button.
- `file`: the chat shrinks into its tab like a filed card.
- `ripple`: soft rings spread along the bar.
- `shine`: a streak of light crosses the tab before it lifts away.
- `stamp`: a small **DONE** stamp lands on the tab.
- `pop`: the tab squashes and pops.
- `tally`: the tab flies into a temporary **done today** counter.
- `evaporate`: the title's letters drift up and blur away.
- `ring`: a ring winds around the close button and becomes a check.
- `thud`: the tab drops away and the window gives a small bump.
- `tally-thud`: the tab compresses and sends a dot into the **done today** counter. The counter dips and springs back as the number rolls up, without bumping the chat.

Neighbours slide over a departing tab instead of through it. **Sound** adds a short synthesized chime when a close lands.

## Switch styles

`instant` is Urd today. The other styles are `fade` (default), `slide`, `depth`, `wipe` and `focus` (focus pull). Slide and wipe follow the direction of the selected tab. Unless glide is off, the active highlight moves to the next tab.

## Reduced motion

The studio follows Urd's motion preference. **Reduced motion** previews that path: every concept becomes a quick fade, the next chat appears with a fade, and the highlight doesn't glide.

## Limits

The studio's selectable close and switch concepts (including the tally counter) run only in the mockup. The real tab strip uses a restrained version of the elastic press and settle without delaying tab close or moving the transcript.

To try the real Workspace with sample chats, run `npm exec -- vite tests/mockups/workspace-tabs --host 127.0.0.1` from `source/ui` on its own loopback port. The default **Impact** mode combines drag, keyboard reorder, tab selection and gap-settle accents with **Tally & thud**. Try switching tabs, dragging one past a neighbor, and closing an active or inactive tab. The tally is simulated; the transcript doesn't animate. **Rubber rail** is the earlier drag comparison and **Current** disables the preview effects. Reload to restore the sample tabs and tally.
