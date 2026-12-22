import type { RefObject, TargetedKeyboardEvent, TargetedWheelEvent } from "preact";
import type { WorkingSessionMetricsStore } from "../activity/WorkingSessionMetricsStore.ts";
import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { SubagentLink } from "../../chat/subagents/SubagentNavigation.ts";
import type { CloseTally } from "../../sessions/SessionClient.ts";
import type { LiveSubagent } from "../../sessions/SubagentCall.ts";
import type { TranscriptSync } from "../../sessions/transcript/TranscriptSync.ts";
import { sessionStatusLabels } from "../../sessions/SessionStatus.ts";
import type { ModelOption } from "../../providers/models/ModelOptions.ts";
import { Icon } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { isBusySessionStatus, type PendingQuestionStatus } from "../activity/SessionActivity.ts";
import { ChatSwitcher } from "./ChatSwitcher.tsx";
import { PinnedTabAvatar } from "./PinnedTabAvatar.tsx";
import { SubagentMenu, useSubagentMenu } from "./menus/SubagentMenu.tsx";
import { TabContextMenu } from "./menus/TabContextMenu.tsx";
import { moveTab, tabGroup, type TabMoveAnchor } from "./TabOrder.ts";
import { useTabCloseTally } from "./useTabCloseTally.ts";
import { useTabDrag } from "./useTabDrag.ts";
import { useTabMotion } from "./useTabMotion.ts";
import {
  WorkingSessionsMenu,
  type WorkingSessionsMode,
} from "./working-sessions/WorkingSessionsMenu.tsx";
import "./chat-tabs.css";

export interface ChatTab {
  id: string;
  title: string;
  pinned: boolean;
  status?: string | undefined;
  knownStatus?: string | undefined;
  questionStatus?: PendingQuestionStatus | undefined;
  closeAvailable: boolean;
  snoozeAvailable: boolean;
  closing: boolean;
}

export interface ChatTabsProps {
  compact?: boolean;
  tabs: readonly ChatTab[];
  activeId: string | null;
  animateChanges?: boolean;
  closingIds?: ReadonlySet<string>;
  opening?: { tabId: string; session: string; sync: TranscriptSync } | null;
  workingTabs?: readonly { id: string; title: string }[];
  metricsStore?: WorkingSessionMetricsStore;
  unread: ReadonlySet<string>;
  emptyFocusTarget: RefObject<HTMLButtonElement | null>;
  onOpen(id: string): void;
  workingTabId?: string | null;
  onOpenWorkingTab?(id: string): boolean;
  canArrange: boolean;
  onTogglePin(id: string): boolean;
  onClose(id: string): Promise<CloseTally | void>;
  onSnooze(id: string, until: string): Promise<string | null>;
  onReorder(id: string, anchor: TabMoveAnchor): boolean;
  modelOptions?: readonly Pick<ModelOption, "modelId" | "modelLabel">[];
  loadSubagents?(rootId: string, signal: AbortSignal): Promise<readonly LiveSubagent[]>;
  onOpenSubagent?(rootId: string, path: readonly SubagentLink[]): void;
}

function scrollTabs(event: TargetedWheelEvent<HTMLDivElement>) {
  if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey)
    return;
  const { currentTarget: strip, deltaMode, deltaX, deltaY } = event;
  // Leave horizontal trackpad gestures and scrolling inside tab menus to the browser.
  if (deltaX || !deltaY || (event.target instanceof Element && event.target.closest("[popover]")))
    return;
  const pixelsPerUnit =
    deltaMode === WheelEvent.DOM_DELTA_PAGE
      ? strip.clientWidth
      : deltaMode === WheelEvent.DOM_DELTA_LINE
        ? 16
        : 1;
  const start = strip.scrollLeft;
  strip.scrollLeft = start + deltaY * pixelsPerUnit;
  if (strip.scrollLeft !== start) event.preventDefault();
}

