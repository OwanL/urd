import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { isBusySessionStatus, sessionStatusLabels } from "../../sessions/SessionStatus.ts";
import type { ChatTab, ChatTabsProps } from "./ChatTabs.tsx";
import { SessionsMenu } from "./SessionsMenu.tsx";

interface ChatSwitcherProps extends Pick<ChatTabsProps, "tabs" | "activeId" | "unread" | "onOpen"> {
  metricsStore: ChatTabsProps["metricsStore"];
  openingId: string | undefined;
  openingFailed: boolean;
  actionsOpen: boolean;
  onShow(): void;
  onActions(id: string, anchor: HTMLButtonElement): void;
  onClose(id: string): void;
}

function chatStatus(tab: ChatTab, unread: ReadonlySet<string>) {
  if (tab.questionStatus === "pending") return "Answer needed";
  if (tab.questionStatus === "last-known") return "Updates paused; last observed answer needed";
  if (tab.status === "idle") return unread.has(tab.id) ? "Completed" : null;
  return tab.status && sessionStatusLabels[tab.status];
}

export function ChatSwitcher({
  tabs,
  activeId,
  unread,
  metricsStore,
  openingId,
  openingFailed,
  actionsOpen,
  onOpen,
  onShow,
  onActions,
  onClose,
}: ChatSwitcherProps) {
  const group = useRef<HTMLDivElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const current = useRef<HTMLButtonElement>(null);
  const menuId = useId();
  const [open, setOpen] = useState(false);
  const active = tabs.find((tab) => tab.id === activeId);
  const triggerId = active ? `tab-${active.id}` : `${menuId}-trigger`;
  const canClose = active?.closeAvailable && !active.questionStatus;
  const backgroundQuestion = tabs.some(
    (tab) => tab.id !== activeId && tab.questionStatus === "pending",
  );
  const backgroundWork = tabs.some(
    (tab) => tab.id !== activeId && isBusySessionStatus(tab.status) && !tab.questionStatus,
  );
  const status = active?.status;
  const needsAttention =
    status && status !== "idle" && status !== "updates-paused" && !isBusySessionStatus(status);
  const description = [
    active?.pinned && "Pinned",
    active && chatStatus(active, unread),
    backgroundQuestion && "Another chat needs an answer",
    backgroundWork && "Working in background",
    unread.size > 0 && "Completed chats",
    openingFailed && "Could not open chat",
  ]
    .filter(Boolean)
    .join(", ");

  useLayoutEffect(() => {
    if (open) current.current?.scrollIntoView({ block: "nearest" });
  }, [open]);
  useLayoutEffect(() => {
    // Another client can close the focused chat while the list is open.
    if (open && document.activeElement === document.body) {
      setOpen(false);
      trigger.current?.focus({ preventScroll: true });
    }
  }, [open, tabs]);

  function show() {
    onShow();
    setOpen(true);
  }

  function actions(button: HTMLButtonElement) {
    if (!active) return;
    setOpen(false);
    onActions(active.id, button);
  }

  if (!tabs.length) return null;
  return (
    <>
      <div
        ref={group}
        class="compact-chat"
        data-tab-id={activeId}
        onContextMenu={(event) => {
          if (!active || !trigger.current) return;
          event.preventDefault();
          actions(trigger.current);
        }}
      >
        <div class="chat-tab is-active">
          <label class="tab-label" htmlFor={triggerId}>
            <span class="tab-title">{active?.title ?? "Open chats"}</span>
            {active?.pinned && <Icon name="pin" />}
            {openingFailed || needsAttention ? (
              <span class={`tab-status status-${status}`}>
                {status === "paused" ? <Icon name="pause" /> : "!"}
              </span>
            ) : active?.questionStatus ? (
              <span
                class={`tab-question-marker ${active.questionStatus === "last-known" ? "is-last-known" : ""}`}
              >
                ?
              </span>
            ) : isBusySessionStatus(status) ? (
              <span class="activity-dot" />
            ) : null}
          </label>
          {active && (
            <IconButton
              icon="more"
              label={`Actions for ${active.title}`}
              hint="Chat actions"
              aria-haspopup="menu"
              aria-expanded={actionsOpen}
              placement="below"
              onClick={(event) => actions(event.currentTarget)}
            />
          )}
        </div>
        <IconButton
          icon="chevron"
          class="chat-switcher"
          id={triggerId}
          buttonRef={trigger}
          label={active ? `${active.title}, Open chats` : "Open chats"}
          hint="Open chats"
          placement="below"
          aria-description={description || undefined}
          aria-haspopup="menu"
          aria-expanded={open}
          aria-controls={open ? menuId : undefined}
          aria-busy={!!openingId && !openingFailed}
          onClick={() => (open ? setOpen(false) : show())}
          onKeyDown={(event) => {
            if (event.key === "ArrowDown") {
              event.preventDefault();
              show();
            } else if (event.key === "ContextMenu" || (event.shiftKey && event.key === "F10")) {
              event.preventDefault();
              actions(event.currentTarget);
            } else if (event.key === "Delete" && canClose && !event.repeat) {
              event.preventDefault();
              onClose(active.id);
            }
          }}
        />
        {backgroundQuestion || backgroundWork || unread.size > 0 ? (
          <span class="chat-switcher-badge" aria-hidden="true">
            {backgroundQuestion ? (
              <span class="tab-question-marker">?</span>
            ) : backgroundWork ? (
              <span class="activity-dot" />
            ) : (
              <Icon name="check" />
            )}
          </span>
        ) : null}
      </div>
      {open && (
        <SessionsMenu
          id={menuId}
          anchor={group}
          focusAnchor={trigger}
          label="Open chats"
          initialFocus={current}
          activeId={activeId}
          metricsStore={metricsStore}
          tabs={tabs.map((tab) => ({
            id: tab.id,
            title: tab.title,
            pinned: tab.pinned,
            statusLabel:
              tab.id === openingId
                ? openingFailed
                  ? "Could not open"
                  : "Opening…"
                : chatStatus(tab, unread),
            showMetrics:
              tab.id !== activeId &&
              !tab.pinned &&
              !tab.questionStatus &&
              isBusySessionStatus(tab.status),
          }))}
          onClose={() => setOpen(false)}
          onOpen={(id) => {
            setOpen(false);
            trigger.current?.focus({ preventScroll: true });
            onOpen(id);
          }}
        />
      )}
    </>
  );
}
