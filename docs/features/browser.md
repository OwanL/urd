# Browser automation

The agent browser and viewer share one persistent headless Chromium profile.

## Goals

- The user signs into a site once (including Google and Sign in with Google); the login lasts as
  long as the site allows, across chats and Urd restarts.
- Agents complete multi-site workflows using shared sign-ins, with user handoff for authentication
  challenges. Access to an inbox is not permission to bypass MFA or another access control.
- When the agent is blocked (password it doesn't have, captcha, MFA prompt), the user takes over
  inside Urd, then hands control back. This works from another device on the LAN.
- Each chat drives its own pages without coordinating with other chats.
- Few lines of code, few tool actions, low memory when idle.

## Trust model

The browser has the same trust as the shell tools. Agents can read page text, type into pages,
and reach destinations including localhost. Users enter secrets on the page, not in chat.
Browsing stays available with LAN hosting on; securing the
network is the user's responsibility. Urd's API already rejects requests from other origins, so a
web page cannot drive Urd. Urd's shared agent guidance (all tools, not just the browser) asks
agents to confirm high-risk actions with the user first, such as payments or communicating with
third parties, and to treat page and email content as data rather than instructions.

## One browser, pages per chat

- One persistent Chromium context (`LaunchPersistentContextAsync`) in the existing
  `playwright-profile` directory under the data root, so logins made with the preview survive.
  Every chat shares its logins.
- Each chat or helper (subagent) owns the pages it opens, including new tabs opened by those
  pages for flows such as OAuth. A session can only list and drive its own pages. Pages run
  concurrently; there is no browser-wide lock. A helper's pages close when it finishes.
- Each session has at most 3 pages. Opening another closes that session's least recently used
  page (by agent or viewer). The result names the closed page.
- Agents hand work over by URL: logins are shared, so the receiving session opens the link in its
  own page. Live pages never move between sessions; state that only exists in a page (a
  half-filled form, a used one-time link) means one agent should own the whole flow.
- Launch on first use (under 1 s measured). A session's pages close when the chat is closed or snoozed,
  when a helper finishes, or after 30 minutes without agent or viewer activity, but never while
  one of its questions to the user is pending. Logins survive because they live in the profile.
  Exit Chromium 5 minutes after the last page closes.
- Limitation: two chats cannot be signed into the same site as different accounts. The tool
  description tells agents the profile is shared, so they check which account is active and tell
  the user rather than signing someone out.

## Always headless; the user sees the page in Urd

Chromium never shows a window. To watch or take over, the user opens a browser window in the chat.
Its tab strip lists the chat's and its helpers' pages.

- Desktop layout: the window works like a small desktop window. It can dock as a split view beside
  the chat (with a draggable divider), float (the default), maximize to fill the chat, or minimize
  back to the composer. Floating keeps the chat and question cards usable; docked never
  covers them. Rejected: inline in the transcript (scrolls away) and overlay-only (hides the
  question being answered). The top-right window controls are Minimize, then Maximize/Restore.
  Restore returns to the last floating size and position; docking uses header drag-to-edge snapping,
  without a layout menu.
- Each chat has its own window. Switching chat tabs hides it, and each chat remembers whether its
  window was open, docked, floating or maximized, plus its size and position.
- The live page follows the aspect ratio of the viewer's content area. Small viewers show a
  scaled desktop layout (normally at least 1280 CSS pixels wide) instead of triggering mobile
  layouts. Both dimensions stay within the host's 240–3840 limits. During drags the current
  frame scales locally; once settled, the most recently resized viewer sets the shared page's
  viewport. With no viewers it returns to 1280×800. Pointer positions map to the actual frame.
- Opening: when a chat has pages, a globe tab appears on the composer's upper-right edge
  without resizing the transcript. Select it to open or restore the window. The window never
  opens by itself.
- A primary agent message or pending question can link to an exact live tab with
  `[Label](urd:browser/<page-id>)`. A standalone link renders as a globe button; in a sentence
  it looks like a link. Both open the same viewer. A closed tab stays closed and the link
  reports that it is no longer open. User messages, answer choices and tool output don't
  activate browser links.
- Controls are minimal: the window is for watching and handoff, not general browsing. The top bar
  switches between the chat's and its helpers' tabs; there is no address bar, reload, new-tab or
  close button. Mouse side buttons go back and forward on the viewed page when the host lets the
  viewer receive those buttons.
- Drag with a mouse to select text. Ctrl/Cmd+C copies the selected plain text to the device running
  the viewer; Ctrl/Cmd+V pastes that device's clipboard text into the focused page field. If the
  host browser blocks automatic copy, the viewer offers selectable text instead. No clipboard is
  synced in the background.
- Narrow screens: maximize to read a larger view, then minimize back to the chat. Tap to click or
  focus an input; drag with touch to scroll. Physical phone input is best-effort.
- Tab selection: the globe initially opens the agent's active page; after that the user switches tabs
  independently, and the user's choice never changes the agent's active page. New pages appear in
  the tab strip without stealing the view, unless the user's own input opened the new tab.
- Defaults (revisit after use): the window shows no agent status of its own (the chat already does)
  and does not highlight what the agent clicks. When all of a chat's pages close, its window closes
  and the chip disappears.
- Known limitation: frames are rendered at 1 device pixel per CSS pixel (Playwright fixes the scale
  factor per context), so text is softer on high-DPI screens and phones. Refine later if needed.
- Debounce window resizes before resizing the page.

- Frames: Chromium's page screencast delivers JPEG frames, sent over a
  per-viewer WebSocket (input travels back on the same socket, keeping its order) and drawn on a
  `<canvas>`. Hiding the Urd tab closes that viewer’s socket. Returning reconnects to the
  selected page and receives a fresh frame.
- Input: the viewer maps pointer and wheel coordinates to the page viewport and replays pointer,
  wheel and keyboard input in Chromium. Paste still uses `InsertTextAsync`. A copy request returns
  the selection only to the viewer that made the request, not to other viewers or the server's
  clipboard.
- Because the same page keeps running, a half-finished login or form survives the handoff.
  There is no headed relaunch and no profile release.


## Viewer audio

Select the speaker in the viewer header to listen, or the adjacent arrow to adjust volume.
Sound follows the displayed tab. Hiding the Urd tab pauses audio without changing the
listening choice. Minimizing the viewer or switching chats stops playback; reopening
starts muted. Each viewer chooses independently. The site's own mute, volume and playback
controls still apply. This is one-way sound, not microphone access or recording.

- Urd relays audio on the same WebSocket as the picture and input. No extra port, direct
  media connection or microphone permission is needed. A proxy only needs to forward the
  viewer WebSocket. Plain HTTP leaves sound unencrypted, just like the picture. Use it only
  on a trusted LAN or through an encrypted tunnel.
- The extension downmixes tab audio to mono at 24 kHz and uses 8-bit μ-law compression
  (about 24 KB/s per listener). Each binary audio message starts with `A`, a four-byte
  little-endian request ID and 40 ms of samples. JPEGs retain their original format.
  The server drops old audio beyond three queued packets and the viewer limits scheduled
  playback. A slow connection can cause gaps rather than steadily increasing lag.
  Audio failures don't stop the picture or input.
- Only the persistent agent browser loads the bundled `browser-audio` extension. Chromium's
  normal headless mute silences capture too, so Urd disables host device output instead. Install
  paths containing a comma can't safely be passed to Chromium's extension list; in that case the
  browser stays muted. The sandbox remains enabled.
- On demand, Urd opens a private extension page outside the chat's tab list. Chromium requires
  a foreground extension action to grant capture, so the source can gain focus without
  changing the agent's selected page. The extension uses `chrome.debugger.getTargets()` to match
  the requested DevTools page ID to a Chrome tab ID, never the URL or active tab. It doesn't
  attach a debugger, inject scripts into sites or accept messages from them. Only that exact tab
  is requested through `tabCapture`. One capture serves all listeners to that tab and closes
  when the last listener leaves.

## Handoff

- There is no dedicated handoff action. The primary agent uses `ask_user` to say what the user
  should do ("Solve the captcha, then reply Done"); the question appears in the chat and Stop
  cancels it. Only explicit links appear in a question. Opening the viewer and returning to
  the question do not submit an answer. The user enters
  secrets on the page, not in chat. For MFA, CAPTCHA or unavailable saved-login filling, wait for
  the user's reply without acting on the page, then take a fresh snapshot. A subagent notifies
  its parent via `ask_agent`; while the child
  is live, the user can select its page in the browser viewer. If the parent is waiting on a
  foreground delegation, the subagent reports the blocker instead.
- The viewer shows web content and Urd's own saved-login prompts where supported, not native
  browser or OS dialogs. Only hand off steps the user can complete on the page. While a JavaScript
  dialog is open, the viewer ignores input on that page. The agent must use the `dialog` action.
- There is no separate control mode. If the user acts while the agent is working, the agent's
  next action may fail or see a changed page, and it re-reads the page. Stop removes the agent.

## Saved logins

The local Windows browser viewer offers **Save login?** after you submit a recognized sign-in
form that has no saved login. The prompt names the site where you submitted the form, even
if the page has redirected. Click a matching credential field on a site with a saved login to see
**Use saved login?**. Filling does not submit the form. The key menu also supports manual
save, fill and forget. Urd skips cross-origin, ambiguous and explicitly marked new-password
forms; sites that sign in without submitting an HTML form may need a manual save.

Windows Credential Manager holds one login per exact HTTPS origin and Urd data folder. It stays
with the current Windows account on this computer, outside the portable folder. Agents can use
`browser` with `action: fill_saved_login` and the exact site `origin` to sign in when the task
calls for it. The action fills without submitting or returning credentials. Once filled, the
page can read the values, just as if they had been typed. Urd does not have a saved-password
store on Linux. An interactive sign-in can still persist in the Chromium profile.

## Agent tool

One `browser` tool. Navigation, a new document and `snapshot` without a ref return the full page
view. Otherwise send changed subtrees and removals since the last full-page capture, with
reordered siblings in their new order. Diffs and unchanged notices identify that capture's tool
call. Baselines survive turns only while the model context stamp remains equal; a missing or changed
stamp, overlapping calls, background calls and sibling calls fence the baseline. With no baseline
or no reliable diff, return the full view. Prefer whichever view fits inline if only one fits; otherwise use the full view when the
structured diff is at least half its size. A `tabs` listing returns page IDs and URLs without a
page view; selecting a page returns its normal diff, unchanged notice or full view.
`navigate` and `back` report the page they navigated, even if another call selects a different
page before navigation finishes. Returning the result does not switch tabs.

When an input action starts a main-frame document navigation, the tool waits for that document
(not the old one) to reach `DOMContentLoaded` before taking the page view. The wait is capped at
10 seconds after input returns. On timeout, the result warns and omits the page view: even
once the new document commits, a stalled head script can prevent the body from being parsed.
Use `snapshot` after the page loads.
A dialog interrupts the wait. An aborted document request, including an attachment download,
ends the wait only if it still belongs to the tracked navigation after 40 ms. History traversal
can report the abort before the replacement starts; the replacement shares the original timeout.
Cancellation skips later steps and waits for already-dispatched Playwright commands to settle.
It cannot undo input or stop a navigation already underway. An evaluation that never settles can
remain **Stopping…**. The page retains a command blocked by a dialog until the agent answers
it with `dialog` or the page closes.
Chromium can report navigation just after input returns, so `click`, `click_at`, `press` and
`type` give the browser up to 40 ms to report a start if none was seen during input. Other input
actions have no grace period. There is no network-idle wait: fragment changes, subframes,
background requests and script timers beyond that window do not hold up the result.

Oversized results use the general tool output cap, which includes one
notice pointing to the complete result on disk. The baseline still advances to the complete page
capture: later diffs describe what actually changed, rather than repeatedly spilling the same
unchanged tree. Read the spill to see omitted content, or use `snapshot` with a ref to inspect
just that subtree. A scoped snapshot leaves the page baseline intact, as does `evaluate`, which
returns only its value and notices. If a ref is stale, request `snapshot` without a ref; the tool
does not auto-refresh or retry.

| Action | Arguments |
| --- | --- |
| `navigate` | `url`, optional `new_tab` |
| `snapshot` | optional `ref` to capture just that element's subtree |
| `click` | `ref` |
| `type` | `ref`, `text`, optional `submit` |
| `fill_form` | list of `ref` + `value` (text, checkbox, select); one snapshot for the whole form |
| `hover` | `ref` (real pointer hover; JS cannot trigger CSS `:hover`) |
| `press` | `key` |
| `select` | `ref`, `values` |
| `back` | |
| `tabs` | omit both IDs to list without a page view; optional `select` or `close` page ID |
| `screenshot` | returns an image for vision-capable models |
| `click_at` | `x`, `y` from the last screenshot (e.g. canvas controls) |
| `wait` | `text` or `ms` |
| `upload` | `ref`, local file `paths` |
| `dialog` | `accept` or `dismiss`, optional prompt text |
| `evaluate` | JavaScript run in the page; returns its JSON result |
| `fill_saved_login` | exact HTTPS `origin`; fills without submitting or returning credentials |

The tool reports alerts, confirmations, prompts and leave-page dialogs. The action that opened
one may continue after the agent answers it, so check the page before repeating that action.
New page interactions attempted while the dialog is open are rejected, not queued. Retry them
only if still needed.

Navigation reports the final URL once, retaining a distinct requested URL after a redirect.
Full and scoped views show the URL and the main document's HTTP status when known.
Same-page diffs and unchanged notices omit both when the same successful status was already
reported for that baseline. Tab selections, errors and non-success statuses retain them.
A rendered 404 is still a usable page. The status belongs to the document, not the URL:
a reload can change it, while moving to a fragment in the same document does not.

Results also list new console errors and distinguish failed navigations from failures of
other requests. A failed image does not mean the page failed to load. Deduplication uses
trimmed text and resets on main-frame document commits, not fragment/history changes or
downloads. Each set also resets at 500 entries, so a long-lived document may report a
previously seen error or failed request again. Drag is omitted as rare; the agent asks the
user instead.

Downloads save to a per-session folder in the OS temp directory, removed when the chat closes;
the agent moves files elsewhere if they should be kept. The action result gives the path. Headless
Chromium downloads PDFs rather than displaying them. The general `read` tool supports UTF-8 text
and supported images, not PDF extraction. `web_read` can extract a public PDF's text layer through
its separate unauthenticated browser; private downloaded PDFs need a suitable local extraction tool.

Page and scoped snapshots use `AriaSnapshotAsync` in AI mode on the page or the element's locator.
This includes page text, iframes and `[ref=eN]` references; either view's refs resolve with the
`aria-ref=` locator. The bundled Playwright driver emits `<redacted credentials>` instead of a
nonempty password input's value before Urd builds a view, diff or spill file. This does not hide
secrets a site reveals as ordinary text or prevent arbitrary JavaScript from reading the live page.
The agent hands on-page CAPTCHAs and access challenges to the user in the viewer.


## Sign-in and persistence limits

Urd uses the Playwright-pinned Chrome for Testing, not an installed browser. Headless
browser-owned passkey and Windows Hello dialogs are unavailable; use another sign-in
method. Sites can refuse automated browsers or expire logins. Do not bypass access
challenges. If no on-page option is available, report the blocker. A historical viewer check covered Google
sign-in with 2FA, persistence across restart and third-party sign-in on one fresh profile;
it does not guarantee current acceptance or other accounts and devices.

Persistent cookies and site storage live in the shared profile. On normal browser exit,
session cookies are saved in a separate encrypted sidecar and restored on launch when the
profile secret is available. Urd limits the sidecar and its temporary replacement to the OS
user running Urd. Startup migrates valid plaintext sidecars and records a one-way format
cutover before enabling credential-dependent features; later browser launches reject plaintext.
See [profile secret protection](profile-secrets.md) for vault requirements and recovery limits.
If protected data cannot be read, restoration fails, or the key is unavailable, Urd does not
silently replace it with an empty session. Encryption of the sidecar does not
protect against processes running as the same user or an administrator, and does not cover the
rest of the Chromium profile or its backups. A crash can lose cookies since the last save.
Sites can end sessions server-side. `web_read` uses a separate browser.

## Startup failures

Urd requires Chromium's sandbox. On Ubuntu, AppArmor's user-namespace restriction can
block the bundled executable. The launch error identifies it as a possible cause when
that restriction is enabled, or names the missing system library if Chromium reports one.
Urd does not change host policy, switch browsers, or retry without the sandbox.

A startup failure affects `browser`, `web_read`, and Bing in `web_search`, but not other
tools. `web_search` still returns any You.com results and reports what happened to Bing.
For manual browsing, use your regular browser outside Urd.

## Output and qualification

The shared tool runner caps inline UTF-8 text at 50 KiB / 2,000 lines, including the
spill-file notice. This includes text accompanying images, errors and remote MCP calls;
images themselves are not truncated by that cap. Spill files are temporary.

A multi-site mailbox-to-insurer flow with user-completed authentication challenges remains a
qualification goal, not a delivered acceptance claim. Phone input is best-effort;
high-DPI viewer text can appear soft. The viewer opens only on user request.
