import type { RefObject } from "preact";
import type { WorkingSessionMetricsStore } from "../WorkingSessionMetricsStore.ts";
import { useId, useLayoutEffect, useRef } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { isOptionNavigationKey, nextOptionIndex } from "../../controls/OptionNavigation.ts";
import { Popover } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { WorkingSessionMetrics } from "./WorkingSessionMetrics.tsx";
import { useTabMenuHover } from "./useTabMenuHover.ts";
import "./working-sessions.css";

export type WorkingSessionsMode = "hover" | "explicit" | null;

export function WorkingSessionsMenu({
  anchor,
  tabs,
  retainAnchor,
  metricsStore,
  mode,
  setMode,
  canHover,
  onOpen,
  focusFallback,
}: {
  anchor: RefObject<HTMLButtonElement | null>;
  tabs: readonly { id: string; title: string; status?: string | undefined }[];
  retainAnchor: boolean;
  metricsStore?: WorkingSessionMetricsStore | undefined;
  mode: WorkingSessionsMode;
  setMode(mode: WorkingSessionsMode): void;
  canHover: boolean;
  onOpen(id: string): void;
  focusFallback(): void;
}) {
  const count = tabs.length;
  const available = count > 0 || retainAnchor;
  const open = mode !== null;
  const { cancel, enter, leave } = useTabMenuHover();
  useLayoutEffect(() => {
    if (!available || !canHover) cancel();
    if ((!available && open) || (!canHover && mode === "hover")) setMode(null);
  }, [available, canHover, cancel, mode, open, setMode]);
  const menuId = useId();
  const first = useRef<HTMLButtonElement>(null);
  const rows = useRef<HTMLDivElement>(null);
  const focused = document.activeElement;
  const hadFocus =
    focused === anchor.current ||
    focused?.id === menuId ||
    (focused && rows.current?.contains(focused));
  useLayoutEffect(() => {
    // A live status can remove the focused row or the whole control. Leave all other focus alone.
    if (!hadFocus || document.activeElement !== document.body) return;
    const target = first.current ?? anchor.current;
    if (target) target.focus({ preventScroll: true });
    else focusFallback();
  });
  function close() {
    cancel();
    setMode(null);
  }

  function pointerLeave() {
    leave(
      mode === "hover"
        ? () => {
            if (!rows.current?.contains(document.activeElement)) close();
          }
        : undefined,
    );
  }

  if (!available) return null;
  return (
    <>
      <Tooltip content="Working sessions" disabled={open}>
        <button
          type="button"
          ref={anchor}
          class="working-sessions-toggle"
          aria-label={`Working sessions: ${count}`}
          aria-haspopup="dialog"
          aria-expanded={open}
          aria-controls={open ? menuId : undefined}
          onPointerEnter={(event) => {
            if (canHover && mode !== "explicit")
              enter(event, open ? undefined : () => setMode("hover"));
          }}
          onPointerLeave={pointerLeave}
          onClick={() => {
            cancel();
            setMode(mode === "explicit" ? null : "explicit");
          }}
        >
          <Icon name="chats" />
          {count > 0 && (
            <span class="working-sessions-count" aria-hidden="true">
              {count}
            </span>
          )}
        </button>
      </Tooltip>
      {open && (
        <Popover
          id={menuId}
          anchor={anchor}
          class="working-sessions-menu"
          label="Working sessions"
          initialFocus={first}
          autoFocus={mode === "explicit"}
          onPointerEnter={cancel}
          onPointerLeave={pointerLeave}
          onClose={close}
        >
          <div
            ref={rows}
            onKeyDown={(event) => {
              if (!isOptionNavigationKey(event.key)) return;
              event.preventDefault();
              const buttons = Array.from(event.currentTarget.querySelectorAll("button"));
              const index = buttons.findIndex((button) => button === event.target);
              buttons[nextOptionIndex(event.key, index, buttons.length)]?.focus();
            }}
          >
            {count === 0 && <p class="working-sessions-empty">No other working sessions</p>}
            {tabs.map(({ id, title, status }, index) => (
              <button
                key={id}
                ref={index === 0 ? first : null}
                type="button"
                class="working-session-row"
                onClick={() => {
                  close();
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
