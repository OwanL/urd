import type { RefObject } from "preact";
import type { WorkingSessionMetricsStore } from "../WorkingSessionMetricsStore.ts";
import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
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
  tabs: readonly { id: string; title: string }[];
  metricsStore?: WorkingSessionMetricsStore | undefined;
  open: boolean;
  setOpen(open: boolean): void;
  onOpen(id: string): void;
  focusFallback(): void;
}) {
  const [, updateAvailability] = useState(0);
  useLayoutEffect(
    () => metricsStore?.subscribeAvailability(() => updateAvailability((value) => value + 1)),
    [metricsStore],
  );
  // Show the initial known set together, then admit new rows as their first sample arrives
  // without hiding an already available menu or changing logical tab membership.
  const ready = metricsStore ? tabs.filter(({ id }) => metricsStore.get(id) !== null) : tabs;
  const wasAvailable = useRef(false);
  const available = ready.length > 0 && (wasAvailable.current || ready.length === tabs.length);
  useLayoutEffect(() => {
    wasAvailable.current = available;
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
            {ready.map(({ id, title }, index) => (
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
                <WorkingSessionMetrics sessionId={id} store={metricsStore} />
              </button>
            ))}
          </div>
        </Popover>
      )}
    </>
  );
}
