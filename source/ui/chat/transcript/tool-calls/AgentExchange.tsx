import type { ComponentChildren } from "preact";
import type {
  TranscriptEntryDescriptor,
  TranscriptToolFacts,
  ToolCallLabel,
} from "../../../sessions/transcript/Messages.ts";
import { Icon } from "../../../controls/Icon.tsx";
import { ToolRow } from "./ToolRow.tsx";
import "./agent-exchange.css";

export function isAgentExchange(
  descriptor: TranscriptEntryDescriptor,
  label: ToolCallLabel | null,
): boolean {
  if (!descriptor.tool)
    return descriptor.entry.kind === "user" && Boolean(descriptor.agentQuestion);
  return (
    descriptor.entry.kind === "tool" &&
    (label?.icon === "askAgent" || label?.icon === "answerAgent")
  );
}

export function AgentQuestionExchange({
  senderTitle,
  body,
}: {
  senderTitle: string | null;
  body: ComponentChildren;
}) {
  return (
    <div class="agent-exchange">
      <div class="tool-row agent-exchange-header">
        <span class="tool-row-icon is-static" role="img" aria-label="Agent question">
          <Icon name="ask" />
        </span>
        <span class="tool-row-title">{senderTitle ?? "An agent"}</span>
        <span class="tool-row-detail">asked</span>
      </div>
      <div class="agent-exchange-body">{body}</div>
    </div>
  );
}

// Agent calls use the shared on-demand tool inspection surface.
export function AgentToolExchange({
  tool,
  label,
  root,
  paused,
}: {
  tool: TranscriptToolFacts;
  label: ToolCallLabel;
  root: HTMLElement | null;
  paused: boolean;
}) {
  const headerLabel = {
    ...label,
    title: label.icon === "answerAgent" ? "Answer" : `Asked ${label.title}`,
    detail: null,
  };
  return <ToolRow tool={tool} label={headerLabel} root={root} paused={paused} />;
}
