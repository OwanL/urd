import type { RefObject } from "preact";
import { useId, useLayoutEffect, useRef } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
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
      <IconButton
        icon="chevron"
        buttonRef={trigger}
        label="Open chats"
        placement="below"
        aria-description={description || undefined}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-controls={open ? menuId : undefined}
        aria-busy={!!openingId && !openingFailed}
        onClick={() => setOpen(!open)}
        onKeyDown={(event) => {
          if (event.key !== "ArrowDown") return;
          event.preventDefault();
          setOpen(true);
        }}
      />
      {backgroundQuestion || unread.size > 0 ? (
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
