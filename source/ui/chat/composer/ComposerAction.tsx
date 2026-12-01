import type { ComponentChildren } from "preact";
import { useRef } from "preact/hooks";
import { Tooltip } from "../../controls/Tooltip.tsx";
import type { BackgroundTools } from "../../sessions/SessionSnapshot.ts";
import "../../controls/icon-button.css";
import "./background-tools.css";

export type ComposerActionState = "idle" | "starting" | "working" | "background" | "stopping";

interface ComposerActionProps {
  state: ComposerActionState;
  action: "send" | "continue" | "stop" | null;
  executionId: string | null;
  label: string;
  hint: ComponentChildren;
  backgroundTools: BackgroundTools | null;
  onActivate(): void;
}

function BackgroundToolsList({ names, additionalCount }: BackgroundTools) {
  return (
    <ul class="composer-background-tools">
      {names.map((name, index) => (
        <li key={index}>{name}</li>
      ))}
      {additionalCount > 0 && <li>{additionalCount} more</li>}
    </ul>
  );
}

export function ComposerAction({
  state,
  action,
  executionId,
  label,
  hint,
  backgroundTools,
  onActivate,
}: ComposerActionProps) {
  const actionIdentity = action === "stop" ? `stop:${executionId}` : action;
  const pressedAction = useRef<string | null | undefined>(undefined);
  const shape =
    state === "idle" ? "M6 4 L20 12 L6 20 L6 12 Z" : "M4.5 4.5 L19.5 4.5 L19.5 19.5 L4.5 19.5 Z";

  const tools = state === "background" ? backgroundTools : null;
  const content =
    tools && (tools.names.length > 0 || tools.additionalCount > 0) ? (
      <>
        {hint}
        <BackgroundToolsList {...tools} />
      </>
    ) : (
      hint
    );

  return (
    <Tooltip content={content}>
      <button
        type="button"
        class="icon-button composer-action"
        data-state={state}
        aria-label={label}
        aria-busy={state === "starting" || state === "stopping"}
        aria-disabled={action === null}
        onPointerDown={() => {
          pressedAction.current = actionIdentity;
        }}
        onPointerCancel={() => {
          pressedAction.current = null;
        }}
        onKeyDown={(event) => {
          if (event.key !== "Enter" && event.key !== " ") return;
          if (event.repeat) event.preventDefault();
          else pressedAction.current = actionIdentity;
        }}
        onBlur={() => {
          if (pressedAction.current !== undefined) pressedAction.current = null;
        }}
        onFocus={() => {
          if (pressedAction.current === null && action !== null) pressedAction.current = undefined;
        }}
        onClick={() => {
          const pressed = pressedAction.current;
          pressedAction.current = undefined;
          // A press must not change action or target a different execution on release.
          if (action !== null && (pressed === undefined || pressed === actionIdentity))
            onActivate();
        }}
      >
        <svg class="composer-action-icon" viewBox="0 0 24 24" aria-hidden="true" focusable="false">
          <path class="composer-action-shape" d={shape} />
        </svg>
      </button>
    </Tooltip>
  );
}
