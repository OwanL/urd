import type { ComponentChildren } from "preact";
import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Tooltip } from "../../controls/Tooltip.tsx";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { ChatStatus } from "../activity/ChatStatus.ts";
import { ActivityPopover } from "./activity/ActivityPopover.tsx";
import { ComposerActionGlyph } from "./ComposerActionGlyph.tsx";
import "../../controls/icon-button.css";

export type ComposerRun = Pick<
  ChatStatus["run"],
  | "status"
  | "working"
  | "manualCompaction"
  | "executionId"
  | "interruptId"
  | "resumeCheckpoint"
  | "pendingResumeOperationId"
  | "activeResumeOperationId"
  | "backgroundWork"
  | "backgroundTools"
>;

export interface ComposerButton {
  state: "idle" | "starting" | "working" | "background" | "stopping";
  action: "send" | "continue" | "stop" | null;
  label: string;
}

interface ComposerActionProps extends ComposerButton {
  run: ComposerRun | undefined;
  startInterruptKey?: string | undefined;
  hint: ComponentChildren;
  activityEnabled: boolean;
  activityClient: SessionClient | null;
  activitySessionId: string | null;
  onActivate(): void;
}

export function ComposerAction({
  state,
  action,
  run,
  startInterruptKey,
  label,
  hint,
  activityEnabled,
  activityClient,
  activitySessionId,
  onActivate,
}: ComposerActionProps) {
  const executionId = run?.executionId ?? null;
  const actionIdentity = JSON.stringify(
    startInterruptKey
      ? [action, activitySessionId, startInterruptKey]
      : [
          action,
          activitySessionId,
          executionId,
          run?.interruptId,
          run?.pendingResumeOperationId,
          run?.activeResumeOperationId,
        ],
  );
  const pressedAction = useRef<string | null | undefined>(undefined);
  const anchor = useRef<HTMLButtonElement>(null);
  const activityAnchor = useRef<HTMLButtonElement>(null);
  const id = useId();
  const [open, setOpen] = useState(false);
  const [explicit, setExplicit] = useState(false);
  const [entry, setEntry] = useState<{ edge: "first" | "last" } | null>(null);
  const enterTimer = useRef<number | undefined>(undefined);
  const leaveTimer = useRef<number | undefined>(undefined);
  const available = activityEnabled && state !== "idle";
  const visible = open && available;

  useLayoutEffect(() => {
    if (pressedAction.current !== undefined && pressedAction.current !== actionIdentity)
      pressedAction.current = null;
  }, [actionIdentity]);

  useLayoutEffect(() => {
    if (!available) {
      setOpen(false);
      setExplicit(false);
      setEntry(null);
    }
    return () => {
      window.clearTimeout(enterTimer.current);
      window.clearTimeout(leaveTimer.current);
    };
  }, [available]);

  function close() {
    window.clearTimeout(enterTimer.current);
    window.clearTimeout(leaveTimer.current);
    setOpen(false);
    setExplicit(false);
    setEntry(null);
  }

  function closeAfterGap() {
    window.clearTimeout(enterTimer.current);
    window.clearTimeout(leaveTimer.current);
    if (!visible || explicit) return;
    // Give the pointer time to cross the gap between the button and the surface.
    leaveTimer.current = window.setTimeout(() => {
      const focus = document.activeElement;
      if (focus === anchor.current || document.getElementById(id)?.contains(focus)) return;
      close();
    }, 220);
  }

  return (
    <>
      {available && (
        <button
          ref={activityAnchor}
          type="button"
          class="composer-activity-trigger"
          aria-haspopup="dialog"
          aria-expanded={visible && explicit}
          aria-controls={visible && explicit ? id : undefined}
          onClick={() => {
            if (visible && explicit) close();
            else {
              window.clearTimeout(enterTimer.current);
              window.clearTimeout(leaveTimer.current);
              setEntry(null);
              setExplicit(true);
              setOpen(true);
            }
          }}
        >
          Activity
        </button>
      )}
      <Tooltip content={hint} disabled={state !== "idle"}>
        <button
          ref={anchor}
          type="button"
          class="icon-button composer-action"
          data-state={state}
          aria-label={label}
          aria-busy={state === "starting" || state === "stopping"}
          aria-disabled={action === null}
          aria-haspopup={available ? "dialog" : undefined}
          aria-expanded={available ? visible : undefined}
          aria-controls={visible ? id : undefined}
          onPointerEnter={(event) => {
            if (!available || event.pointerType === "touch") return;
            window.clearTimeout(leaveTimer.current);
            if (visible) return;
            enterTimer.current = window.setTimeout(() => setOpen(true), 300);
          }}
          onPointerLeave={closeAfterGap}
          onPointerDown={(event) => {
            pressedAction.current = actionIdentity;
            // Tapping Send shouldn't dismiss the keyboard between messages.
            if (
              action === "send" &&
              event.pointerType === "touch" &&
              event.currentTarget.form?.querySelector("textarea:focus")
            )
              event.preventDefault();
          }}
          onPointerCancel={() => {
            pressedAction.current = null;
          }}
          onKeyDown={(event) => {
            if (available && (event.key === "ArrowDown" || event.key === "ArrowUp")) {
              event.preventDefault();
              window.clearTimeout(leaveTimer.current);
              window.clearTimeout(enterTimer.current);
              setEntry({ edge: event.key === "ArrowDown" ? "first" : "last" });
              setOpen(true);
            }
            if (event.key !== "Enter" && event.key !== " ") return;
            if (event.repeat) event.preventDefault();
            else pressedAction.current = actionIdentity;
          }}
          onBlur={() => {
            if (pressedAction.current !== undefined) pressedAction.current = null;
          }}
          onFocus={(event) => {
            if (pressedAction.current === null && action !== null)
              pressedAction.current = undefined;
            if (!available || !event.currentTarget.matches(":focus-visible")) return;
            window.clearTimeout(leaveTimer.current);
            window.clearTimeout(enterTimer.current);
            setOpen(true);
          }}
          onClick={() => {
            const pressed = pressedAction.current;
            pressedAction.current = undefined;
            if (available) close();
            // A press must not change action or target a different control on release.
            if (action !== null && (pressed === undefined || pressed === actionIdentity))
              onActivate();
          }}
        >
          <ComposerActionGlyph idle={state === "idle"} />
        </button>
      </Tooltip>
      {state !== "idle" && (
        <ActivityPopover
          key={JSON.stringify([activitySessionId, executionId])}
          anchor={explicit ? activityAnchor : anchor}
          id={id}
          open={visible}
          client={activityClient}
          rootId={activitySessionId}
          executionId={executionId}
          fallback={
            state === "working"
              ? "Working"
              : state === "background"
                ? "Waiting for background tools"
                : label
          }
          backgroundTools={state === "background" ? (run?.backgroundTools ?? null) : null}
          allowStop={action === "stop"}
          entry={entry}
          onClose={close}
          onPointerEnter={() => window.clearTimeout(leaveTimer.current)}
          onPointerLeave={closeAfterGap}
        />
      )}
    </>
  );
}
