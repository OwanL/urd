# UI development

Tests and helpers share the repository-wide [hard size budget](testing.md); historical
checkpoint totals are not current suite counts.

The browser uses Preact components and ordinary state/effects over typed
`SessionClient` and `ProviderClient` HTTP access. Vite builds static assets served
by the same loopback Server; there is no second production server, API proxy or
browser-side provider SDK. Provider credentials remain in the backend. Live session
changes and bounded transcript windows arrive through a server-sent event stream;
separate detail reads load content on demand.

Keyboard focus uses a shared thin, muted outline instead of the selection/accent color. Focus
remains visible on dark surfaces, with a contrasting outline on filled primary buttons and a
stronger system-color treatment in forced-colors mode. Hover, selection and status styling
keep their own roles; the composer retains its outer focus border rather than an inner ring.

For a new profile, a setup dialog opens over the inert workspace. The workspace does not open
chats or enable the local composer until setup completes. Setup shows the current step out of four
with a segmented progress bar, and opens directly on the folder browser.
Selecting a folder saves it as the default working directory for new chats and advances setup after
rechecking the requirements. Browsing alone does not save a choice. Saving starts indexing
instructions and skills in the background while the user connects a provider and assigns models.
ChatGPT sign-in opens a tab from the provider choice; the successful callback closes it. Model discovery
runs automatically. Accepting suggestions for all three buckets advances straight to Sources.
Missing assignments and manual choices open the editor. Sources combines instructions and skills and
updates automatically if the scan is still running. Changes are saved as you go; refresh opens the
first unmet requirement, or Sources if the required settings are already saved. The dialog cannot be dismissed early. After
completion it stays closed while the workspace and Settings remain available for later provider,
bucket and directory recovery.

The workspace has closable, reorderable tabs, transcript, model and reasoning
selectors, one contextual play/stop control and integrated [provider settings](../features/providers.md).
On phones and in phone-shaped windows the header keeps the selected tab and **Working sessions**
instead of showing the entire strip. A narrow window qualifies at up to 600px wide and a
width-to-height ratio of 2:3 or less. For coarse, non-hovering pointers, the header stays compact
up to 600px wide regardless of height, or up to 960px wide in landscape at 16:9 or wider.
This keeps the same controls through phone rotation and keyboard resizes.
When the layout changes, the selected tab moves into place as the chevron or the other tabs
appear. Reduced motion switches layouts immediately.

A selected working chat still joins the badge; tap either to cycle.
The chevron beside **+** opens **Open chats** using the same dropdown as Working sessions,
but lists all chats, including pins, pending questions and available work metrics. Tap the
chevron or press Arrow Down on it, even from New chat. Tapping a regular tab also opens the
list. Tap **×** beside an eligible chat, including a pinned chat, to close it without switching
into it. This permanently deletes the chat without confirmation. The list stays open while
other chats remain. Escape returns focus to the chevron. Long-press the tab or press Shift+F10
for actions such as Pin, Live agents and Snooze.

