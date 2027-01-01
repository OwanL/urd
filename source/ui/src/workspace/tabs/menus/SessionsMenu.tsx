import type { ComponentChildren, RefObject } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { Icon } from "../../../controls/Icon.tsx";
import { IconButton } from "../../../controls/IconButton.tsx";
import { Popover, type PopoverProps } from "../../../controls/Popover.tsx";
import type { WorkingSessionMetricsStore } from "../../activity/WorkingSessionMetricsStore.ts";
import { WorkingSessionMetrics } from "./WorkingSessionMetrics.tsx";
import "./sessions-menu.css";

interface SessionMenuItem {
  id: string;
  title: string;
  pinned?: boolean;
  statusLabel?: string | null | undefined;
  showMetrics: boolean;
  close?: (() => void) | undefined;
}

interface SessionsMenuProps extends Omit<
  PopoverProps,
  "children" | "class" | "role" | "initialFocus"
> {
  children?: ComponentChildren;
  tabs: readonly SessionMenuItem[];
  activeId?: string | null;
  actionsId?: string | undefined;
  onActions?(id: string, button: HTMLButtonElement): void;
  initialFocus: RefObject<HTMLButtonElement | null>;
  rows?: RefObject<HTMLDivElement | null>;
  metricsStore?: WorkingSessionMetricsStore | undefined;
  onOpen(id: string, event: MouseEvent): void;
}

// Keep the list open and focus a title, never another destructive action.
function focusAdjacentChat(button: HTMLButtonElement) {
  const row = button.closest(".sessions-menu-row");
  const next = row?.nextElementSibling ?? row?.previousElementSibling;
  next?.querySelector<HTMLButtonElement>('[role="menuitem"]')?.focus({ preventScroll: true });
}

export function SessionsMenu({
  tabs,
  activeId,
  actionsId,
  onActions,
  children,
  initialFocus,
  rows,
  metricsStore,
  onOpen,
  ...popover
}: SessionsMenuProps) {
  // Not all touch browsers dispatch contextmenu on a held button. Scrolling cancels the press.
  const longPress = useRef<number>(undefined);
  function cancelLongPress() {
    window.clearTimeout(longPress.current);
  }
  useLayoutEffect(() => cancelLongPress, []);

  return (
    <Popover {...popover} class="sessions-menu" role="menu" initialFocus={initialFocus}>
      <div ref={rows ?? null} class="sessions-menu-rows">
        {!tabs.length && (
          <p class="sessions-menu-empty" role="menuitem" aria-disabled="true">
            {activeId === undefined ? "No other working sessions" : "No open sessions"}
          </p>
        )}
        {tabs.map(({ id, title, pinned, statusLabel, showMetrics, close }, index) => {
          const selected = id === activeId;
          return (
            <div key={id} class="sessions-menu-row">
              <button
                ref={index === 0 ? initialFocus : null}
                type="button"
                role="menuitem"
                aria-current={selected ? "true" : undefined}
                aria-haspopup={onActions ? "menu" : undefined}
                aria-expanded={onActions ? actionsId === id : undefined}
                onPointerDown={(event) => {
                  if (!onActions || event.pointerType !== "touch" || !event.isPrimary) return;
                  cancelLongPress();
                  const button = event.currentTarget;
                  longPress.current = window.setTimeout(() => {
                    if (button.isConnected) onActions(id, button);
                  }, 500);
                }}
                onPointerCancel={cancelLongPress}
                onPointerUp={cancelLongPress}
                onTouchEnd={(event) => {
                  // A synthetic mouse press would pull focus out of the just-opened menu.
                  if (actionsId === id) event.preventDefault();
                }}
                onContextMenu={(event) => {
                  if (!onActions) return;
                  event.preventDefault();
                  cancelLongPress();
                  if (actionsId !== id) onActions(id, event.currentTarget);
                }}
                onClick={(event) => {
                  // A touch release after a long press may still produce a click.
                  if (actionsId !== id) onOpen(id, event);
                }}
              >
                <span class="sessions-menu-label">
                  {pinned && (
                    <span role="img" aria-label="Pinned">
                      <Icon name="pin" />
                    </span>
                  )}
                  <span class="sessions-menu-text">
                    <span class="sessions-menu-title">{title}</span>
                    {statusLabel && <span class="sessions-menu-status">{statusLabel}</span>}
                  </span>
                  {selected && <Icon name="check" />}
                </span>
                {showMetrics && <WorkingSessionMetrics sessionId={id} store={metricsStore} />}
              </button>
              {close && (
                <IconButton
                  icon="close"
                  class="sessions-menu-close"
                  label={`Close ${title}`}
                  hint="Close chat permanently"
                  onClick={(event) => {
                    focusAdjacentChat(event.currentTarget);
                    close();
                  }}
                />
              )}
            </div>
          );
        })}
      </div>
      {children}
    </Popover>
  );
}
