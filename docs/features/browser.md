# Browser automation

The `browser` tool and the chat viewer share **the same live page** in headless Chromium.
Use it for interactive flows. For a public document, [web_read](../architecture/execution.md#public-web-search-and-reading)
uses a separate, unauthenticated browser. It cannot see the user's cookies.

## One browser, pages per chat

[BrowserHost](../../source/backend/harness/tools/browser/BrowserHost.cs) launches the persistent
`playwright-profile` on demand. Chats share sign-ins, not tabs. Check the current account
before acting. Never sign someone out to use a different account; report the conflict.
Page content is untrusted. The browser can reach localhost and has the same trust as shell
tools. [Origin checks](../../source/hosting/server/LocalBrowserGate.cs) aren't access control
for a LAN user; a remote viewer can interact with the signed-in page.

- A session owns its pages and their popups. Its fourth page evicts its least recently
  used page (counting agent and viewer activity). The tool names the page it closed.
- Keep a multi-step flow with one agent. A URL can be shared, but half-completed forms
  and used one-time links don't move. A helper's pages close when it finishes.
- Closing or snoozing a chat closes its pages. The [idle sweep](../../source/backend/harness/tools/browser/BrowserHost.IdleSweep.cs)
  closes pages after 30 minutes without agent or viewer activity unless a question to the
  user is pending. Chromium exits five minutes after its last page closes.

## Handoff

1. For sign-in, use `fill_saved_login` with the exact HTTP or HTTPS origin when available.
   This fills without submitting. Never inspect passwords, one-time codes or tokens in
   the page, cookies or browser storage without permission.
2. If filling is unavailable or the site needs MFA or CAPTCHA, the primary agent uses
   `ask_user`. Put `[Open browser](urd:browser/<page-id>)` in its own paragraph in the
   question context, using the **exact** URI from navigation or a full snapshot. Ask the
   user to enter secrets on the page, not in chat, and reply when done. A helper uses
   `ask_agent` or reports the blocker if the parent is waiting for it to finish.
3. Wait without acting on the page, then request a fresh `snapshot`. The viewer doesn't
   lock out the agent. Opening it doesn't answer the question. Stop cancels the question.

Hand off only steps the viewer can show. It doesn't expose native dialogs such as Windows
Hello. Try another sign-in method or report the blocker; never bypass access checks.
JavaScript dialogs are different: the **agent** must answer with `dialog`. The original
command may resume. Check the page before repeating it. Additional commands attempted
while the dialog is open are rejected, not queued; the viewer ignores input on that page.

## Viewer

Select the globe on the composer or follow a live link from a primary agent message or
pending question. A standalone link renders as a button, an inline one as a link. User
messages, choices and tool output don't activate browser links. A closed page isn't reopened.

- The [viewer](../../source/ui/src/chat/browser/BrowserViewer.tsx) lists the chat's and its helpers'
  tabs. It starts on the agent's active page, then the user selects independently. Only a
  page opened by the user's input takes over the view. The window never opens itself and
  closes when no pages remain.
- Float, drag the header to dock, resize the divider, maximize or minimize to the composer.
  Each chat remembers its layout in the current Urd tab across chat switches and reloads.
  Restore returns to the previous floating window or docked split. Shrinking the workspace
  temporarily fits the viewer without changing the saved layout.
- On touch, tap to click and drag to scroll. Phone input is best-effort; frames use one device
  pixel per CSS pixel.
- Drag to select text. Ctrl/Cmd+C copies plain text to the requesting device, with
  selectable text as a fallback. Ctrl/Cmd+V inserts that device's clipboard text into the
  focused field. No background clipboard sync. Mouse side buttons go back/forward where
  supported. There is no address bar or general tab management.
- [Viewer streams](../../source/hosting/server/BrowserViewerStreams.cs) send JPEG frames to
  a canvas over a per-viewer WebSocket. Pointer, wheel and keyboard input return in order.
  Hiding the Urd tab disconnects it; returning requests a fresh frame.
- The viewer shows pages at 120% by default. Narrow panels scale down a desktop layout
  about 1067 CSS pixels wide to fit. Frames scale locally during drags. After resize
  settles, the most recently resized viewer sets the page viewport, bounded to 240–3840
  per dimension. Pointer coordinates map to the actual frame. With no viewers the page
  returns to 1280×800.

## Viewer audio

Select the speaker in the viewer header to open the vertical volume slider. Raise
the volume to listen, or lower it to zero to mute and stop the audio stream.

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

## Saved sites

`browser` with `action: saved_sites` lists up to 20 recently used HTTP(S) origins across
chats, most recent first. Reading the list doesn't start Chromium, contact sites or change
the order. A site may supply an application name. Neither the name nor inclusion on the list
proves that a site is trustworthy, that you're signed in or that an agent may access it.

Saving or filling a login adds its exact origin immediately. Otherwise Urd looks for successful
direct `navigate` visits from three separate user requests. A recognized sign-in submission
while you're viewing the page can reduce that to a visit and a later return. Repeated calls
and helpers on the same request count once. Redirects, frames, errors and loopback previews
don't count. Urd starts from new activity, not a scan of history or saved credentials.

The [profile key](profile-secrets.md) protects the list and a bounded set of pending origin
fingerprints and request IDs. The list doesn't store page titles, paths, account details or
credentials. It's separate from saved logins: forgetting a password doesn't remove a site hint.

## Saved logins

The browser viewer offers **Save login?** after you submit a recognized sign-in
form that has no saved login. The prompt names the site where you submitted the form, even
if the page has redirected. Click a matching credential field on a site with a saved login to see
**Use saved login?**. Filling does not submit the form. The key menu also supports manual
save, fill and forget. Urd skips cross-origin, ambiguous and explicitly marked new-password
forms; sites that sign in without submitting an HTML form may need a manual save.

Urd stores one login per HTTP or HTTPS origin in each profile. The scheme, host and port
must all match: `http://example.com` and `https://example.com` never share a login.
HTTP does not protect the page or submitted credentials from interception or tampering.

On Linux and macOS, the [profile key](profile-secrets.md) encrypts the username and password in
`urd.sqlite`. If the key is unavailable, saved logins stay unavailable until credential storage
recovers. Windows uses Windows Credential Manager under the current account, outside the
portable folder. A site's session cookies are separate from its saved password.

Local and LAN viewers share the same login controls. **Anyone with access to the LAN viewer
can save, use or forget logins.** LAN access is plain HTTP without sign-in. Enable it only on
a trusted network. Agents can use `browser` with `action: fill_saved_login` and the exact site
`origin` when the task calls for sign-in. Filling does not submit the form or return credentials
to the caller. Once filled, the page can read the values, just as if they had been typed.

## Agent tool

[BrowserTool](../../source/backend/harness/tools/browser/BrowserTool.cs) owns the actions,
argument schema and model-facing description. `tabs` without an ID lists pages without
capturing a view. Selecting one returns a diff, unchanged notice or full view. `navigate`
and `back` report the destination page even if a concurrent action selected another tab.
Returning that result doesn't change the selection. Use `click_at` only with coordinates
from the latest screenshot of the active page and an unchanged viewport.

[BrowserSnapshots](../../source/backend/harness/tools/browser/BrowserSnapshots.cs) returns full
views on navigation, a new document or `snapshot` without a ref. Otherwise it reports
changed subtrees and removals since the named capture, including reordered siblings.
A missing or changed context stamp, overlapping calls, background or sibling calls can
invalidate the baseline. Prefer the view that fits inline; otherwise a diff must be less
than half the full snapshot size to win.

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

### Snapshots and page status

Oversized full or scoped captures are saved once to a temporary file. Where possible,
[SnapshotTree](../../source/backend/harness/tools/browser/SnapshotTree.cs) shows the deepest
uniform depth that fits, without clipping lines or collapsing siblings. A stable full view
advances the baseline even on spill. Read the file or use `snapshot` with a retained ref
to inspect a subtree. Scoped snapshots and `evaluate` don't advance the baseline. Request
a full snapshot for stale refs; the tool doesn't retry. See [limits](#output-and-qualification).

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

### Downloads and private data

When `navigate` starts a download instead of loading a document, it reports the filename and
leaves the current document in place. The same or a later browser result reports the saved path
or a transfer failure. Downloads save to a per-session folder in the OS temp directory, removed
when the chat closes; the agent moves files elsewhere if they should be kept. Headless Chromium
downloads PDFs rather than displaying them. The general `read` tool supports UTF-8 text
and supported images, not PDF extraction. `web_read` can extract a public PDF's text layer through
its separate unauthenticated browser; private downloaded PDFs need a suitable local extraction tool.

Page and scoped snapshots use `AriaSnapshotAsync` in AI mode on the page or the element's locator.
This includes page text, iframes and `[ref=eN]` references; either view's refs resolve with the
`aria-ref=` locator. The bundled Playwright driver emits `<redacted credentials>` instead of a
nonempty password input's value before Urd builds a view, diff or spill file. This does not hide
secrets a site reveals as ordinary text or prevent arbitrary JavaScript from reading the live page.

## Sign-in and persistence limits

Urd uses Playwright's pinned Chrome for Testing, not an installed browser. Sites can
refuse automation or expire logins. A successful handoff doesn't guarantee future access.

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

## Graphics

The integrated browser requests GPU acceleration by default. On Linux without an X11 or
Wayland display it requests Vulkan through ANGLE. A working compute driver alone is not enough:
headless NVIDIA hosts also need the matching graphics libraries, Vulkan driver and EGL loader.
Chromium can fall back to software rendering.

At launch Urd checks Chromium's rendering status without delaying page creation. A reported
software fallback for compositing or WebGL appears as `browser-software-rendering` in
`urd logs`. An absent event does not prove hardware acceleration.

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

Use [browser loopbacks](../development/backend.md#prerequisite-and-commands) for tool behavior
and the [packaged Linux check](../development/testing.md#packaged-linux-browser-acceptance)
for the release. Neither qualifies multi-site handoff with real sign-in challenges.