In the full layout tabs take the header's remaining width beside New chat, Settings and Snoozed chats.
Each tab fits within its scroll strip; activation, title changes and strip resizing reveal the active
tab without fighting a drag.
Tab arrivals and moves settle with the same short squash and rebound, including selection,
keyboard reorder, and moves to and from Working sessions. A dragged tab follows its pointer
directly; crossed neighbors give way and spring back. The held tab compresses against the edge
without stretching the scroll range. Closing presses the departing tab down as neighbors spring into
the gap. Only a confirmed permanent close plays into the **closed today** tally. The host counts
primary closes for its local day across windows and reloads, without retaining session identities in
the tally. Tab-strip motion never holds up selection, close, reorder, or focus.
The incoming transcript appears without animation once it is ready at its saved reading position,
including when opening or leaving a subagent view.
Reduced motion shows the confirmed tally without animation.
**New chat** opens a single local composer page without a tab. A fresh workspace opens this page,
and returning to it retains the draft, attachments and explicit choices. It remains navigable and
editable while disconnected. Existing chats, including legacy empty chats, still use tabs.
The fresh-chat screen shows working-directory controls first, then a
subtle separator and labeled 24h and 7d API cost totals. These are rolling 24-hour and 168-hour windows,
not calendar days.
The composer keeps only session cost, context and working time in a real chat; the local page has
no session metrics or browser launcher. Its session-cost popover has Session,
24h and 7d tabs; switching scopes reads that scope on demand without changing the session-cost chip.
When the row cannot fit the session indicators, they move into More without displacing model,
reasoning or the play/stop control. There is no separate accounting footer. The conversation uses the
available workspace width. Composer model and reasoning controls read as one phrase with a
word-sized gap and no chevrons, but retain independent menus, hover and keyboard focus.
Conversation prose and fine-pointer drafts use 15px Inter at 1.55 line height. Coarse-pointer
drafts stay at 16px. Tab titles and the composer model are 13px; session metrics and reasoning
are 12px. Reasoning stays lowercase and light-weight. Model and reasoning keep their 30px desktop
and 38px coarse-pointer targets. The composer shows only the model name in its trigger;
hover or focus reveals the provider. Non-composer selector triggers are unchanged.
The model picker shows model names, persistent provider labels and one selection check.
A compact whole-row hover or keyboard popout shows only Input, Output, Cache and Images, without
an info icon or repeated model/provider metadata. Prices are reference USD rates per million tokens;
Cache is the cached-input/read rate, not a cache-write rate, and missing prices remain unknown.
The compact rectangular popout opens at the row's upper-right corner, with its left and bottom
edges meeting the row's right and top edges. It mirrors to the upper-left when needed, and falls
back above or below the row on narrow screens or when vertical space is limited. It stays within
the viewport without an arrow or visible connector. Moving into it keeps it open; revealing
details does not select a model or steal search focus.
Search matches model names, identifiers and providers. Models sort by Models.dev release date,
newest first, with undated models last and reference output price and identity as stable fallbacks.
All models stay selectable in the main list unless explicitly hidden.
Right-click a model, press Shift+F10 / Context Menu on its row, or long-press on touch for
Hide model or Unhide. Pricing stays on hover and keyboard navigation, not in the menu.
Hidden models are excluded from the normal list and recoverable from a collapsed Hidden models
section. A search automatically reveals matching hidden entries below the visible results; their
names are dimmed and providers remain readable. Hidden rows have no inline action button and are
not selectable. Their context menu offers Unhide, which makes the model available without selecting
it. Hidden-only matches do not produce a misleading empty result. Clearing search returns the
hidden section to its collapsed state.
Hiding does not alter saved chat or bucket selections. Hidden choices belong to the Urd profile
and are shared by pickers and clients using that profile. Each choice identifies a provider
connection and model. Existing server favorites are retained but do not affect picker ordering.
The model picker loads cached catalogs immediately. It observes the shared Models.dev fetch once
at startup and rereads cached catalogs when new reference data arrives. This neither reruns provider
discovery nor changes a model the user chose. Discovery runs automatically at startup and when a
provider becomes usable. It does not poll or offer a routine refresh action; a failure offers **Retry**.
With no providers, the model and reasoning selectors are replaced by an Add provider action
that opens Settings → Providers; search, loading, empty and failure states stay distinct. An
otherwise unselected chat uses the workspace's last chosen or sent model, then the latest human
chat model from the server's saved runs. The picker resolves these against the current provider
catalog; if neither is available, it selects the first available model after discovery. With no
catalog models it stays empty. An explicit chat choice or the chat's own execution model takes precedence.
If that idle chat's provider is no longer available, Send and Continue wait for an explicit model
selection or reconnection. The stored selection, draft and history are preserved; another
connection with the same provider and model labels is not selected automatically.
Setup and Settings → General set the default working directory through a folder browser. General's
**Always animate** checkbox overrides each client's system reduced-motion setting without changing it.
It is off by default; question and completion sounds are on by default. Both are profile settings.
General also lets you turn LAN hosting on or off and copy its addresses. LAN hosting is off by
default and remembers your choice across restarts. Only enable it on a trusted network: connected
devices can use Urd without signing in. The tray and browser change the same setting.
The General compaction slider
saves when an adjustment is committed. Moving it to 150,000 tokens restores the default.
Existing overrides outside the slider's steps are kept until the slider is adjusted. Both default
and explicit counts are capped to leave headroom in a known model window.
The shared `usePreferences` hook owns reads and saves. It refreshes on focus, visibility return
and notifications from other tabs. When the new chat inherits defaults, Send waits for the
refresh to succeed. A failed refresh offers **Retry defaults**. Retrying an existing preparation
still uses the original settings.
The trigger changes at the next check, while working-directory changes apply only to new chats.
Settings → Model buckets assigns the shared small/medium/large model mappings directly, even
when a bucket is empty. If another client changed that bucket, the editor reloads it for review
instead of overwriting the newer list. Only adding a
new provider in Settings → Providers can offer another preview, limited to its models for empty buckets. Preview never saves; only confirmation
applies those exact assignments, and later catalog/provider changes do not rewrite them. Setup
cannot finish until every model bucket has an assignment. Settings → Prepass
configures the primary chat's tool/skill/instruction/title model choices. Subagent prepass instead
uses the bucket assigned to the subagent. Protected resources load on expansion.
General's subagent-depth slider offers Off, 1–8, and Unlimited. It saves on release or
keyboard adjustment, and preserves an existing custom depth until adjusted. Reset to root is in
the working-directory picker. Instruction and skill sources are read only when expanded. Provider
search shares the list's top row with Add provider and is not available on add or detail screens.
Missing models/resources remain visibly unavailable rather than rebinding. Protection pickers
discover resources for the default directory; built-in instructions always remain. Response headers
freeze the model, effort (`medium` shown as a bare label) and start time. Boundary-anchored
preparation rows cover tools, skills, instructions and title, with truthful
running/completed/fallback/cancelled/interrupted outcomes. Preparation collapses when it settles, with a reduced-motion alternative, and can be reopened. Previously settled rows start collapsed.
All four primary-chat purposes default to Small and resolve through saved bucket mappings or an
exact provider/model override. Runtime uses saved choices only; unavailable choices are not rebound.
If no model resolves, skip the call with a warning instead of falling back to the main model;
selection failures retain only protected skills/instructions and all tools. Missing or failed
title generation uses the first-prompt fallback when it yields a title. The disclosure flags
settled issues and lets the reader expand or collapse the rows. Read-only tooltips load detail and resource pages
on demand, including model, elapsed
time, cost (unknown or estimated where applicable), and bounded provider-emitted reasoning and
output previews; reasoning is never inferred. Open tabs receive backend title metadata via
session status, including inactive tabs, without reading their transcripts. Without a published
title they keep the existing placeholder.
Before the first Send, New chat shows the current working directory with an explicit Edit action;
Settings owns the default. An existing empty chat also shows its current directory. Edit opens a
folder tree with an editable path and an explicit Select folder/Cancel decision; expanding or
selecting a tree row never applies a change.
An unset default resolves to the filesystem root. Changing the current path affects only the local
draft or the selected empty chat; changes in Settings do not overwrite an explicit directory.
Typing keeps the choice visible; the composer always uses “Ask Urd”. Acceptance locks the chat's directory,
including when provider setup fails before visible history. Changing a chat's directory
never changes the default.
Folder selection and instruction/skill inclusion share a headless Zag tree with Urd's own
row styling, keyboard navigation and focus treatment. Folder rows select; their chevrons expand
without selecting or saving. Direct path entry reveals another location. Directory children load
on expansion, not through a recursive filesystem scan. Truncated branches expose filtering on
demand. Select folder confirms the selected directory; uncommitted typed paths cannot silently
save the previous selection. Failed reads can be retried without losing the usable tree.
The combined Sources tree in setup and Settings shows directories even without discovered resources,
with typed instruction and skill files alongside them. Directory children load on expansion, with
paging for large branches; collapsing and reopening refreshes a folder listing. Discovery previews
poll independently. External discovered resources remain visible without enabling unrestricted
browsing outside the working directory. Checkboxes mean included, with mixed states for exceptions.
Folder toggles atomically apply inherited location rules to both resource types, including future
sources, rather than enumerating only visible descendants. Existing category-specific differences
remain intact and visible as mixed until explicitly changed. Individual source toggles affect their
resource type. Filename exclusions, location exceptions and saved paths absent from the current scan
remain actionable; expanding a source never changes its inclusion. Filename rules remain accurately
labeled and available on demand. Source changes save immediately through operation-based preferences
updates so unrelated rules from another client are not overwritten.
Unknown directory saves block Send until an explicit snapshot read confirms the current
directory; writes are never automatically repeated.
The composer gives the caret its new line immediately as the top edge eases into place.
Sending or deleting a multiline draft clears the text immediately, then returns the spare height
without moving the toolbar. Reduced motion makes both size changes instant.
On mobile the workspace fits above the keyboard. Readers keep their place in the transcript;
those at the bottom still see the latest message. When typing at the end of a long draft, the
last line stays visible unless the user has scrolled up. Tapping Send keeps the input focused.
Enter in the composer remains opportunistic steering while work is active; Shift+Enter inserts a newline. Unclaimed inputs form a quiet, compact queue at the
transcript tail. Once a request claims an input, its preview moves to Preparing, including during
startup and post-compaction pruning. It becomes a transcript message only when the send attempt
starts. Hovering a row or focusing its controls reveals removal and preview actions;
touch devices show these actions permanently. Uncertain removals keep their explicit status and Check
action visible. A small chevron expands long previews on request; claimed inputs cannot be removed.
Removal never stops active work. With an empty composer, an eligible idle conversation offers Continue
instead of Send, without adding a user message. Continue journals its exact operation before dispatch;
reload checks receipts, and an
uncertain result offers explicit check/retry without clearing a newer draft. Interrupt holds the
execution tree and its queued inputs. The same play/stop control offers Resume immediately;
there is no separate End paused run action. Resume preserves the draft and releases queued inputs
once cancellation cleanup finishes safely. Enter with a draft still queues it without resuming an
interrupted session. Interrupt can cancel a pending Resume. The composer keeps its model
and reasoning pickers and one play/stop control visible on one row at every width. Idle Play sends
a draft or invokes an eligible Continue; an initial empty chat cannot start. An explicitly
interrupted chat offers Resume even with a draft. Active work always shows Stop, including while
typing a steering message. A filled square means agent work; an
outlined square means the execution is parked waiting for background tools. In primary and child
chats, the conversation tail shows the current phase after 320ms of otherwise quiet work, above
queued messages. Drafts, pending or running foreground tools and visible streaming output already
show progress. Leading whitespace does not dismiss a model wait. Running background calls do not
hide the current phase, including a wait on those calls. A batch's bracket normally closes at its
last call; during a quiet wait the lower bend extends to the phase label and folds back when work
resumes. A standalone line does the same outside a batch. Reduced
motion keeps the indicator static. Elapsed time appears after three seconds of the measured phase,
using the confirmed working-time breakdown rather than a new Activity request. A question alone
does not count as work. Provider waits and pauses take precedence. Hover or focus Stop to
see the current Activity, including active calls and work nested under their delegations. On touch
screens, tap the separate Activity button to open the panel without stopping the execution. The composer
reads live Activity only while the overlay is open, scoped to the execution shown by Stop. A call's
leading icon becomes its Stop control on hover or keyboard focus, without shifting the row. An
accepted call stop shows **Stopping…** until that call leaves the live list. The main Stop button
still interrupts the whole execution tree. Control clicks acknowledge intent immediately without
waiting for cancellation cleanup. Resume admission is serialized behind its targeted Interrupt
acknowledgement, not behind the drain; a pending Resume remains interruptible. The old owner stays
fenced until it has drained, so a responsive control never starts overlapping work. Send,
Continue and Resume expose Interrupt from initiation, before an execution ID or the initiating
request's acknowledgement. Local preparation/upload can be cancelled while preserving the draft;
submitted commands use their exact operation identity. An exact operation remains interruptible
while the event stream reconnects, but an unconfirmed request does not establish remote cleanup.
Without an operation identity, execution-only Stop still requires confirmed, available session
state; recovery-fenced work is not silently retargeted.
The play/stop control has a muted tile, a 32px desktop target and a 10px stop symbol. Its
right and bottom insets are equal, with a tighter corner radius than the surrounding composer.
Brief play/stop shape transitions respect reduced motion; activity does not animate continuously.
Pending controls remain focusable but unavailable, so state changes preserve keyboard focus.
A press begun on one action or execution cannot activate another after a state change.
More options holds session details; these never crowd or wrap the toolbar.
Right-click a chat tab or press Shift+F10 on it and choose **Snooze…**. Scroll or drag the day,
hour and minute wheels, or use the arrow keys. Each wheel stops at the ends of its range without
rolling over to the next unit. The wheels default to 9:00 am local time tomorrow and show the
return time before you confirm. Only idle chats with no pending work can be snoozed.
History, drafts and shared tab order are retained.
The header moon lists snoozed chats and lets you restore them early. The deadline survives a
restart; a returning tab is not selected or focused, and no work starts.

