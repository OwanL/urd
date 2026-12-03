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
import { ProjectedImage } from "./ProjectedImage.tsx";
import { ProjectedMarkdown } from "./ProjectedMarkdown.tsx";
import type { projectedMarkdownValues } from "./ProjectedMarkdownModel.ts";
import { ProjectedSubagentRow } from "./ProjectedSubagentRow.tsx";
import "./projected-content.css";

export const ProjectedBlockContent = memo(function ProjectedBlockContent({
  block,
  row,
  first,
  last,
  client,
  sessionId,
  root,
  active,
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
  root: HTMLElement | null;
  active: boolean;
  openWork?: ReadonlySet<string> | undefined;
  onToggleFold?: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  responseStatusContext?: ResponseStatusContext | undefined;
  values: ReturnType<typeof projectedMarkdownValues>;
}) {
  const descriptor = row.entry;
  const entry = descriptor.entry;
  const paused = !active || !root;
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
  if (block.kind === "markdownValue") return null;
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
              root={root}
              paused={paused}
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
            root={root}
            paused={paused}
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
        root={root}
        paused={paused}
        presentation={presentation}
        modelNames={responseStatusContext?.modelNames}
      />
    );
  } else if (descriptor.tool && row.toolLabel && isAgentExchange(descriptor, row.toolLabel)) {
    content = (
      <AgentToolExchange
        client={client}
        sessionId={sessionId}
        entry={entry}
        tool={descriptor.tool}
        label={row.toolLabel}
        root={root}
        paused={paused}
      />
    );
  } else if (descriptor.tool) {
    content = (
      <ToolRow
        tool={descriptor.tool}
        label={row.toolLabel}
        completion={entry.kind === "toolCompletion"}
        root={root}
        paused={paused}
      />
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
