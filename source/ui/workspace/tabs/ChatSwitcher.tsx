import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { Popover } from "../../controls/Popover.tsx";
import { isBusySessionStatus, sessionStatusLabels } from "../../sessions/SessionStatus.ts";
import type { ChatTab, ChatTabsProps } from "./ChatTabs.tsx";
import { WorkingSessionMetrics } from "./WorkingSessionMetrics.tsx";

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
  const anchor = useRef<HTMLButtonElement>(null);
  const current = useRef<HTMLButtonElement>(null);
  const menuId = useId();
  const [open, setOpen] = useState(false);
  const active = tabs.find((tab) => tab.id === activeId);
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
      anchor.current?.focus({ preventScroll: true });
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
    <div class="chat-tab is-active compact-chat" data-tab-id={activeId}>
      <button
        type="button"
        id={active ? `tab-${active.id}` : undefined}
        ref={anchor}
        class="chat-switcher"
        aria-label={active ? `${active.title}, Open chats` : "Open chats"}
        aria-description={description || undefined}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-controls={open ? menuId : undefined}
        aria-busy={!!openingId && !openingFailed}
        onClick={() => (open ? setOpen(false) : show())}
        onContextMenu={(event) => {
          if (!active) return;
          event.preventDefault();
          actions(event.currentTarget);
        }}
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
      >
        <span class="chat-switcher-chevron" aria-hidden="true">
          <Icon name="chevron" />
          {backgroundQuestion ? (
            <span class="tab-question-marker">?</span>
          ) : backgroundWork ? (
            <span class="activity-dot" />
          ) : unread.size > 0 ? (
            <Icon name="check" />
          ) : null}
        </span>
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
      </button>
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
      {open && (
        <Popover
          anchor={anchor}
          id={menuId}
          class="open-chats"
          role="menu"
          label="Open chats"
          initialFocus={current}
          onClose={() => setOpen(false)}
        >
          {tabs.map((tab) => {
            const selected = tab.id === activeId;
            const label =
              tab.id === openingId
                ? openingFailed
                  ? "Could not open"
                  : "Opening…"
                : chatStatus(tab, unread);
            const showMetrics =
              !selected && !tab.pinned && !tab.questionStatus && isBusySessionStatus(tab.status);
            return (
              <button
                key={tab.id}
                ref={selected ? current : null}
                type="button"
                role="menuitem"
                aria-current={selected ? "true" : undefined}
                onClick={() => {
                  setOpen(false);
                  anchor.current?.focus({ preventScroll: true });
                  onOpen(tab.id);
                }}
              >
                {tab.pinned && (
                  <span role="img" aria-label="Pinned">
                    <Icon name="pin" />
                  </span>
                )}
                <span class="open-chat-title">{tab.title}</span>
                {label && (
                  <small>
                    {label}
                    {showMetrics && (
                      <WorkingSessionMetrics sessionId={tab.id} store={metricsStore} />
                    )}
                  </small>
                )}
                {selected && <Icon name="check" />}
              </button>
            );
          })}
        </Popover>
      )}
    </div>
  );
}