The UI displays a bounded, navigable transcript with compact tool rows, on-demand input/output
inspection and Markdown rendering. The history API supports
anchored pages. Closing an idle chat from its tab permanently deletes its backend session;
closing the browser does not. Components and effects stay with their feature; hooks are
extracted for actual responsibilities, not a state framework.

Click or tap a user message to edit inline. The native Edit message button remains available
to keyboards and screen readers. Tab outlines the message; Enter or Space opens the editor.
In the editor, Enter/Save stops current work, awaits cleanup, replaces that message and
the later conversation, then starts a response with the currently selected model/reasoning
settings. Shift+Enter inserts a newline; Escape/Cancel leaves history untouched.
There is no confirmation or undo. Following a link or dragging to select text does not
open the editor. Opening it does not stop work or alter the normal composer draft.
Images can be pasted into the edit draft or removed from it before Save; pending inputs
are not edited through this feature.

`MessageEditing` owns inline drafts and exact Save journals through workspace persistence,
independently of mounted/virtualized rows. A missing acknowledgement stays uncertain; receipt
lookup and explicit Retry save preserve the original operation, text and model. Pending
Save blocks new Send, and cancellation is unavailable once Save is dispatched. Reload checks
receipts rather than blindly repeating edits. `workspace/WorkspaceState.ts` owns the saved-state
version; incompatible browser state is discarded, not migrated. This is separate from the
durable database's migration policy.