function updateTabStripEdges(strip: HTMLDivElement) {
  const { scrollLeft, scrollWidth, clientWidth, parentElement: frame } = strip;
  // Scroll offsets can be fractional even though scrollWidth and clientWidth are rounded.
  frame?.classList.toggle("has-tabs-left", scrollLeft > 1);
  frame?.classList.toggle("has-tabs-right", scrollWidth - clientWidth - scrollLeft > 1);
}

const noWorkingTabs: readonly { id: string; title: string; status?: string | undefined }[] = [];
const arrangementGroup = (tab: ChatTab) => tabGroup(tab.pinned, !!tab.questionStatus);
const tabButtonId = (id: string) => `tab-${id}`;

export function ChatTabs({
  compact = false,
  tabs,
  activeId,
  animateChanges = true,
  closingIds,
  opening,
  workingTabs = noWorkingTabs,
  metricsStore,
  unread,
  emptyFocusTarget,
  onOpen,
  workingTabId,
  onOpenWorkingTab,
  canArrange,
  onTogglePin,
  onClose,
  onSnooze,
  onReorder,
  modelOptions,
  loadSubagents,
  onOpenSubagent,
}: ChatTabsProps) {
  const openingSession = opening?.session;
  const sync = opening?.sync;
  const [, invalidateOpening] = useState(0);
  const openingFailed = !!(sync && openingSession && sync.read(openingSession).error);
  useLayoutEffect(() => {
    if (!sync || !openingSession) return;
    let failed = openingFailed;
    const update = () => {
      const next = !!sync.read(openingSession).error;
      if (next === failed) return;
      failed = next;
      invalidateOpening((version) => version + 1);
    };
    const unsubscribe = sync.listen(openingSession, update);
    update();
    return unsubscribe;
  }, [sync, openingSession, openingFailed]);
  const tabList = useRef<HTMLDivElement>(null);
  const workingSlot = useRef<HTMLDivElement>(null);
  const workingToggle = useRef<HTMLButtonElement>(null);
  const closeTally = useTabCloseTally(emptyFocusTarget);
  const tabFocusRequest = useRef<string | null>(null);
  const attachedTab = tabs.find((tab) => tab.id === workingTabId);
  const backgroundWorkingTabs = workingTabs.filter(({ id }) => id !== attachedTab?.id);
  // Advance from the latest request even if the previous transcript is still on screen.
  const openingId = openingFailed ? undefined : opening?.tabId;
  const openingIndex = openingId ? workingTabs.findIndex(({ id }) => id === openingId) : -1;
  const cycleIndex =
    openingIndex >= 0 ? openingIndex : workingTabs.findIndex(({ id }) => id === attachedTab?.id);
  const nextIndex = cycleIndex + 1 < workingTabs.length ? cycleIndex + 1 : 0;
  const cycleTarget = nextIndex === cycleIndex ? undefined : workingTabs[nextIndex]?.id;
  const lastAttachment = useRef<{ title: string; exitWidth?: number } | null>(null);
  // Keep the outgoing width as the exit label has no status or action controls.
  const departingWidth = attachedTab
    ? undefined
    : workingSlot.current?.querySelector(".chat-tab")?.getBoundingClientRect().width;
  useLayoutEffect(() => {
    if (attachedTab) lastAttachment.current = { title: attachedTab.title };
    else if (lastAttachment.current && departingWidth !== undefined)
      lastAttachment.current.exitWidth = departingWidth;
  }, [attachedTab, departingWidth]);
  const stripTabs = attachedTab ? tabs.filter((tab) => tab !== attachedTab) : tabs;
  // Compact layouts keep the full menu order for keyboard navigation, but mount just one tab.
  const slots = compact ? stripTabs.filter(({ id }) => id === activeId) : stripTabs;
  const stripIds = slots.map((tab) => tab.id);
  const renderedTabs = attachedTab ? [attachedTab, ...slots] : slots;
  const tabOrder = compact ? tabs : renderedTabs;
  const [switcherOpen, setSwitcherOpen] = useState(false);
  const [workingMenu, setWorkingMenu] = useState<WorkingSessionsMode>(null);
  const [announcement, setAnnouncement] = useState("");
  const [context, setContext] = useState<{
    id: string;
    anchor: RefObject<HTMLElement | null>;
  } | null>(null);
  const drag = useTabDrag(
    slots.map((tab) => ({ id: tab.id, group: arrangementGroup(tab) })),
    (id, drop) => {
      if (!drop) {
        motion.captureReorder(id)?.(stripIds);
        return;
      }
      reorder(id, drop.beforeId, true);
      focusTab(id);
    },
    canArrange && !compact,
  );
  useLayoutEffect(() => {
    const strip = drag.strip.current;
    if (strip) updateTabStripEdges(strip);
  });
  useLayoutEffect(() => {
    const strip = drag.strip.current;
    const frame = strip?.parentElement;
    if (!strip || !frame) return;
    const resize = new ResizeObserver(() => {
      frame.style.setProperty(
        "--tab-scrollbar-height",
        `${strip.offsetHeight - strip.clientHeight}px`,
      );
      updateTabStripEdges(strip);
    });
    resize.observe(strip);
    return () => resize.disconnect();
  }, [drag.strip]);

  const focused = document.activeElement;
  const focusedTabId =
    focused?.matches('[role="tab"]') && tabList.current?.contains(focused)
      ? focused.closest<HTMLElement>("[data-tab-id]")?.dataset.tabId
      : null;
  useLayoutEffect(() => {
    if (!focusedTabId || document.activeElement !== document.body) return;
    if (closingIds?.has(focusedTabId)) {
      // The compact tab mounts only once its transcript is ready.
      if (compact && opening) {
        tabFocusRequest.current = opening.tabId;
        return;
      }
      const next = opening && document.getElementById(tabButtonId(opening.tabId));
      (selectedTab() ?? next ?? emptyFocusTarget.current)?.focus({ preventScroll: true });
      return;
    }
    // A remote move may replace the focused tab or move it into Working sessions.
    const tab = document.getElementById(tabButtonId(focusedTabId));
    (tab ?? workingToggle.current ?? selectedTab())?.focus({ preventScroll: true });
  });
  useLayoutEffect(() => {
    if (!activeId || tabFocusRequest.current !== activeId) return;
    tabFocusRequest.current = null;
    if (
      document.activeElement === workingToggle.current ||
      document.activeElement === document.body
    )
      selectedTab()?.focus({ preventScroll: true });
  }, [activeId]);

  const subagents = useSubagentMenu();
  const { target, close: closeMenu } = subagents;
  const dragging = drag.draggedId !== null;
  const motion = useTabMotion({
    strip: drag.strip,
    slot: workingSlot,
    launcher: workingToggle,
    ...(closingIds && { closingIds }),
    layout: JSON.stringify(
      slots.map(({ id, title, pinned, status, questionStatus }) => [
        id,
        title,
        pinned,
        status,
        questionStatus,
      ]),
    ),
    stripIds,
    working: backgroundWorkingTabs.map(({ id }) => id).join(","),
    attached: attachedTab?.id ?? null,
    activeId,
    dragging,
    enabled: animateChanges && !compact,
  });
  const menuTab = target && tabs.find((tab) => tab.id === target.rootId);
  const menuUnavailable =
    !!target && (!isBusySessionStatus(menuTab?.status) || (compact && target.rootId !== activeId));
  const contextTab =
    context && (!compact || context.id === activeId) && tabs.find((tab) => tab.id === context.id);
  useLayoutEffect(() => {
    if (dragging || menuUnavailable || workingMenu || switcherOpen) closeMenu();
  }, [dragging, menuUnavailable, workingMenu, switcherOpen, closeMenu]);
  useLayoutEffect(() => {
    if (!tabs.length) setSwitcherOpen(false);
  }, [tabs.length]);
  useLayoutEffect(() => {
    if (context && (dragging || !contextTab || !context.anchor.current?.isConnected))
      setContext(null);
  }, [context, contextTab, dragging]);

  const longPress = useRef<number>(undefined);
  function cancelLongPress() {
    window.clearTimeout(longPress.current);
  }
  useLayoutEffect(() => cancelLongPress, [activeId]);

  function openTabMenu(id: string, button: HTMLButtonElement) {
    cancelLongPress();
    closeMenu();
    setSwitcherOpen(false);
    setContext({ id, anchor: { current: button } });
  }

  function finishSnooze(anchor: RefObject<HTMLElement | null>) {
    setContext((current) => (current?.anchor === anchor ? null : current));
    requestAnimationFrame(restoreTabFocus);
  }

  function openWorkingTab(id: string, focus: "tab" | "launcher") {
    if (onOpenWorkingTab) {
      const watching = onOpenWorkingTab(id);
      tabFocusRequest.current = watching && focus === "tab" ? id : null;
    } else {
      onOpen(id);
      if (focus === "tab") focusTab(id);
    }
    workingToggle.current?.focus({ preventScroll: true });
  }

  function selectedTab() {
    return tabList.current?.querySelector<HTMLButtonElement>('[role="tab"][aria-selected="true"]');
  }

  function restoreTabFocus() {
    if (document.activeElement !== document.body) return;
    (selectedTab() ?? emptyFocusTarget.current)?.focus({ preventScroll: true });
  }

  function focusTab(id: string) {
    requestAnimationFrame(() => {
      const tab = tabList.current?.querySelector<HTMLButtonElement>(
        `#${CSS.escape(tabButtonId(id))}`,
      );
      (tab ?? workingToggle.current)?.focus({ preventScroll: true });
      const strip = drag.strip.current;
      const slot = tab?.closest<HTMLElement>(".chat-tab");
      if (!strip || !slot || slot.offsetParent !== strip) return;
      // Reveal the committed slot, not the tab's transient position during a spring.
      const left = slot.offsetLeft;
      const right = left + slot.offsetWidth;
      if (left < strip.scrollLeft) strip.scrollLeft = left;
      else if (right > strip.scrollLeft + strip.clientWidth)
        strip.scrollLeft = right - strip.clientWidth;
    });
  }
  async function closeTab(id: string, source: "tab" | "switcher" = "tab") {
    const closingTab = source === "tab" ? document.getElementById(tabButtonId(id)) : null;
    const gesture = animateChanges ? closeTally.capture(closingTab) : null;
    if (source === "tab") {
      setSwitcherOpen(false);
      closingTab?.focus({ preventScroll: true });
    } else if (tabs.length === 1) {
      emptyFocusTarget.current?.focus({ preventScroll: true });
    }
    const receipt = await onClose(id);
    if (receipt && gesture && closeTally.confirm(receipt, gesture))
      setAnnouncement(`${receipt.count} closed today`);
  }
  const activeTitle = tabs.find((tab) => tab.id === activeId)?.title;
  useLayoutEffect(() => {
    const strip = drag.strip.current;
    if (!strip || activeId === null) return;
    const revealActive = () => {
      if (strip.classList.contains("is-reordering")) return;
      strip
        .querySelector(`#${CSS.escape(tabButtonId(activeId))}`)
        ?.closest(".chat-tab")
        ?.scrollIntoView({ block: "nearest", inline: "nearest" });
    };
    let width: number | undefined;
    const observer = new ResizeObserver(([entry]) => {
      if (!entry || entry.contentRect.width === width) return;
      width = entry.contentRect.width;
      revealActive();
    });
    observer.observe(strip);
    return () => observer.disconnect();
  }, [activeId, activeTitle, attachedTab?.id, drag.strip]);

  function reorder(id: string, beforeId: string | null, fromDrag = false) {
    const next = moveTab(stripTabs, id, beforeId);
    if (next === stripTabs && !fromDrag) return;
    const settle = motion.captureReorder(id);
    if (next === stripTabs) {
      // Let edge pressure release even if the user drops back in the starting slot.
      settle?.(stripIds);
      return;
    }
    const index = next.findIndex((tab) => tab.id === id);
    const moved = next[index]!;
    const group = arrangementGroup(moved);
    const following = next[index + 1];
    const preceding = next[index - 1];
    const anchor =
      following && arrangementGroup(following) === group
        ? { beforeId: following.id }
        : preceding && arrangementGroup(preceding) === group
          ? { afterId: preceding.id }
          : null;
    if (anchor && onReorder(id, anchor)) {
      settle?.(next.map((tab) => tab.id));
      setAnnouncement(`${moved.title}, position ${index + 1} of ${next.length}`);
    } else if (fromDrag) settle?.(stripIds);
  }

  function renderTab(tab: ChatTab, attached = false) {
    const { id, title, pinned, status, knownStatus, questionStatus, closeAvailable, closing } = tab;
    const busy = isBusySessionStatus(status);
    const canShowAgents = busy && !!loadSubagents && !!onOpenSubagent;
    const questionLabel =
      closing || !questionStatus
        ? null
        : questionStatus === "last-known"
          ? "Updates paused; last observed answer needed"
          : "Answer needed";
    const shortcuts = canArrange && !attached ? ["Alt+Shift+ArrowLeft Alt+Shift+ArrowRight"] : []; // gitleaks:allow -- public keyboard shortcuts, not a credential
    if (attached || compact) shortcuts.push("ArrowDown");
    if (closeAvailable) shortcuts.push("Delete");
    shortcuts.push("Shift+F10");
    const pausedBusy = status === "updates-paused" && isBusySessionStatus(knownStatus);
    const hasActivitySlot = !!questionLabel || busy || pausedBusy;
    const completed = !questionLabel && status === "idle" && unread.has(id) && id !== activeId;
    const lastKnownLabel = knownStatus ? (sessionStatusLabels[knownStatus] ?? knownStatus) : null;
    const statusLabel = closing
      ? "Closing…"
      : completed
        ? "Completed"
        : status === "updates-paused" && lastKnownLabel
          ? `Updates paused; last observed ${lastKnownLabel}`
          : status
            ? (sessionStatusLabels[status] ?? status)
            : null;
    const indicatorStatus =
      status === "updates-paused" &&
      ["paused", "failed", "fenced", "needs-attention", "faulted-can-close"].includes(
        knownStatus ?? "",
      )
        ? knownStatus
        : status;
    const indicator =
      indicatorStatus === "paused" ? (
        <Icon name="pause" />
      ) : indicatorStatus === "failed" || indicatorStatus === "faulted-can-close" ? (
        "!"
      ) : indicatorStatus === "fenced" ? (
        "⊘"
      ) : indicatorStatus === "needs-attention" ? (
        "?"
      ) : indicatorStatus &&
        !busy &&
        indicatorStatus !== "idle" &&
        indicatorStatus !== "updates-paused" ? (
        "?"
      ) : null;
    const openingHere = id === openingId;
    const openError = id === opening?.tabId && openingFailed ? "Could not open" : null;
    const tabLabel = [
      title,
      openError,
      pinned ? "Pinned" : null,
      questionLabel,
      !questionLabel || indicator ? statusLabel : null,
    ]
      .filter(Boolean)
      .join(", ");
    const hoverAgents =
      canShowAgents && !dragging && !context && !workingMenu && !switcherOpen
        ? (event: PointerEvent) => {
            const tab = (event.currentTarget as Element)
              .closest(".chat-tab")
              ?.querySelector<HTMLButtonElement>('[role="tab"]');
            if (tab) subagents.hover(id, tab, event);
          }
        : undefined;
    const tabButton = (
      <button
        type="button"
        id={tabButtonId(id)}
        role="tab"
        aria-label={tabLabel}
        aria-description={
          attached && cycleTarget ? "Activate to cycle working sessions." : undefined
        }
        aria-selected={id === activeId}
        aria-busy={closing || openingHere}
        aria-controls="chat-view"
        aria-haspopup="menu"
        aria-expanded={context?.id === id || (compact && !attached && switcherOpen)}
        aria-keyshortcuts={shortcuts.join(" ")}
        tabIndex={id === (activeId ?? tabs[0]?.id) ? 0 : -1}
        onPointerDown={(event) => {
          if (event.button === 0) closeMenu();
          if (compact && event.pointerType === "touch") {
            // Not all touch browsers dispatch contextmenu on a held button.
            cancelLongPress();
            if (!event.isPrimary) return;
            const button = event.currentTarget;
            longPress.current = window.setTimeout(() => {
              if (button.isConnected) openTabMenu(id, button);
            }, 500);
          } else if (canArrange && !attached && !compact) {
            motion.cancelMotion();
            drag.start(event, id);
          }
        }}
        onPointerUp={compact ? cancelLongPress : undefined}
        onPointerCancel={compact ? cancelLongPress : undefined}
        onDragStart={(event) => event.preventDefault()}
        onClick={() => {
          // Releasing a long press can still synthesize a click on the tab.
          if (compact && context?.id === id) return;
          if (compact && !attached) {
            setSwitcherOpen(!switcherOpen);
            return;
          }
          setSwitcherOpen(false);
          if (attached && cycleTarget) {
            setWorkingMenu(null);
            openWorkingTab(cycleTarget, "tab");
            return;
          }
          tabFocusRequest.current = null;
          onOpen(id);
        }}
        onContextMenu={(event) => {
          if (dragging) return;
          event.preventDefault();
          openTabMenu(id, event.currentTarget);
        }}
        onKeyDown={(event) => {
          if (dragging) return;
          if (event.key === "ContextMenu" || (event.shiftKey && event.key === "F10")) {
            event.preventDefault();
            if (!event.repeat) openTabMenu(id, event.currentTarget);
          } else if ((attached || compact) && event.key === "ArrowDown") {
            event.preventDefault();
            if (attached) setWorkingMenu("explicit");
            else setSwitcherOpen(true);
          } else if (event.key === "Delete" && !event.repeat) {
            event.preventDefault();
            if (closeAvailable) void closeTab(id);
          }
        }}
      >
        <span
          class="tab-label"
          onPointerEnter={questionLabel ? hoverAgents : undefined}
          onPointerLeave={hoverAgents && questionLabel ? subagents.leave : undefined}
        >
          {pinned ? (
            <PinnedTabAvatar id={id} title={title} />
          ) : (
            <span class="tab-title">{title}</span>
          )}
          {openError && (
            <span class="tab-open-error" aria-hidden="true">
              {pinned ? "!" : openError}
            </span>
          )}
          {indicator && (
            <span class={`tab-status status-${indicatorStatus}`} aria-hidden="true">
              {indicator}
            </span>
          )}
        </span>
        {hasActivitySlot && (
          <span class="tab-end-slot" aria-hidden="true" title={questionLabel ?? undefined}>
            {questionLabel ? (
              <span
                class={`tab-question-marker ${questionStatus === "last-known" ? "is-last-known" : ""}`}
              >
                ?
              </span>
            ) : busy ? (
              <span class="activity-dot" />
            ) : null}
          </span>
        )}
        {pinned && completed && (
          <span class="tab-pin-completed" aria-hidden="true">
            <Icon name="check" />
          </span>
        )}
      </button>
    );
    return (
      <div
        key={id}
        data-tab-id={id}
        data-tab-group={arrangementGroup(tab)}
        data-opening={openingHere || undefined}
        class={`chat-tab ${id === activeId ? "is-active" : ""} ${drag.draggedId === id ? "is-dragging" : ""} ${completed ? "has-unread" : ""} ${context?.id === id ? "is-context-target" : ""} ${pinned ? "is-pinned" : ""}`}
        onPointerEnter={!questionLabel ? hoverAgents : undefined}
        onPointerLeave={hoverAgents && !questionLabel ? subagents.leave : undefined}
      >
        {pinned || attached ? (
          <Tooltip
            content={
              openError
                ? `${title} · ${openError}`
                : indicatorStatus === "paused"
                  ? `${title} · ${statusLabel}`
                  : title
            }
            placement="below"
            canOpen={() => {
              if (!attached) return true;
              const label = document.getElementById(tabButtonId(id))?.querySelector(".tab-title");
              return !!label && label.scrollWidth > label.clientWidth;
            }}
            disabled={dragging || (target?.rootId === id && target.explicit) || context?.id === id}
          >
            {tabButton}
          </Tooltip>
        ) : (
          tabButton
        )}
        {!pinned && !hasActivitySlot && (
          <div class="tab-end-slot">
            {completed && (
              <span
                class="tab-activity-slot tab-completion-marker"
                role="img"
                aria-label="Completed"
              >
                <Icon name="check" />
              </span>
            )}
            <IconButton
              icon="close"
              class="close-tab"
              label={closing ? "Closing chat…" : `Close ${title}`}
              disabled={!closeAvailable}
              hint={
                closing ? (
                  "Closing chat…"
                ) : closeAvailable ? (
                  <>
                    Close chat permanently <kbd>Delete</kbd>
                  </>
                ) : (
                  "Close unavailable"
                )
              }
              placement="below"
              onClick={() => void closeTab(id)}
            />
          </div>
        )}
      </div>
    );
  }

  function navigateTabs(event: TargetedKeyboardEvent<HTMLDivElement>) {
    if (dragging || !(event.target instanceof HTMLElement) || !event.target.matches('[role="tab"]'))
      return;
    const focused = event.target.closest<HTMLElement>("[data-tab-id]")?.dataset.tabId;
    if (event.altKey && event.shiftKey && ["ArrowLeft", "ArrowRight"].includes(event.key)) {
      event.preventDefault();
      if (!canArrange) return;
      const from = stripTabs.findIndex((tab) => tab.id === focused);
      const to = from + (event.key === "ArrowLeft" ? -1 : 1);
      if (
        from >= 0 &&
        to >= 0 &&
        to < stripTabs.length &&
        arrangementGroup(stripTabs[from]!) === arrangementGroup(stripTabs[to]!)
      ) {
        reorder(
          focused!,
          event.key === "ArrowLeft" ? stripTabs[to]!.id : (stripTabs[to + 1]?.id ?? null),
        );
        focusTab(focused!);
      }
      return;
    }
    if (!tabOrder.length || !["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
    event.preventDefault();
    const index = tabOrder.findIndex((tab) => tab.id === (focused ?? activeId));
    const next =
      event.key === "Home"
        ? 0
        : event.key === "End"
          ? tabOrder.length - 1
          : (index + (event.key === "ArrowLeft" ? -1 : 1) + tabOrder.length) % tabOrder.length;
    const id = tabOrder[next]!.id;
    tabFocusRequest.current = compact && id !== activeId ? id : null;
    onOpen(id);
    if (!compact) focusTab(id);
  }

  const launcherVisible = workingTabs.length > 0;
  return (
    <div
      class={`chat-tab-bar${compact ? " is-compact" : ""}${launcherVisible ? " has-working-sessions" : ""}${attachedTab ? " has-working-tab" : ""}`}
    >
      <div class="working-sessions-anchor">
        <WorkingSessionsMenu
          anchor={workingToggle}
          opening={openingIndex >= 0}
          tabs={backgroundWorkingTabs}
          hasAttachedTab={!!attachedTab}
          metricsStore={metricsStore}
          mode={workingMenu}
          setMode={setWorkingMenu}
          canHover={!dragging && !context && !switcherOpen}
          {...(cycleTarget && { onCycle: () => openWorkingTab(cycleTarget, "launcher") })}
          onOpen={(id) => openWorkingTab(id, "tab")}
          focusFallback={restoreTabFocus}
        />
      </div>
      {/* The visual strip also contains close buttons and menus; the tablist owns only tabs. */}
      {renderedTabs.length > 0 && (
        <div
          class="chat-tab-list-semantics"
          role="tablist"
          aria-label="Chats"
          aria-owns={renderedTabs.map(({ id }) => tabButtonId(id)).join(" ")}
        />
      )}
      <div
        ref={tabList}
        class="chat-tab-list"
        data-opening={(compact && openingIndex < 0 && !!openingId) || undefined}
        onPointerDownCapture={drag.resetClick}
        onClickCapture={drag.suppressClick}
        onKeyDown={navigateTabs}
      >
        <div class="working-tab-slot" ref={workingSlot}>
          {attachedTab ? (
            renderTab(attachedTab, true)
          ) : !compact && lastAttachment.current ? (
            <div
              class="working-tab-exit"
              aria-hidden="true"
              style={{ inlineSize: departingWidth ?? lastAttachment.current.exitWidth }}
            >
              <span class="tab-title">{lastAttachment.current.title}</span>
            </div>
          ) : null}
        </div>
        <div class="chat-tabs-frame">
          <div
            class="chat-tabs"
            ref={compact ? null : drag.strip}
            onScroll={(event) => updateTabStripEdges(event.currentTarget)}
            onWheel={dragging ? undefined : scrollTabs}
          >
            {slots.map((tab) => renderTab(tab))}
          </div>
        </div>
        {compact && tabs.length > 0 && (
          <ChatSwitcher
            tabs={tabs}
            activeId={activeId}
            unread={unread}
            metricsStore={metricsStore}
            openingId={opening?.tabId}
            openingFailed={openingFailed}
            onOpen={onOpen}
            onCloseChat={(id) => void closeTab(id, "switcher")}
            anchor={tabList}
            open={switcherOpen}
            setOpen={setSwitcherOpen}
          />
        )}
        {context && contextTab && !dragging && (
          <TabContextMenu
            key={context.id}
            anchor={context.anchor}
            title={contextTab.title}
            pinned={contextTab.pinned}
            canPin={canArrange && !contextTab.closing}
            togglePin={() => {
              setContext(null);
              if (onTogglePin(context.id))
                setAnnouncement(`${contextTab.title} ${contextTab.pinned ? "unpinned" : "pinned"}`);
              focusTab(context.id);
            }}
            showAgents={
              isBusySessionStatus(contextTab.status) && !!loadSubagents && !!onOpenSubagent
                ? () => {
                    const button = context.anchor.current;
                    setContext(null);
                    if (button instanceof HTMLButtonElement) subagents.open(context.id, button);
                  }
                : undefined
            }
            canSnooze={contextTab.snoozeAvailable}
            canClose={contextTab.closeAvailable}
            close={() => {
              setContext(null);
              void closeTab(context.id);
            }}
            snooze={(until) => onSnooze(context.id, until)}
            dismiss={() => setContext(null)}
            onSnoozed={() => finishSnooze(context.anchor)}
          />
        )}
        {target && menuTab && !menuUnavailable && !dragging && loadSubagents && onOpenSubagent && (
          <SubagentMenu
            key={target.rootId}
            target={target}
            title={menuTab.title}
            pinned={menuTab.pinned}
            modelOptions={modelOptions}
            load={loadSubagents}
            onOpen={onOpenSubagent}
            onStay={subagents.stay}
            onLeave={subagents.leave}
            onClose={closeMenu}
          />
        )}
      </div>
      <span class="tab-announcement" aria-live="polite" aria-atomic="true">
        {announcement}
      </span>
    </div>
  );
}
