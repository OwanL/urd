import type { ComponentChildren } from "preact";
import { useId, useLayoutEffect, useRef } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { IconButton } from "../../controls/IconButton.tsx";
import { usesTouchInput } from "../../controls/input/TouchInput.ts";
import { isBusySessionStatus, sessionStatusLabels } from "../../sessions/SessionStatus.ts";
import type { ChatTab, ChatTabsProps } from "./ChatTabs.tsx";
import { SessionsMenu } from "./menus/SessionsMenu.tsx";
import type { CompactTabs } from "./useCompactTabs.ts";

interface ChatSwitcherProps
  extends CompactTabs, Pick<ChatTabsProps, "tabs" | "activeId" | "unread" | "onOpen"> {
  metricsStore: ChatTabsProps["metricsStore"];
  openingId: string | undefined;
  openingFailed: boolean;
  children: ComponentChildren;
  actionsId: string | undefined;
  onActions(id: string, button: HTMLButtonElement): void;
  onCloseChat(id: string): void;
}

function chatStatus(tab: ChatTab, unread: ReadonlySet<string>) {
  if (tab.questionStatus === "pending") return "Answer needed";
  if (tab.questionStatus === "last-known") return "Updates paused; last observed answer needed";
  if (tab.status === "idle") return unread.has(tab.id) ? "Completed" : null;
  return tab.status && sessionStatusLabels[tab.status];
}

export function ChatSwitcher({
  header,
  title,
  tabs,
  activeId,
  unread,
  metricsStore,
  openingId,
  openingFailed,
  onOpen,
  onCloseChat,
  children,
  actionsId,
  onActions,
  open,
  setOpen,
}: ChatSwitcherProps) {
  const trigger = useRef<HTMLButtonElement>(null);
  const first = useRef<HTMLButtonElement>(null);
  const rows = useRef<HTMLDivElement>(null);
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

  // A remote close, snooze or status change can remove a focused row or its actions.
  // Keep the keyboard near that row rather than jumping back to the start of the list.
  const focusedRow = rows.current
    ?.querySelector(':focus, [aria-expanded="true"]')
    ?.closest(".sessions-menu-row");
  const adjacent = focusedRow?.nextElementSibling ?? focusedRow?.previousElementSibling;
  useLayoutEffect(() => {
    if (!open || document.activeElement !== document.body) return;
    const row = focusedRow?.isConnected ? focusedRow : adjacent;
    const item = row?.querySelector<HTMLButtonElement>('[role="menuitem"]');
    (item ?? first.current ?? trigger.current)?.focus({ preventScroll: true });
  });

  return (
    <>
      <div class="chat-switcher">
        <IconButton
          class="chat-switcher-toggle"
          buttonRef={trigger}
          icon={open ? "arrow-left" : "menu"}
          label={open ? "Back to conversation" : "Open sessions"}
          placement="below"
          aria-description={open ? undefined : description || undefined}
          aria-haspopup="menu"
          aria-expanded={open}
          aria-controls={open ? menuId : undefined}
          aria-busy={!!openingId && !openingFailed}
          onClick={() => setOpen(!open)}
        />
        {!open && (backgroundQuestion || unread.size > 0) ? (
          <span class="chat-switcher-badge" aria-hidden="true">
            {backgroundQuestion ? (
              <span class="tab-question-marker">?</span>
            ) : (
              <Icon name="check" />
            )}
          </span>
        ) : null}
        {/* The list shares its header with Settings and Snoozed. A press there must not
            dismiss the list and remove the action before the click reaches it. */}
        {open && (
          <SessionsMenu
            id={menuId}
            anchor={header}
            focusAnchor={trigger}
            label="Open sessions"
            placement="css"
            initialFocus={first}
            rows={rows}
            actionsId={actionsId}
            onActions={onActions}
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
            onOpen={(id, event) => {
              setOpen(false);
              trigger.current?.focus({ preventScroll: true });
              onOpen(id, usesTouchInput(event) ? "tab" : "composer");
            }}
          >
            {children}
          </SessionsMenu>
        )}
      </div>
      <h1 class="chat-switcher-title">{open ? "Sessions" : title}</h1>
    </>
  );
}