Right-click a chat tab or press Shift+F10 and choose **Pin tab** or **Unpin tab**. Pinned
chats keep a colour-filled tab with initials on the left, with their full title available on hover or focus.
Pinning appends to the pinned group; unpinning puts the tab before the other regular tabs.
Neither changes the active chat or its draft. Tab order and pins follow the Urd host across
connected clients and restarts, including while a pinned chat is snoozed. Active chat, drafts and
reading position stay client-local. Existing browser-only layouts are not imported: the shared
layout starts in creation order with no pins. Browser drafts and command journals still load.

Scroll through overflowing tabs with the mouse wheel or a horizontal swipe. Scrolling does
not switch chats, and touch swipes never reorder tabs. To reorder, drag with a mouse or
focus a tab and use Alt+Shift+Left/Right to move it within its group. Reordering does not
pin or unpin a tab.
The held tab follows the pointer; neighbours move aside when its facing edge crosses
their midpoint, without waiting for release. Stable layout geometry prevents jitter;
short sibling transitions respect reduced motion. At strip edges the held tab stays
visible while overflowing content scrolls beneath it. Small mouse movements remain clicks.

Only release inside the strip submits a new order to the host. The moving tab settles immediately;
a stale change restores the host's layout rather than overwriting another client's edit. Arrangement
is unavailable while disconnected and unconfirmed edits are not replayed. Escape, outside release,
pointer cancellation, lost capture, blur and external layout changes cancel the preview.
There is no native drag payload to insert into the composer. Normal arrow/Home/End
navigation and Delete-to-close remain available.

The composer shows compact context used/limit and accumulated agent working time (idle gaps excluded).
Context can be measured, estimated or last measured; estimates are marked `~` and unavailable usage or limits display `?`.
Working time appears before cost and context on the right once work starts. It shows seconds below
one minute, whole minutes below one hour, then hours and minutes, always rounded down. It survives
reload and history edits; interrupted runs have unknown duration, displayed as a lower bound rather
than counting host downtime. Only the visible working chat ticks locally.
Its on-demand popover uses a colour-coded distribution strip and one-column category totals.
Zero-time categories are omitted; positive durations below one minute display `<1m` in the summary.
Model, Tools, Background wait and Retry wait can reveal a nested breakdown with finer duration
precision. Agent overhead covers measured preparation and cleanup. An unknown interruption duration
is not assigned a fictitious amount. Model phases describe observed provider output, not hidden computation.
Nested detail supports hover, focus and deliberate click/tap activation without changing selection.
It opens beside the summary when space permits. Narrow layouts require deliberate activation and
show a detail view with Back; Escape dismisses the detail before its parent. Overlapping tool time
counts once per agent, and background wait measures only time spent blocking that agent, not background
calls' whole lifetimes. Direct human-answer waits are excluded from measured primary time; a parent
blocked on a subagent still counts that delegation as tool wait. The backend owns attribution; legacy
time without measured phases shows as **Breakdown unavailable** rather than being reconstructed. Each child records
its own phases. The parent popover loads their combined Agent time on demand, separately
from Wall time: concurrent descendants can each contribute, and their time is not added
to the headline.
Unselected, unpinned chats that are running, waiting for tools or compacting move out of the tab
strip. The far-left **Working sessions** badge counts the off-strip chats and the selected working
chat joined to the button, independently of metrics. Briefly hover the icon to open the menu without
moving focus. It stays open while the pointer moves into it. Click, tap or keyboard activation on
the icon or joined title cycles through working chats in saved tab order, wrapping after the last.
This dismisses the menu; hover the icon or press Arrow Down to pick a chat directly. The selected
working chat joins the Working sessions button once its transcript is shown. A queued Send alone
does not move a tab.
After a successful run, an unpinned tab returning from Working sessions goes to the far right
without switching chats. Drag or use the reorder shortcut to move it from there. Pinned
chats and chats waiting for an answer stay in their existing groups. Switching to another
working chat reuses the joined slot: its new title slides in slightly from the right and fades in,
whether selected by cycling or from the menu. The slot grows with the title and leaves room for
regular tabs; a tooltip reveals truncated titles. Tabs animate into and out of the strip, respecting
reduced motion. The menu button stays available while a tab is joined, even when no other chats
are working.
Docking a working tab does not change the saved order; a finished tab's return does. The menu
uses the same rows and keyboard navigation as the tab context menu, with the chat name, working
time and API-equivalent cost on one line.
The cost is not a billing total. Uncertain values have a dotted underline;
the accessible label explains why.
Opening the menu does not fetch snapshots or usage reports. A single local clock updates live time
only while its rows are visible.
Chats with an unanswered question lead the unpinned strip, in saved order, until the question
clears. Pins and the joined working slot keep their places. Drag and keyboard reordering stay
within each group while questions are pending. A question, a finished run or unconfirmed activity
can bring a chat back to the strip without switching chats or moving focus out of the composer.

The Chromium workspace fixture checks first render with three busy rows and rejects any dropdown
snapshot or usage requests. In a controlled loopback comparison, the former menu issued six
requests and showed values after 453 ms with a 400 ms response delay. With metrics already pushed,
the same three rows showed all values on the first render (8 ms from the keypress, zero reads).
These are fixture observations, not a cold-server or LAN benchmark.

