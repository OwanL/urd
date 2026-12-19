# Urd style lab

[Style lab](../../source/ui/tests/mockups/style-lab/) renders the real workspace with three sample chats. Use the top bar to change designs without remounting the workspace. **Current** removes the design overrides. The comparison bar isn't part of any design.

From `source/ui`, run `npm exec -- vite --host 127.0.0.1 --port 5337 --strictPort` on a port reserved for the preview. Open [New chat](http://127.0.0.1:5337/tests/mockups/style-lab/#new) or [a conversation](http://127.0.0.1:5337/tests/mockups/style-lab/). Use the **+** button to return to New chat. `?style=folio` selects a starting design; use the lowercase name of any option.

| Design | New chat | Conversation |
| --- | --- | --- |
| Fjord | An aurora over a mountain lake frames a central prompt. | The landscape recedes behind the composer. A small ribbon mark identifies replies. |
| Folio | A landscape print and italic masthead on warm paper. | Serif replies, ink accents and fine rules give the conversation a book-like rhythm. |
| Relay | A signal trace on a dark instrument panel. | Bright tab markers and key-like controls keep the active chat and actions easy to find. |
| Bloom | A cut-paper flower against a pale background. | Blue prompts and a small flower beside replies distinguish speakers. |

Try switching tabs with a draft, opening the model picker and narrowing the window. **Reset** reloads the samples. The preview uses an in-page fixture, not a Urd server. It doesn't send prompts, save settings or access real chats. This is a visual study of the chat workspace, not a complete set of themes for all application screens.
