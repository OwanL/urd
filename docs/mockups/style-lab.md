# Urd style lab

[Style lab](../../source/ui/tests/mockups/style-lab/) renders the real workspace with three sample chats. Use the top bar to change designs without remounting the workspace. **Current** removes the design overrides. The comparison bar isn't part of any design.

From `source/ui`, run `npm exec -- vite --host 127.0.0.1 --port 5337 --strictPort` on a port reserved for the preview. Open [a conversation](http://127.0.0.1:5337/tests/mockups/style-lab/) or [New chat](http://127.0.0.1:5337/tests/mockups/style-lab/#new). Use **+** to return to New chat. `?style=dock` selects a starting design; use the lowercase name of any option.

Try switching tabs with a draft, opening the model picker and narrowing the window. Open a sample prompt to try the inline editor, then **Cancel**. **Reset** reloads the samples. The preview uses an in-page fixture, not a Urd server. It doesn't send prompts, save edits or settings, or access real chats.

## Background only

These previews use the current workspace without the comparison bar. Move the pointer or tap in empty space. Both backgrounds settle at rest, fade while drafting and disappear as messages fill the chat. Reduced motion and forced colours turn them off.

- [Ink](http://127.0.0.1:5337/tests/mockups/style-lab/?style=ink#new) lays black brushstrokes over a cold grey wash. Sweep across the grain to pull the ink into ragged streaks.
- [Quiet](http://127.0.0.1:5337/tests/mockups/style-lab/?style=quiet#new) bends a faint field of dots.

## Conversation layouts

- **Spine** puts each prompt on a continuous reading line, with the latest turn filled in. The input sits at the same reading edge.
- **Offset** pairs each prompt with its reply across two columns, then stacks them on narrow screens. The sample chats use alternating prompts and replies; this isn't a layout for arbitrary live tool and work rows.
- **Halo** keeps the familiar chat layout and uses inset controls and warm metallic edges to distinguish the tabs and composer.
- **Dock** brings tabs and the composer together at the bottom of the workspace. Try the chat picker at phone width.

## Illustrated designs

[Open the earlier set](http://127.0.0.1:5337/tests/mockups/style-lab/?set=illustrated#new). Direct links such as `?style=folio` also select this set.

| Design | New chat | Conversation |
| --- | --- | --- |
| Fjord | An aurora over a mountain lake frames a central prompt. | The landscape recedes behind the composer. A small ribbon mark identifies replies. |
| Folio | A landscape print and italic masthead on warm paper. | Serif replies, ink accents and fine rules give the conversation a book-like rhythm. |
| Relay | A signal trace on a dark instrument panel. | Bright tab markers and key-like controls keep the active chat and actions easy to find. |
| Bloom | A cut-paper flower against a pale background. | Blue prompts and a small flower beside replies distinguish speakers. |