Visible busy tabs replace Close with a pulsing activity dot and ignore Delete. A background completion
gets a checkmark until opened; hovering or focusing a completed tab reveals Close. Disconnected updates
do not create false completion markers or add tab icons. Completion markers last for this page lifetime.
A disconnected page shows its server address and reconnects automatically. Send waits for
the live connection; New chat and unsent drafts remain available. Intentional background suspension is not
reported as a connection failure. The chat list refreshes on host membership changes, focus and
reconnect, independently of which chats receive live status. It retries temporary failures from
startup onward and never removes a chat based on a partial read. Uncertain commands are never
replayed by reconnecting.

The close button and Delete request permanent closure without a dialog. If a run stopped but its
final status could not be saved, closure is available only once the server confirms cleanup.
The tab disappears immediately, but its draft and chat record are removed only after closure
is confirmed. When the selected tab disappears, the workspace selects the next surviving tab to its
right, then to its left, in the previous visible strip. If no tab survives, or there is no previous
strip to consult when restoring a missing chat, it opens New chat. The fallback never selects
chats in the Working sessions menu; opening them from the menu or a link still works.
A rejected close restores the tab. If the outcome is unclear, the workspace
checks whether the chat still exists. If the check fails, the tab stays hidden and **Check again**
retries only the check, not the close.
The workspace keeps open chats' local state in this browser tab's `sessionStorage`.
Ordinary draft edits update the command state synchronously, notify the owning pane rather than
rerendering the workspace, and write only that chat's draft record. A full workspace save folds in and
then removes stale draft records; a newer draft overlay is retained. Generated titles appear
immediately, but their cache writes share a 50 ms window. Hiding, freezing, leaving or
unmounting the workspace flushes pending titles. An abrupt exit can leave a stale cached
title until reconnect. Command journals synchronously save the latest complete workspace
before dispatch, superseding any pending title save. Queued Send retains its exact start target after enqueue acknowledgement;
queue-only Resume journals its release identity before dispatch. Both survive reload until bounded,
read-only receipt reconciliation and authoritative session observation establish their outcome.
A missing receipt does not authorize replay or prove that admission was prevented.
Failed reads/writes block commands and offer an explicit
retry. If cleanup alone fails after a successful save, the saved state remains usable
and cleanup can be retried. Storage access failures stay fail-closed until retry succeeds.
New chat keeps its own versioned `sessionStorage` record. Pasted images have local previews;
IndexedDB holds their bytes across navigation and reload, and files are uploaded only on first Send.
The first Send journals the prepared session ID, exact settings, text, image identities and model
before sending commands. Preparation and upload do not open a tab. Only a matching Accepted
receipt materializes the chat locally. If New chat is still selected, it acknowledges acceptance
and holds the composer until the measured transcript and tab can appear together. Focus transfers
only if it is still in New chat. Otherwise the accepted chat opens in the background. While a
first Send is in progress or uncertain the draft is read-only. A refusal leaves it editable with
the same content; after a lost acknowledgement reload checks without replaying.
An explicit retry uses the original preparation and submission identities. If the prepared session
was closed and its outcome cannot be checked, **Keep draft** retains the content and abandons the
closed operation. Storage failures block dispatch until retry succeeds.

For a new Send, repeated provider IDs in the editable selection are collapsed in first-seen
order. `null` still means Automatic and `[]` means none. Never repair frozen requests in place.
If Retry finds duplicates in a pre-dispatch attempt, return it to editing. When that choice
was inherited, keep its distinct providers rather than reverting to a possibly wider default.
If the original PUT contains duplicates, never replay it. When the host reports a prepared chat,
keep its ID even if the PUT acknowledgement was lost. A fresh Send checks the live directory and
providers before reusing it. For a malformed PUT, offer **Keep draft** on 404 only if the
preparation was never confirmed.

Once submission might have occurred, check the exact receipt and allow only the original
submission on explicit retry. Neither operation needs the provider list.

Browser state is separate from the backend database: incompatible or malformed saved workspace
shapes are discarded, not migrated. With a valid workspace, a malformed draft record affects
only its chat. The workspace names the chat and restores its last full snapshot. A malformed
current New chat journal is not silently discarded.
The current shape in [`WorkspaceState.ts`](../../source/ui/workspace/WorkspaceState.ts) preserves explicit model metadata
alongside placeholder/generated title provenance, so a generated backend title is not
mistaken for an unnamed tab. Incompatible earlier state is discarded.
The palette uses neutral black/charcoal surfaces and grey controls; semantic error
colours remain distinct. Transcript text uses the Markdown renderer. Saved tool rows open a shared
inspection card on whole-row hover, keyboard focus or touch tap, without taking focus on open.
Mouse clicks do not activate rows, and file titles are plain labels. Inspection stays attached to
the same visible call across row replacement while it is still hovered, focused or touch-open.
The card shows a tool-specific preview and a **Raw** disclosure. Only **Show more** requests the
full transcript; the request is abortable and scoped to the call and its history revision.

Subagent calls show the child title, model, context, elapsed assignment time and cost including
descendants. Visible rows refresh pending titles and live metrics. Scrolling changes the transcript
watch, not the confirmed execution used by tool rows, activity lines and pending inputs. Input
placement and queue commands still wait for the current window. Moving a subagent offscreen
stops its detail reads. A quick return preserves the two-second polling schedule. If the last
successful read is two intervals old or a refresh fails, the cached phase is labelled **Last
activity** until another read confirms it.
The single preview line shows the latest tool as a muted, read-only tool row or the latest output.
Background waits take priority; otherwise the standard activity line shows the current phase only
when there is no preview.
Selecting a resolved child opens its read-only transcript within the primary tab, including after
the child completes. The icon opens call details. Breadcrumbs
navigate back to the primary or an ancestor, and nested children open in turn. The tab's agent menu
lists live descendants on hover while the tab is busy. Use **Live agents** in the
busy tab’s context menu to open it explicitly. Each agent gets
one line in the tree, with its model, elapsed time and own cost inline after the title. The model
text uses a neutral-to-warm tint for the bucket assigned to the running agent (small, medium or
large); its tooltip and accessible label give the full model name and bucket. Own cost excludes
nested agents. Figures refresh while the menu is open; a dash means unavailable, `~` marks partial
cost and `≥` marks incomplete time.
The child composer displays its own
model, working time, cost and context when available. Messages, editing and manual compaction are
unavailable. Live child views refresh while visible; completed transcripts remain available
through their parent call.

