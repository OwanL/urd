import type { RefObject } from "preact";
import { useId, useLayoutEffect, useRef } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { isBusySessionStatus, sessionStatusLabels } from "../../sessions/SessionStatus.ts";
import type { ChatTab, ChatTabsProps } from "./ChatTabs.tsx";
import { SessionsMenu } from "./menus/SessionsMenu.tsx";

interface ChatSwitcherProps extends Pick<ChatTabsProps, "tabs" | "activeId" | "unread" | "onOpen"> {
  metricsStore: ChatTabsProps["metricsStore"];
  openingId: string | undefined;
  openingFailed: boolean;
  anchor: RefObject<HTMLDivElement | null>;
  open: boolean;
  setOpen(open: boolean): void;
  onCloseChat(id: string): void;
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
  onOpen,
  onCloseChat,
  anchor,
  open,
  setOpen,
}: ChatSwitcherProps) {
  const trigger = useRef<HTMLButtonElement>(null);
  const current = useRef<HTMLButtonElement>(null);
  const menuId = useId();
  const backgroundQuestion = tabs.some(
    (tab) => tab.id !== activeId && tab.questionStatus === "pending",
  );
  const description = [
    backgroundQuestion && "Another chat needs an answer",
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
  }, [open, tabs, setOpen]);

  return (
    <div class="chat-switcher">
      <Tooltip content={open ? "Back to conversation" : "Open chats"} placement="below">
        <button
          type="button"
          class="icon-button chat-switcher-toggle"
          ref={trigger}
          aria-label={open ? undefined : "Open chats"}
          aria-description={open ? "Back to conversation" : description || undefined}
          aria-haspopup="menu"
          aria-expanded={open}
          aria-controls={open ? menuId : undefined}
          aria-busy={!!openingId && !openingFailed}
          onClick={() => setOpen(!open)}
        >
          <Icon name="chevron" />
          {open && "Chats"}
        </button>
      </Tooltip>
      {!open && (backgroundQuestion || unread.size > 0) ? (
        <span class="chat-switcher-badge" aria-hidden="true">
          {backgroundQuestion ? <span class="tab-question-marker">?</span> : <Icon name="check" />}
        </span>
      ) : null}
      {open && (
        <SessionsMenu
          id={menuId}
          anchor={anchor}
          focusAnchor={trigger}
          label="Open chats"
          placement="css"
          initialFocus={current}
          activeId={activeId}
          metricsStore={metricsStore}
          tabs={tabs.map((tab) => ({
            id: tab.id,
            title: tab.title,
            close: tab.closeAvailable ? () => onCloseChat(tab.id) : undefined,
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
    </div>
  );
}
