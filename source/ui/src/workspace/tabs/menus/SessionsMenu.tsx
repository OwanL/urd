import type { RefObject } from "preact";
import { Icon } from "../../../controls/Icon.tsx";
import { IconButton } from "../../../controls/IconButton.tsx";
import { Popover, type PopoverProps } from "../../../controls/Popover.tsx";
import type { WorkingSessionMetricsStore } from "../../activity/WorkingSessionMetricsStore.ts";
import { WorkingSessionMetrics } from "../working-sessions/WorkingSessionMetrics.tsx";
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
  tabs: readonly SessionMenuItem[];
  activeId?: string | null;
  initialFocus: RefObject<HTMLButtonElement | null>;
  rows?: RefObject<HTMLDivElement | null>;
  metricsStore?: WorkingSessionMetricsStore | undefined;
  onOpen(id: string): void;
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
  initialFocus,
  rows,
  metricsStore,
  onOpen,
  ...popover
}: SessionsMenuProps) {
  return (
    <Popover {...popover} class="sessions-menu" role="menu" initialFocus={initialFocus}>
      <div ref={rows ?? null} class="sessions-menu-rows">
        {!tabs.length && (
          <p class="sessions-menu-empty" role="menuitem" aria-disabled="true">
            No other working sessions
          </p>
        )}
        {tabs.map(({ id, title, pinned, statusLabel, showMetrics, close }, index) => {
          const selected = id === activeId;
          const focus = activeId ? selected : index === 0;
          return (
            <div key={id} class="sessions-menu-row">
              <button
                ref={focus ? initialFocus : null}
                type="button"
                role="menuitem"
                aria-current={selected ? "true" : undefined}
                onClick={() => onOpen(id)}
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
    </Popover>
  );
}