A pending `ask_user` replaces the tab’s working dot with a steady `?` without selecting
or moving the tab. It stays until the last pending question is answered or withdrawn; a muted
`?` shows the last known state while updates are paused. One question at a time appears at the
end of the transcript and scrolls with it. When the question is below the viewport, **Jump to
latest** shows a solid `?` badge. Use the arrows to switch between pending questions. Suggested
answers submit on click; custom answers are always available without touching the composer draft.
Question and context use the shared Markdown renderer, including in answered tool inspection.
Choice labels show inline formatting without interactive links; selecting a choice returns its original text.
Only the primary agent can ask the user. Reload and reconnect read pending questions from the
running server; they do not resubmit an answer.

## Markdown rendering

The transcript renders self-contained typed Markdown blocks from the server on the same
virtual list as messages, tool rows and work disclosures. The browser does not parse Markdown
or load a separate window per message. `TranscriptMarkdown` retains source ranges for reading
anchors, preserves the link and image policies, and renders normal selectable HTML. Selection
is limited to mounted content. Browser regression tests exercise the composed viewport, including
streaming, subagent inspection, image layout, and held chat changes; see
[testing](testing.md) and [transcript architecture](../architecture/transcript.md).

Use `![Before](<C:/path to/before.png>)` in an assistant reply to show a local
screenshot inline. Relative paths use the session's working directory. Urd
captures PNG, JPEG, WebP and GIF files while the reply streams and keeps a copy
for history. Animated images play inline, and an unchanged image stays mounted
on compatible streaming updates. Missing or unsupported files leave an alt-text
fallback. Temporary read failures retry once automatically. Unlinked images and
attachments then offer **Retry**. If another visible image is using the decode
budget, **Load** can show the chosen image in its place without the two images
repeatedly trading places. Markdown images inside links keep the link as their
only control.
Local Markdown image capture does not apply to external URLs, user messages,
or tool-output text.

## Source layout

`source/ui/` is organised by feature, mirroring the backend's vocabulary. Each folder owns
its components, state, hooks and styles. A folder depends on what it composes, never on its
callers: only `main.tsx` imports `workspace/`, only `workspace/` imports `chat/`, and the
shared features (`sessions/`, `providers/`, `preferences/`, `usage/`, `markdown-rendering/`,
`controls/`, `http/`) import neither. Subfolders of `chat/` may use each other; the transcript
renders editable messages and prepass rows inline.

| Folder | Owns |
| --- | --- |
| `workspace/` | Application shell, persisted workspace state, commands and navigation; `tabs/` holds the tab strip. |
| `chat/` | One chat's view: `composer/`, `working-directory/`, `message-editing/`, `prepass/` and `transcript/` (viewport, row rendering and tool presentation). |
| `sessions/` | Session HTTP client, event stream and their hooks; `inputs/` and `transcript/` hold contract types. |
| `markdown-rendering/` | Shared render model, link policy and presentation styles. |
| `providers/`, `preferences/`, `usage/` | Their clients, contract types and feature UI; `settings/` composes the settings pages. |
| `controls/`, `folder-browser/`, `http/` | Shared popover/icon controls, folder browsing and request helpers. |

`tests/` mirrors this tree; shared fixtures and servers live in `tests/support/`.

## Where to save state

Use the existing profile preferences (`PreferencesClient` and `usePreferences`) for settings that
should follow the user across browsers, devices and the VS Code sidebar. Put validation and durable
writes in the profile backend, and use its snapshot rather than maintaining a second browser copy.
Keep effective defaults in the shared preferences code, not individual controls. Reuse the owning
subsystem for host or workspace settings that already have one.

Browser storage is for intentionally browser- or tab-local state, such as an unsent draft or a
reading position. Version the stored shape and discard incompatible records. Do not add imports
from obsolete browser settings; use the saved profile choice or the default.

## Workspace composition

`workspace/Workspace.tsx` connects the behavioral owners and renders the workspace shell.
It does not implement storage recovery, navigation or catalog request lifecycles.

| Owner | Responsibility and lifetime |
| --- | --- |
| `usePersistedWorkspace` | Owns the current workspace and synchronous updates, draft/root persistence, storage failures and explicit recovery. Its stable command access reads the latest state; successful-load identity changes only on read recovery, not ordinary edits. |
| `useWorkspaceNavigation` | Applies complete chat-list reads without replacing local drafts or a surviving selection, resolves explicit opens and deep links, chooses fallbacks from the last visible strip and synchronizes the URL. Null selection is the local New chat page. |
| `WorkspaceDiscovery` | Owns one paginated membership read at a time, coalesces invalidations and retries failed reads while visible. |
| `WorkspaceTabSync` | Reads shared order and pins on startup and reconnect, previews and serializes local changes, and reconciles host invalidations and conflicts without writing client-local chat state. |
| `useModelOptions` | Loads cached model options, starts automatic discovery at workspace startup and exposes recovery after a failure. `ModelOptions` orders option publication. |
| `useSessionEvents` | Owns the page-lifetime event stream, open-tab registrations, per-tab status and transcript frame routing. Routes membership invalidations and page lifecycle refreshes to discovery. |
| `WorkspaceCommands` | Owns existing-chat Send/Continue journals and retries, receipt reconciliation, pending-input removal and Stop across conversation switches. |
| `NewChatDraft` | Owns the browser-local draft and its first-Send journal, including preparation, upload, exact receipt reconciliation and promotion independent of navigation. |
| `Chat` | Composes the displayed transcript, status and composer from the applied board. A held switch keeps those together. `TranscriptSync` owns watches and retains bounded recent boards, not hidden chat DOM. |
| `ChatStatus` | Derives selection, Send eligibility and execution status from existing facts; it stores no additional state. |
| `WorkspaceTabProjection` | Partitions open sessions into the visible strip and the Working sessions menu without changing membership or live subscriptions. |
| `ChatTabs` | Renders the projected tabs and menu; owns tab interaction, focus restoration and active-tab scrolling. |

