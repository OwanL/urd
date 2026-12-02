import type { RefObject, TargetedWheelEvent } from "preact";
import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { SubagentLink } from "../../chat/subagents/SubagentNavigation.ts";
import type { LiveSubagent } from "../../sessions/SubagentCall.ts";
import type { ModelOption } from "../../providers/models/ModelOptions.ts";
import { Icon } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { isBusySessionStatus, type PendingQuestionStatus } from "../SessionActivity.ts";
import { PinnedTabAvatar } from "./PinnedTabAvatar.tsx";
import { SubagentMenu, useSubagentMenu } from "./SubagentMenu.tsx";
import { TabContextMenu } from "./TabContextMenu.tsx";
import { moveTab } from "./TabOrder.ts";
import { useTabDrag } from "./useTabDrag.ts";
import { WorkingSessionsMenu } from "./WorkingSessionsMenu.tsx";
import "./chat-tabs.css";

const statusLabels: Record<string, string> = {
  running: "Running",
  waiting: "Waiting for tools",
  compacting: "Compacting",
  paused: "Paused",
  idle: "Idle",
  failed: "Failed",
  fenced: "New messages blocked",
  "needs-attention": "Needs recovery",
  "faulted-can-close": "Run ended without a saved result",
  unavailable: "Session unavailable",
  "updates-paused": "Updates paused",
};

