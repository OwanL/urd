import { memo } from "preact/compat";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import { EditableMessage } from "../message-editing/EditableMessage.tsx";
import { boundaryResponseStatus, type ResponseStatusContext } from "../prepass/PrepassRows.tsx";
import { CompactionMarker } from "../transcript/CompactionMarker.tsx";
import { WorkDisclosure } from "../transcript/WorkDisclosure.tsx";
import { workDisclosureLabel } from "../transcript/WorkDisclosurePresentation.ts";
import {
  AgentQuestionExchange,
  AgentToolExchange,
  isAgentExchange,
} from "../transcript/tool-calls/AgentExchange.tsx";
import { ToolRow } from "../transcript/tool-calls/ToolRow.tsx";
import type { SubagentRowPresentation } from "../transcript/tool-calls/SubagentPresentation.ts";
import { toolRowStatus } from "../transcript/tool-calls/ToolRowPresentation.ts";
import { TranscriptImage } from "./TranscriptImage.tsx";
import { MarkdownContent } from "./TranscriptMarkdown.tsx";
import { SubagentRow } from "./SubagentRow.tsx";
import { useViewport, type ViewportActivity } from "./ViewportActivity.ts";
import "./content.css";

export const BlockContent = memo(function BlockContent({
  block,
  row,
  first,
  last,
  editable,
  subagent,
  client,
  sessionId,
  viewport,
  openWork,
  workPinned,
  onToggleFold,
  responseStatusContext,
}: {
  block: TranscriptBlock;
  row: TranscriptRow;
  first: boolean;
  last: boolean;
  editable: boolean;
  subagent?: SubagentRowPresentation | undefined;
  client: SessionClient;
  sessionId: string;
  viewport: ViewportActivity;
  openWork?: ReadonlySet<string> | undefined;
  workPinned?: boolean | undefined;
  onToggleFold?: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  responseStatusContext?: ResponseStatusContext | undefined;
}) {
  const descriptor = row.entry;
  const entry = descriptor.entry;
  const status =
    responseStatusContext &&
    boundaryResponseStatus(
      entry.kind,
      descriptor.response,
      descriptor.preparation,
      responseStatusContext,
      entry.historyRevision,
    );
  if (block.kind === "workedFor") {
    if (!row.fold) return null;
    const work = {
      executionId: entry.executionId,
      firstEntry: entry,
      first: true,
      workingMs: row.fold.workingMs,
    };
    return onToggleFold ? (
      <WorkDisclosure
        work={work}
        open={openWork?.has(entry.executionId) ?? false}
        placeholder={workPinned}
        onToggle={(_, trigger) => {
          const root = viewport.root;
          if (!root) return;
          const blockTop = trigger.closest("[data-projected-block]")?.getBoundingClientRect().top;
          onToggleFold(
            entry,
            (blockTop ?? trigger.getBoundingClientRect().top) - root.getBoundingClientRect().top,
          );
        }}
      />
    ) : (
      <div class="projected-work-summary">{workDisclosureLabel(row.fold.workingMs)}</div>
    );
  }
  let content;
  if (block.kind === "markdown" || block.kind === "user" || block.kind === "text") {
    const markdown = block.markdown && (
      <MarkdownContent
        markdown={block.markdown}
        renderImage={(key, alt, canOpen) => {
          const image = row.managedImages.find((item) => item.key === key);
          return (
            <TranscriptImage
              sessionId={sessionId}
              source={{
                kind: "managed",
                key: key ?? "",
                entry,
                width: image?.width ?? null,
                height: image?.height ?? null,
              }}
              alt={alt}
              canOpen={canOpen}
              viewport={viewport}
            />
          );
        }}
      />
    );
    const body = markdown && (
      <div
        class={`message message-${entry.kind === "user" && !descriptor.agentQuestion ? "user" : "assistant"}`}
      >
        <div class="markdown-renderer">{markdown}</div>
      </div>
    );
    const images = entry.kind === "user" && first ? (descriptor.images ?? []) : [];
    const imagesView = images.length > 0 && (
      <div class="message message-user transcript-user-images">
        {images.map((image) => (
          <TranscriptImage
            key={image.imageId}
            sessionId={sessionId}
            source={{ kind: "user", ...image }}
            viewport={viewport}
          />
        ))}
      </div>
    );
    content = descriptor.agentQuestion ? (
      <AgentQuestionExchange senderTitle={descriptor.agentQuestion.senderTitle} body={body} />
    ) : editable ? (
      <EditableMessage
        entry={entry}
        text={descriptor.text ?? undefined}
        images={descriptor.images ?? []}
      >
        {imagesView}
        {body}
      </EditableMessage>
    ) : (
      <>
        {imagesView}
        {body}
      </>
    );
  } else if (block.kind === "compaction" && descriptor.compaction) {
    content = (
      <CompactionMarker
        client={client}
        sessionId={sessionId}
        entry={entry}
        compaction={descriptor.compaction}
      />
    );
  } else if (descriptor.tool?.name === "subagent") {
    content = subagent && subagent.kind !== "hidden" && (
      <SubagentRow
        row={row}
        sessionId={sessionId}
        client={client}
        viewport={viewport}
        presentation={subagent}
        modelNames={responseStatusContext?.modelNames}
      />
    );
  } else if (descriptor.tool) {
    content = (
      <TranscriptToolRow row={row} client={client} sessionId={sessionId} viewport={viewport} />
    );
  }
  return (
    <div class="projected-block-content">
      {first && status?.before}
      {content}
      {last && status?.after}
    </div>
  );
});

function TranscriptToolRow({
  row,
  client,
  sessionId,
  viewport,
}: {
  row: TranscriptRow;
  client: SessionClient;
  sessionId: string;
  viewport: ViewportActivity;
}) {
  const { entry: descriptor, toolLabel } = row;
  const { tool, entry } = descriptor;
  const completion = entry.kind === "toolCompletion";
  const root = useViewport(
    viewport,
    Boolean(tool && toolRowStatus(tool, completion) === "running"),
  );
  if (!tool) return null;
  return toolLabel && isAgentExchange(descriptor, toolLabel) ? (
    <AgentToolExchange
      client={client}
      sessionId={sessionId}
      entry={entry}
      tool={tool}
      label={toolLabel}
      root={root}
      paused={!root}
    />
  ) : (
    <ToolRow tool={tool} label={toolLabel} completion={completion} root={root} paused={!root} />
  );
}
