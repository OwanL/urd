# Transcript

The transcript is the readable history of a chat. It opens at your saved reading position, or at the latest exchange. Switching tabs shows the selected chat’s draft and cached messages immediately. If the chat changed while you were away, the view may shift as new messages arrive. A failed read reports the problem and offers Retry when available. Large replies still render as Markdown, though formatting a new long reply can take longer.

## Chat basics

Choose a model and send text or images. Send a follow-up to steer work in progress, or
select **Stop**. When the agent opens a page, select the globe beside the composer to
[join the live browser](browser.md#handoff). Enter secrets on the page, not in chat.

On a phone, tapping an existing chat or opening the model list leaves the keyboard closed.
Tap **New chat**, a text field or **Other…** to start typing. In the composer, the keyboard’s
**Send** key (sometimes labelled **Return**) sends instead of adding a line. Use it to send a
follow-up while the composer button still shows **Stop**. Sending a message or answering a
question dismisses the keyboard. Tap the conversation to put it away without losing your draft.

- **Snooze** keeps a chat for later. Reopening it doesn’t replay its tools.
- **Close** on an idle chat permanently deletes its conversation and tool history.
  Closing the browser or quitting Urd doesn’t delete chats.
- **Editing a message** replaces later history. It doesn’t undo changes to files or other tool effects.

## Read and navigate

- Scroll with a mouse, keyboard, touch, or the native scrollbar. The scrollbar covers measured history, not the whole conversation. As you scroll into older messages, that range extends upward; rows you've already passed keep their space when unloaded. Dragging back into that space reloads its messages. If a read is pending, the transcript shows loading when needed and offers Retry if the read fails. Home and End stay within the measured range. **Jump to latest** explicitly goes to the true tail and follows new output. Sending also returns you to the tail. Resizing or receiving new output does not deliberately change the place you were reading.
- Reading position, active tab and drafts stay with the browser tab. Shared tab order and pins follow the host. Use a tab’s context menu to pin or unpin it. Closing the selected tab does not open a working chat hidden in the dropdown.
- Select and copy rendered text normally. Browser Find can search only what is mounted; there is no full-history search. Links open only when activated. Inline Markdown includes code, tables and lists; standard GFM table pipe escaping applies.
- Wide tables in replies scroll sideways without moving the rest of the chat. Swipe across the table, or focus it with Tab and use the left and right arrow keys. Long tables rendered in parts keep equal column widths so rows line up.

## Work and replies

When a run completes with a final reply, earlier assistant activity (including progress messages, tools and subagents) collapses into one **Worked for …** disclosure, or **Finished work** when duration is unknown. Agent questions that arrive during that work are included. Your messages and the final reply stay visible. Click the disclosure or press Enter or Space to show the activity in its original order. The disclosure scrolls with the conversation. Use it again to collapse the work. The choice survives switching away and back. Active, failed and cancelled runs are not folded as completed work.

If a request fails, its saved error stays with that request even after you send another message or reopen the chat. Urd doesn’t send the error to the model.

Tool rows keep provider-observed order and distinguish draft arguments, calls and results. Built-in calls use a glyph for the tool type and text for what the call acts on, such as a file, command or search query. Browser calls share the globe used to open the integrated browser, regardless of action. The title keeps the action and target visible where known. Muted inline detail is optional and truncates first: for example, a requested read range, a count for multiple edits, or a browser navigation requested in a new tab. Browser navigation shows the host and port, not the full URL. Bash streams command text in the shared draft preview. The recorded row shows a single-line excerpt of up to 56 characters and mutes the arguments when the leading command is simple. While following the latest exchange, draft tool labels appear immediately and growing argument previews use the same paced reveal as assistant prose. **Drafted** keeps the latest preview until the call is promoted or discarded. It does not mean the tool has run. A batch is indented as soon as adjacent calls are known and keeps its connector as drafts become saved rows. Live rows resize smoothly as replies wrap or previews grow and close. History loading, tab switches and manual disclosures do not play this height animation. Tool statuses and controls update immediately, and reduced motion skips both effects. Ordinary running calls omit the inline status label; elapsed time appears from five seconds.

Hover anywhere on a saved tool row, focus it with the keyboard, or tap it on a touch screen to inspect it. Mouse clicks do not open it. The card shows a preview suited to the tool, such as a file excerpt, diff, or command output. **Raw** shows the original input and model-facing result. For new calls lasting at least five seconds, the model and **Raw** also see elapsed time above the output. This excludes `ask_user` and appears only on completion for background calls. **Show more** loads the rest of a truncated preview. Press Escape to dismiss the card. If inspection is open when output arrives, the output eases to its new height and uses the same paced reveal. Shell output is still reported when the command finishes, not streamed during execution.

Selecting a subagent title opens its conversation; breadcrumbs return to the parent. Its elapsed-time control can show its report without opening the child. The transcript does not reconstruct provider data that was never recorded.

A compaction marker opens the supplied summary; earlier entries remain readable. Pending questions can be answered from their choices or with custom text without clearing the composer draft. In both the composer and custom answers, Enter sends and Shift+Enter adds a line. When a completed answer exactly matches an offered choice, the transcript row shows **You chose** and the choice. Other replies stay out of the row. Inspect the tool to see the full question and answer. Pending input appears separately until it is placed in history. Retry, stop and failure remove provisional output without treating draft arguments as durable tool calls.

Click or tap your message to edit it. With a keyboard, Tab to the message and press Enter or Space. Press Enter again or choose **Send** to replace the message and all later history and start a new reply. Shift+Enter adds a line. Escape or **Cancel** leaves the history alone. Following a link, dragging to select text or opening an image does not start an edit. If the result is uncertain, you can check the receipt or retry the original edit. There is no undo for a committed edit.

## Images

Pasted attachments support preview and editing before Send. The transcript reserves room for managed and pasted images where dimensions are known. It loads them near the viewport, without moving the row when the bytes arrive. Image loading and unavailability are indicated within the reserved box. Tool inspection shows the model-facing text representation of tool-returned images.

Assistant Markdown can show local PNG, JPEG, WebP and GIF images, including animations. Relative paths use the session working directory. Urd keeps a copy during capture; reopening does not reread the original file. This applies to Markdown image nodes in assistant text, not paths in code, user text or tool output. Missing images keep an alt-text fallback. External URLs are not fetched automatically.

A pending question can show local images in its context, but not in the title or choices. Use files in the session working directory or an absolute path to a file in the system temporary directory. Urd keeps these images in memory only until you answer or stop the run. Reopening the tool call shows the original text, not the image.

See [transcript architecture](../architecture/transcript.md) for the delivery, cache and watch behavior.

Reload browser tabs after upgrading from an older client.