interface ChatTab {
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
  tabs: readonly ChatTab[];
  activeId: string | null;
  layoutKnown?: boolean;
  unread: ReadonlySet<string>;
  emptyFocusTarget: RefObject<HTMLButtonElement | null>;
  onOpen(id: string): void;
  canArrange: boolean;
  onTogglePin(id: string): boolean;
  onClose(id: string): Promise<void>;
  onSnooze(id: string, until: string): Promise<string | null>;
  onReorder(id: string, beforeId: string | null): boolean;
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

export function ChatTabs({
  tabs: orderedTabs,
  activeId,
  layoutKnown = true,
  unread,
  emptyFocusTarget,
  onOpen,
  canArrange,
  onTogglePin,
  onClose,
  onSnooze,
  onReorder,
  modelOptions,
  loadSubagents,
  onOpenSubagent,
}: ChatTabsProps) {
  // Filter the strip, not the workspace: hidden chats keep their order and live registration.
  const tabs: ChatTab[] = [];
  const working: ChatTab[] = [];
  for (const tab of orderedTabs) {
    if (
      layoutKnown &&
      tab.id !== activeId &&
      !tab.pinned &&
      !tab.questionStatus &&
      isBusySessionStatus(tab.status)
    )
      working.push(tab);
    else tabs.push(tab);
  }
  const workingToggle = useRef<HTMLButtonElement>(null);
  const [workingOpen, setWorkingOpen] = useState(false);
  const [announcement, setAnnouncement] = useState("");
  const [context, setContext] = useState<{
    id: string;
    anchor: RefObject<HTMLElement | null>;
  } | null>(null);
  const drag = useTabDrag(
    tabs,
    (id, beforeId) => {
      reorder(id, beforeId);
      focusTab(id);
    },
    canArrange,
  );
  const focused = document.activeElement;
  const focusedTabId =
    focused?.matches('[role="tab"]') && drag.strip.current?.contains(focused) ? focused.id : null;
  useLayoutEffect(() => {
    // Remote moves may move or replace a focused tab node. Never steal focus from the chat.
    if (focusedTabId && document.activeElement === document.body)
      (document.getElementById(focusedTabId) ?? workingToggle.current)?.focus({
        preventScroll: true,
      });
  });

  const subagents = useSubagentMenu();
  const { target, close: closeMenu } = subagents;
  const dragging = drag.draggedId !== null;
  const menuTab = target && tabs.find((tab) => tab.id === target.rootId);
  const menuUnavailable = !!target && !isBusySessionStatus(menuTab?.status);
  const contextTab = context && tabs.find((tab) => tab.id === context.id);
  useLayoutEffect(() => {
    if (dragging || menuUnavailable || workingOpen) closeMenu();
  }, [dragging, menuUnavailable, workingOpen, closeMenu]);
  useLayoutEffect(() => {
    if (!working.length) setWorkingOpen(false);
  }, [working.length]);
  useLayoutEffect(() => {
    if (context && (dragging || !contextTab || !context.anchor.current?.isConnected))
      setContext(null);
  }, [context, contextTab, dragging]);

  function openTabMenu(id: string, button: HTMLButtonElement) {
    closeMenu();
    setContext({ id, anchor: { current: button } });
  }

  function finishSnooze(id: string, anchor: RefObject<HTMLElement | null>) {
    setContext((current) => (current?.anchor === anchor ? null : current));
    const index = orderedTabs.findIndex((tab) => tab.id === id);
    const next =
      activeId === id ? (orderedTabs[index + 1]?.id ?? orderedTabs[index - 1]?.id) : activeId;
    requestAnimationFrame(() => {
      if (document.activeElement !== document.body) return;
      const tab = next && document.getElementById(`tab-${next}`);
      (tab || emptyFocusTarget.current)?.focus({ preventScroll: true });
    });
  }

  function focusTab(id: string) {
    requestAnimationFrame(() => {
      const tab = drag.strip.current?.querySelector<HTMLButtonElement>(`#tab-${CSS.escape(id)}`);
      (tab ?? workingToggle.current)?.focus({ preventScroll: true });
      tab?.closest(".chat-tab")?.scrollIntoView({ block: "nearest", inline: "nearest" });
    });
  }
  async function closeTab(id: string) {
    const closingTab = document.getElementById(`tab-${id}`);
    closingTab?.focus({ preventScroll: true });
    const closing = onClose(id);
    requestAnimationFrame(() => {
      if (closingTab?.isConnected || document.activeElement !== document.body) return;
      const selected = drag.strip.current?.querySelector<HTMLButtonElement>(
        '[role="tab"][aria-selected="true"]',
      );
      (selected ?? emptyFocusTarget.current)?.focus({ preventScroll: true });
    });
    await closing;
  }
  const activeTitle = tabs.find((tab) => tab.id === activeId)?.title;
  useLayoutEffect(() => {
    const strip = drag.strip.current;
    if (!strip || activeId === null) return;
    const revealActive = () => {
      if (drag.draggedId !== null) return;
      strip
        .querySelector(`#tab-${CSS.escape(activeId)}`)
        ?.closest(".chat-tab")
        ?.scrollIntoView({ block: "nearest", inline: "nearest" });
    };
    revealActive();
    let width = strip.clientWidth;
    const observer = new ResizeObserver(() => {
      if (strip.clientWidth === width) return;
      width = strip.clientWidth;
      revealActive();
    });
    observer.observe(strip);
    return () => observer.disconnect();
  }, [activeId, activeTitle, drag.strip, drag.draggedId]);

  function reorder(id: string, beforeId: string | null) {
    const next = moveTab(tabs, id, beforeId);
    if (next === tabs || !onReorder(id, beforeId)) return;
    const index = next.findIndex((tab) => tab.id === id);
    setAnnouncement(`${next[index]!.title}, position ${index + 1} of ${next.length}`);
  }

  const strip = (
    <div
      ref={drag.strip}
      class="chat-tabs"
      role="tablist"
      aria-label="Chats"
      onWheel={dragging ? undefined : scrollTabs}
      onPointerDownCapture={drag.resetClick}
      onClickCapture={drag.suppressClick}
      onKeyDown={(event) => {
        if (drag.draggedId || !(event.target as HTMLElement).matches('[role="tab"]')) return;
        const focused = (event.target as HTMLElement).closest<HTMLElement>(".chat-tab")?.dataset
          .tabId;
        const index = tabs.findIndex((tab) => tab.id === (focused ?? activeId));
        if (event.altKey && event.shiftKey && ["ArrowLeft", "ArrowRight"].includes(event.key)) {
          event.preventDefault();
          if (!canArrange) return;
          const from = tabs.findIndex((tab) => tab.id === focused);
          const to = from + (event.key === "ArrowLeft" ? -1 : 1);
          if (from >= 0 && to >= 0 && to < tabs.length && tabs[from]!.pinned === tabs[to]!.pinned) {
            reorder(
              focused!,
              event.key === "ArrowLeft" ? tabs[to]!.id : (tabs[to + 1]?.id ?? null),
            );
            focusTab(focused!);
          }
          return;
        }
        if (!tabs.length || !["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
        event.preventDefault();
        const next =
          event.key === "Home"
            ? 0
            : event.key === "End"
              ? tabs.length - 1
              : (index + (event.key === "ArrowLeft" ? -1 : 1) + tabs.length) % tabs.length;
        const id = tabs[next]!.id;
        onOpen(id);
        focusTab(id);
      }}
    >
      {tabs.map((tab) => {
        const { id, title, pinned, status, knownStatus, questionStatus, closeAvailable, closing } =
          tab;
        const busy = isBusySessionStatus(status);
        const canShowAgents = busy && !!loadSubagents && !!onOpenSubagent;
        const questionLabel =
          closing || !questionStatus
            ? null
            : questionStatus === "last-known"
              ? "Updates paused; last observed answer needed"
              : "Answer needed";
        const canClose = closeAvailable && !questionLabel;
        const shortcuts = canArrange ? ["Alt+Shift+ArrowLeft Alt+Shift+ArrowRight"] : []; // gitleaks:allow -- public keyboard shortcuts, not a credential
        if (canClose) shortcuts.push("Delete");
        shortcuts.push("Shift+F10");
        const pausedBusy = status === "updates-paused" && isBusySessionStatus(knownStatus);
        const hasActivitySlot = !!questionLabel || busy || pausedBusy;
        const completed = !questionLabel && unread.has(id) && id !== activeId && status === "idle";
        const lastKnownLabel = knownStatus ? (statusLabels[knownStatus] ?? knownStatus) : null;
        const statusLabel = closing
          ? "Closing…"
          : completed
            ? "Completed"
            : status === "updates-paused" && lastKnownLabel
              ? `Updates paused; last observed ${lastKnownLabel}`
              : status
                ? (statusLabels[status] ?? status)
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
        const tabLabel = [
          title,
          pinned ? "Pinned" : null,
          questionLabel,
          !questionLabel || indicator ? statusLabel : null,
        ]
          .filter(Boolean)
          .join(", ");
        const hoverAgents =
          canShowAgents && !dragging && !context && !workingOpen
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
            id={`tab-${id}`}
            role="tab"
            aria-label={tabLabel}
            aria-selected={id === activeId}
            aria-busy={closing}
            aria-controls="chat-view"
            aria-haspopup="menu"
            aria-expanded={context?.id === id}
            aria-keyshortcuts={shortcuts.join(" ")}
            tabIndex={id === (activeId ?? tabs[0]?.id) ? 0 : -1}
            onPointerDown={(event) => {
              if (event.button === 0) closeMenu();
              if (canArrange) drag.start(event, id);
            }}
            onDragStart={(event) => event.preventDefault()}
            onClick={() => onOpen(id)}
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
              } else if (event.key === "Delete" && !event.repeat) {
                event.preventDefault();
                if (canClose) void closeTab(id);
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
                  <span class="tab-activity-dot" />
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
            class={`chat-tab ${id === activeId ? "is-active" : ""} ${drag.draggedId === id ? "is-dragging" : ""} ${completed ? "has-unread" : ""} ${context?.id === id ? "is-context-target" : ""} ${pinned ? "is-pinned" : ""}`}
            onPointerEnter={!questionLabel ? hoverAgents : undefined}
            onPointerLeave={hoverAgents && !questionLabel ? subagents.leave : undefined}
          >
            {pinned ? (
              <Tooltip
                content={indicatorStatus === "paused" ? `${title} · ${statusLabel}` : title}
                placement="below"
                disabled={
                  dragging || (target?.rootId === id && target.explicit) || context?.id === id
                }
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
      })}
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
          canClose={contextTab.closeAvailable && !contextTab.questionStatus}
          close={() => {
            setContext(null);
            void closeTab(context.id);
          }}
          snooze={(until) => onSnooze(context.id, until)}
          dismiss={() => setContext(null)}
          onSnoozed={() => finishSnooze(context.id, context.anchor)}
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
      <span class="tab-order-announcement" aria-live="polite" aria-atomic="true">
        {announcement}
      </span>
    </div>
  );
  return (
    <>
      <WorkingSessionsMenu
        anchor={workingToggle}
        tabs={working}
        open={workingOpen}
        setOpen={setWorkingOpen}
        onOpen={(id) => {
          onOpen(id);
          focusTab(id);
        }}
        focusFallback={() => {
          const active = activeId && document.getElementById(`tab-${activeId}`);
          (active || emptyFocusTarget.current)?.focus({ preventScroll: true });
        }}
      />
      {strip}
    </>
  );
}
