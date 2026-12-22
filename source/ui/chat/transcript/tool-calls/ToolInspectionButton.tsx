import { useLayoutEffect, useRef } from "preact/hooks";
import { Icon } from "../../../controls/Icon.tsx";
import type { TranscriptToolFacts } from "../../../sessions/transcript/Messages.ts";
import type { InspectionSource } from "./ToolRowInteractionTypes.ts";
import { useToolRowInteractions } from "./ToolRowInteractions.tsx";

type Props = Omit<InspectionSource, "requestId" | "callId" | "toolName" | "resultStamp"> & {
  tool: TranscriptToolFacts;
  className: string;
  inspectLabel: string;
  hasCompletion?: boolean;
};

export function ToolInspectionButton({
  tool,
  className,
  inspectLabel,
  label,
  iconName,
  target,
  status,
  elapsedMs,
  returned,
  fallbackText,
  fallbackMarkdown,
  hasCompletion,
}: Props) {
  const button = useRef<HTMLButtonElement>(null);
  const { registerInspection, openInspection, openAnchor, leaveSource, blurSource } =
    useToolRowInteractions();
  useLayoutEffect(
    () =>
      registerInspection(button.current!, {
        requestId: tool.requestId,
        callId: tool.callId,
        toolName: tool.name,
        resultStamp: JSON.stringify([tool.isClosed, tool.outcome, tool.endedAt, hasCompletion]),
        returned,
        label,
        iconName,
        target,
        status,
        elapsedMs,
        fallbackText,
        fallbackMarkdown,
      }),
    [
      registerInspection,
      tool,
      hasCompletion,
      returned,
      label,
      iconName,
      target,
      status,
      elapsedMs,
      fallbackText,
      fallbackMarkdown,
    ],
  );

  return (
    <button
      ref={button}
      type="button"
      class={className}
      aria-label={`Inspect ${inspectLabel}`}
      aria-haspopup="dialog"
      aria-expanded={openAnchor !== null && openAnchor === button.current}
      data-tool-icon={iconName}
      onPointerEnter={(event) => {
        if (event.pointerType !== "touch")
          openInspection(event.currentTarget, "hover", { x: event.clientX, y: event.clientY });
      }}
      onPointerLeave={(event) => {
        if (event.pointerType !== "touch") leaveSource(event.currentTarget);
      }}
      onFocus={(event) => {
        if (event.currentTarget.matches(":focus-visible"))
          openInspection(event.currentTarget, "focus");
      }}
      onBlur={(event) => blurSource(event.currentTarget, event.relatedTarget)}
      onClick={(event) => openInspection(event.currentTarget, "click")}
    >
      <Icon name={iconName} />
    </button>
  );
}