The workspace retains reading positions outside the keyed conversation view and
starts pending-receipt observation only after storage has been read successfully,
including recovery. A hidden chat's uncertain Send is still reconciled; switching
or closing views never cancels a dispatched command. Dependencies are passed
explicitly rather than through a global store or event bus.

## Toolchain and checks

Use Node **24.16.0** (`source/ui/.node-version`) and npm **11.13.0**
(`source/ui/package.json`); no global installation or PATH change is required.
Pinned tools are native TypeScript **7.0.2**, Oxlint **1.92.0** with
**oxlint-tsgolint 7.0.2006**, and independently Oxfmt **0.77.0**. Node type definitions
remain **24.19.2**. Rendering/build pins are **Preact 11.2.0**, **Vite 8.3.6** and
Playwright **1.65.0**, without React compatibility or compiler plugins. Keep optional
native packages installed. Node runs tests with native TypeScript stripping; strict
compilation is separate.

From `source/ui/`:

```powershell
npm ci --ignore-scripts --no-audit --no-fund
npm run check
npm test
npm run build
```

| Command | Boundary |
| --- | --- |
| `npm run check` | Formatter check, one combined native type-aware lint pass, then standalone strict compiler; direct CLI chain, no recursive npm calls. |
| `npm run format` / `npm run format:check` | Write formatting / check formatting without changes. |
| `npm run lint` / `npm run lint:fast` | Combined typed lint / syntax-only feedback. |
| `npm run typecheck` / `npm run typecheck:watch` | Strict compiler once / persistent watch. |
| `npm test` | Node unit tests discovered from `tests/**/*.test.ts`; no Chromium launch. For one file, use `node --test path/to/file.test.ts`. |
| `npm run test:browser` | Chromium checks for browser viewer input/layout and selected live UI behavior; requires Playwright Chromium (`npx playwright install chromium`). |
| `npm run build` / `npm run build:watch` | Bundle once / watch into `source/ui/dist`; neither runs a server. |
| `npm run test:integration` | Test-server and SDK-to-loopback-provider test; requires built UI assets and the Release backend test assembly. |
| `npm run dev:browser:host` | Explicit temporary test-server fixture host plus a credential-free loopback model fixture, never saved accounts. |

For an isolated UI fixture, run `node --test tests/browser/EditableMessage.cases.ts`.
To share the fixture server and Chromium across Node's isolated file workers, use:

```sh
node --test --test-global-setup=./tests/support/BrowserSuite.ts tests/browser/EditableMessage.cases.ts tests/browser/SubagentView.cases.ts
```

`BrowserSuite.ts` passes the fixture origin (`URD_UI_TEST_FIXTURES`) and Chromium WebSocket
endpoint (`URD_UI_TEST_CHROMIUM`) to the workers and closes both resources on teardown.
Each worker still owns its contexts. Custom launch options start a separate browser. Without
these variables the fixtures start and close their own resources. This optional runner does
not replace `npm run test:browser`.

Cross-process fixtures use the synthetic-secret test entrypoint, not production `Main` or the
native vault. Build `tests/Urd.Backend.Tests/Urd.Backend.Tests.csproj` in Release after building
UI assets; `URD_TEST_SERVER_ASSEMBLY` may select an isolated `Urd.Backend.Tests.dll` output.
Never use a personal profile as test data.

Formatting pins width 100, double quotes, trailing commas and two-space indentation.
Import/package sorting is disabled; generated `package-lock.json` is ignored by the
formatter. Generated `dist` is excluded from formatting, lint, compilation and Git.
Lint selects hook, accessibility, promise and a small set of bug rules, not whole
presets. Typed lint does not replace strict compilation: do not use experimental
`--type-check` or a JS-plugin bridge. Node tests remain linted; top-level
registrations explicitly use `void` because Node owns their completion. Async work
inside test bodies remains checked.

Normal named `preact/hooks` imports are qualified for conditional-hook and effect
checks. Aliased and namespace effect dependencies have gaps; do not claim general
Preact alias/namespace support. Keep the control-label rule's default input/textarea
exclusions: overriding them falsely flags valid external `<label htmlFor>`
associations. Unlabeled inputs need browser accessibility checks, not misleading
ARIA labels added to satisfy lint. Static checks alone do not prove accessibility.

Run verification locally. Build the UI before .NET so assets are staged with the
Server, then run the real-server integration test. Existing commit hooks remain
unchanged; no auto-stash, fix, build or test hooks are added.

## Building and inspecting the screen

