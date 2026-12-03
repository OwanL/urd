import { memo } from "preact/compat";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type {
  ProjectedTranscriptBlock,
  ProjectedTranscriptRow,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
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
import { toolRowStatus } from "../transcript/tool-calls/ToolRowPresentation.ts";
import { ProjectedImage } from "./ProjectedImage.tsx";
import { ProjectedMarkdown } from "./ProjectedMarkdown.tsx";
import type { ProjectedMarkdownValues } from "./ProjectedMarkdownModel.ts";
import { ProjectedSubagentRow } from "./ProjectedSubagentRow.tsx";
import {
  useProjectedViewport,
  type ProjectedViewportActivity,
} from "./ProjectedViewportActivity.ts";
import "./projected-content.css";

export const ProjectedBlockContent = memo(function ProjectedBlockContent({
  block,
  row,
  first,
  last,
  client,
  sessionId,
  viewport,
  openWork,
  onToggleFold,
  responseStatusContext,
  values,
}: {
  block: ProjectedTranscriptBlock;
  row: ProjectedTranscriptRow;
  first: boolean;
  last: boolean;
  client: SessionClient;
  sessionId: string;
  viewport: ProjectedViewportActivity;
  openWork?: ReadonlySet<string> | undefined;
  onToggleFold?: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  responseStatusContext?: ResponseStatusContext | undefined;
  values: ProjectedMarkdownValues;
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
      <ProjectedMarkdown
        markdown={block.markdown}
        values={values}
        renderImage={(key, alt, canOpen) => {
          const image = row.managedImages.find((item) => item.key === key);
          return (
            <ProjectedImage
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
          <ProjectedImage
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
    ) : first && entry.kind === "user" ? (
      <EditableMessage entry={entry} text={descriptor.text ?? undefined} images={images}>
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
    const presentation =
      entry.kind === "toolCompletion"
        ? {
            kind: "completion" as const,
            heading: "Subagent" as const,
            hasCompletion: true as const,
          }
        : { kind: "call" as const, heading: "Subagent" as const, hasCompletion: false };
    content = (
      <ProjectedSubagentRow
        row={row}
        sessionId={sessionId}
        client={client}
        viewport={viewport}
        presentation={presentation}
        modelNames={responseStatusContext?.modelNames}
      />
    );
  } else if (descriptor.tool) {
    content = (
      <ProjectedToolRow row={row} client={client} sessionId={sessionId} viewport={viewport} />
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

function ProjectedToolRow({
  row,
  client,
  sessionId,
  viewport,
}: {
  row: ProjectedTranscriptRow;
  client: SessionClient;
  sessionId: string;
  viewport: ProjectedViewportActivity;
}) {
  const { entry: descriptor, toolLabel } = row;
  const { tool, entry } = descriptor;
  const completion = entry.kind === "toolCompletion";
  const root = useProjectedViewport(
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
