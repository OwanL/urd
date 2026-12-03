import type { RefObject } from "preact";
import type { WorkingSessionMetricsStore } from "../WorkingSessionMetricsStore.ts";
import { useId, useLayoutEffect, useRef } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Popover } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { WorkingSessionMetrics } from "./WorkingSessionMetrics.tsx";
import "./working-sessions.css";

export function WorkingSessionsMenu({
  anchor,
  tabs,
  metricsStore,
  open,
  setOpen,
  onOpen,
  focusFallback,
}: {
  anchor: RefObject<HTMLButtonElement | null>;
  tabs: readonly { id: string; title: string; status?: string | undefined }[];
  metricsStore?: WorkingSessionMetricsStore | undefined;
  open: boolean;
  setOpen(open: boolean): void;
  onOpen(id: string): void;
  focusFallback(): void;
}) {
  const available = tabs.length > 0;
  useLayoutEffect(() => {
    if (open && !available) setOpen(false);
  }, [open, available, setOpen]);
  const menuId = useId();
  const first = useRef<HTMLButtonElement>(null);
  const rows = useRef<HTMLDivElement>(null);
  const focused = document.activeElement;
  const hadFocus = focused === anchor.current || (focused && rows.current?.contains(focused));
  useLayoutEffect(() => {
    // A live status can remove the focused row or the whole control. Leave all other focus alone.
    if (!hadFocus || document.activeElement !== document.body) return;
    const target = first.current ?? anchor.current;
    if (target) target.focus({ preventScroll: true });
    else focusFallback();
  });
  if (!available) return null;
  return (
    <>
      <Tooltip content="Working sessions" disabled={open}>
        <button
          type="button"
          ref={anchor}
          class="working-sessions-toggle"
          aria-label="Working sessions"
          aria-haspopup="dialog"
          aria-expanded={open}
          aria-controls={open ? menuId : undefined}
          onClick={() => setOpen(!open)}
        >
          <Icon name="chevron" />
        </button>
      </Tooltip>
      {open && (
        <Popover
          id={menuId}
          anchor={anchor}
          class="working-sessions-menu"
          label="Working sessions"
          initialFocus={first}
          onClose={() => setOpen(false)}
        >
          <div
            ref={rows}
            onKeyDown={(event) => {
              if (!["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key)) return;
              event.preventDefault();
              const buttons = event.currentTarget.querySelectorAll("button");
              const index = Array.from(buttons).indexOf(event.target as HTMLButtonElement);
              const step = event.key === "ArrowDown" ? 1 : -1;
              const next =
                event.key === "Home"
                  ? 0
                  : event.key === "End"
                    ? buttons.length - 1
                    : (index + step + buttons.length) % buttons.length;
              buttons[next]?.focus();
            }}
          >
            {tabs.map(({ id, title, status }, index) => (
              <button
                key={id}
                ref={index === 0 ? first : null}
                type="button"
                class="working-session-row"
                onClick={() => {
                  setOpen(false);
                  onOpen(id);
                }}
              >
                <span class="working-session-title">{title}</span>
                <WorkingSessionMetrics sessionId={id} status={status} store={metricsStore} />
              </button>
            ))}
          </div>
        </Popover>
      )}
    </>
  );
}