Run `npm run build`, then restore/build the Release backend using
[the backend instructions](backend.md#prerequisite-and-commands), then
run `npm run test:integration`. The Server project copies `dist` into output/publish
`wwwroot`; backend-only builds do not run npm or require a UI bundle. Rebuild .NET
after a changed bundle to stage it. HTML is not cached; hashed assets are immutable.
Static requests still pass the loopback/Host/Origin gate, and API requests still
require the browser marker. Unknown API paths are not redirected to HTML.

The fixture launches the built Server with its own temporary data root and port
`0`, creates a custom no-auth connection to its owned loopback model endpoint, and
refreshes only that fixture's catalog. It exercises the real managed provider, SDK,
execution and SQLite path, not a production fake-client flag. For manual inspection,
run `npm run dev:browser:host` and open its printed Urd origin. This starts a development
host, not tests.
The manual `tests/support/TranscriptBaseline.ts` diagnostic has a stale schema seed and is not qualified as performance evidence. Requalify its seed SQL and version guard together before use; changing the guard alone is insufficient. Install pinned Chromium explicitly before running it.
Ctrl+C or POST to
the printed model origin's `/__shutdown` closes the fixture. Test-control routes
belong only to the fixture process, not Urd. Only owned processes/data are cleaned
up. Set `DOTNET_HOST_PATH` to a specific `dotnet` executable if needed; otherwise it
uses PATH. Explicit fixture termination is not evidence of graceful shutdown.
Neither command authorizes live provider/account requests.

## Conversation feedback

Execution feedback belongs in the scrollable transcript, directly after the latest entries,
not in a separate footer above the composer. Followers stay at the tail; readers keep their
position when feedback changes. Show one run status at a time. A recovery fault explains why
sending is blocked; an ordinary admission block does not imply a failure or require a restart.

The Context control reveals **Compact** on hover or keyboard focus and starts compaction directly.
Its tooltip shows context details and feedback, not actions. The control is also reachable from More
when the indicators overflow. When the server permits it, a request made during work queues until
execution and cleanup finish. Queued and running states come from the session snapshot; an
acknowledged queue does not block steering. Hover or focus the queued indicator to reveal **Cancel**.
After compaction starts, use **Stop** instead. During manual compaction, choose the next run’s model
and reasoning, then press Enter. The first queued prompt locks that selection;
later prompts use it and can be removed individually. Compaction keeps its original selection.
A failed or skipped compaction leaves the queue to run with the last usable context. Automatic
compaction keeps the current run’s selection and uses ordinary Enter steering.
Interrupt preserves the compaction and its queued prompts; terminal Stop retires both. The control
leaves composer drafts unchanged and does not automatically repeat a no-op or failure. The
browser control has no focus-instructions field; the HTTP operation still accepts optional focus.
Successful manual or automatic compaction adds a quiet **History compacted** entry; its summary
and token counts load on demand. While a response is preparing, any preparation rows already
shown under that marker are omitted from the transcript tail, which keeps the pending response
header. No-op and failure feedback is shown without adding a history boundary. There is no
not-sent input inspector in the workspace.

## Shared UI controls

`controls/Popover.tsx` owns anchored placement, viewport clamping and dismissal.
It uses the browser's manual top layer with entirely custom markup/styles, not OS
menus or dialogs; current browsers with the Popover API are required. Interactive
panels focus their initial control and return focus on Escape, but outside clicks
keep their destination. Action menus (`role="menu"`) share 32px rows, dividers between
adjacent actions, first-item focus and Arrow Up/Down, Home and End navigation.
`controls/OptionNavigation.ts` shares the index calculation with vertical pickers and
lists. Each control decides which options are eligible and keeps its own focus and
selection behavior.
Rich detail panels opt into the compact detail-card styles in `controls/overlays.css`.
Share padding, typography, headings and label/value styles where they fit. Keep
panel width, charts and interaction controls with the feature; these styles do
not change how a panel opens or takes focus.

`Tooltip` accepts formatted descriptive content and links it to the actual control
with `aria-describedby`; interactive details belong in `Popover`. Hints appear on
keyboard focus or brief hover, remain reachable across the gap and dismiss on Escape
or action. `IconButton` combines an accessible label, an icon and a custom hint.
Use a custom glyph when a feature has its own icon set. Do not add native `title`
hints or native select menus alongside these controls.

## Transport and selection ownership

- `source/ui/sessions/SessionClient.ts` maps to the
  [session HTTP contract](server.md#session-http-contract).
  Construction does no I/O; callers own selection, polling and reconciliation.
- Both clients share `http/Requests.ts`: the browser marker, no caching, omitted
  cookies, rejected redirects and status-preserving `RequestError`. Provider reads
  use saved connections/catalogs. Startup refreshes usable providers in the background, and
  newly usable providers discover models automatically. Ordinary provider changes reread the
  saved catalog. Retry is available after failed discovery; no timer or picker-opening refresh runs.
- Legacy Create, Stop and refresh send JSON `{}`; New chat uses the preparation route, then the
  ordinary submission route. Submission fields and opaque list cursors are preserved. Selection includes the full secret-free expected connection binding,
  model ID and optional reasoning effort, not lookup by mutable connection ID.
- Only reads accept cancellation. Commands never retry automatically, including
  missing receipts, malformed acknowledgements or disconnects. Tab changes cancel
  obsolete reads, not submitted work.
- HTTP failures preserve status and available JSON/text body, even when reading the
  error body fails. Stop's unavailable receipt stays in the 409 body. No failure
  becomes a fabricated refusal.
- Success requires JSON; Create also requires a nonempty GUID. Other records
  describe the wire contract, not general runtime validation. Receipt matching
  must cover the full original submission before resolving uncertainty or clearing
  a draft. Editing a draft while Send is pending must not let its later receipt
  clear the newer draft.
- Model/reasoning choice is fixed for an execution. Busy Send is steering with the
  active choice; conflicting selection is a durable `selectionLocked` refusal.
  Local unsent choices are not a separate mutable server-settings endpoint.
- `latestLlmSelection` is the initiating choice of the newest execution, active or
  settled. Null represents an empty session, not a fake model default for new
  Sends. Reasoning defaults to `high`, including when the submitted effort is null.
  ChatGPT and Copilot selectors use advertised per-model reasoning capabilities, including
  `minimal` and `max` only when supported. `extraHigh` maps to native `xhigh`, not `max`.
  Copilot Anthropic Messages also requires advertised adaptive thinking. An explicit empty
  capability list hides the picker without rewriting its saved choice. Missing ChatGPT metadata
  and OpenAI/custom ID-only catalogs retain the legacy `none`, `low`, `medium`, `high`,
  `extraHigh` choices; these do not claim model support. There is no provider-default option.
  See [provider reasoning policy](../features/providers.md#shared-model-requests).

The [context-choice alignment](../architecture/overview.md)
keeps future provider context modes separate from limits, Urd's context budget and
pricing. This slice adds no context-tier selector, inferred limit or silent history
truncation. Snapshots contain slim current facts; the history API pages transcript metadata,
and a transcript watch carries bounded visible content and control facts together.
