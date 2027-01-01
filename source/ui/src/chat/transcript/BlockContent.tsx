import { memo } from "preact/compat";
import { useContext } from "preact/hooks";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptEntryRef } from "../../sessions/transcript/Messages.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import { EditableMessage } from "../message-editing/EditableMessage.tsx";
import {
  boundaryResponseStatus,
  PrepassRows,
  type ResponseStatusContext,
} from "../prepass/PrepassRows.tsx";
import { CompactionMarker } from "./CompactionMarker.tsx";
import { WorkDisclosure } from "./WorkDisclosure.tsx";
import { workDisclosureLabel } from "./WorkDisclosurePresentation.ts";
import {
  AgentQuestionExchange,
  AgentToolExchange,
  isAgentExchange,
} from "./tool-calls/agent-exchange/AgentExchange.tsx";
import { ToolRow } from "./tool-calls/ToolRow.tsx";
import type { SubagentRowPresentation } from "./tool-calls/subagents/SubagentPresentation.ts";
import { toolRowStatus, type ToolRowLabel } from "./tool-calls/ToolRowPresentation.ts";
import { TranscriptImage } from "./images/TranscriptImage.tsx";
import { TranscriptUserImages } from "./images/TranscriptUserImages.tsx";
import { MarkdownContent } from "./markdown/TranscriptMarkdown.tsx";
import { UserMessageBubble } from "./UserMessageBubble.tsx";
import { SubagentRow } from "./tool-calls/subagents/SubagentRow.tsx";
import {
  LiveExecutionContext,
  useViewport,
  type ViewportActivity,
} from "./viewport/ViewportActivity.ts";
import "./content.css";

export const BlockContent = memo(function BlockContent({
  block,
  row,
  first,
  last,
  followsTable = false,
  editable,
  subagent,
  joinsPrevious = row.entry.tool?.batchedWithPrevious ?? false,
  batchContinues = row.entry.tool?.batchedWithNext ?? false,
  draftLabel,
  client,
  sessionId,
  viewport,
  openWork,
  requestedOpen,
  onToggleFold,
  responseStatusContext,
}: {
  block: TranscriptBlock;
  row: TranscriptRow;
  first: boolean;
  last: boolean;
  followsTable?: boolean;
  editable: boolean;
  subagent?: SubagentRowPresentation | undefined;
  joinsPrevious?: boolean;
  batchContinues?: boolean;
  draftLabel?: ToolRowLabel | undefined;
  client: SessionClient;
  sessionId: string;
  viewport: ViewportActivity;
  openWork?: ReadonlySet<string> | undefined;
  requestedOpen?: boolean | undefined;
  onToggleFold?: ((entry: TranscriptEntryRef, viewportOffset: number) => void) | undefined;
  responseStatusContext?: ResponseStatusContext | undefined;
}) {
  const descriptor = row.entry;
  const entry = descriptor.entry;
  const status =
    responseStatusContext &&
    boundaryResponseStatus(
      entry,
      descriptor.response,
      descriptor.preparation?.filter(
        (summary) => !row.preparationInWork?.includes(summary.category),
      ),
      responseStatusContext,
    );
  if (block.kind === "workedFor") {
    if (!row.fold) return null;
    const open = openWork?.has(entry.executionId) ?? false;
    const preparationByBoundary = new Map<
      string,
      NonNullable<typeof row.fold.preparation>[number][]
    >();
    for (const summary of row.fold.preparation ?? []) {
      const summaries = preparationByBoundary.get(summary.boundaryId) ?? [];
      summaries.push(summary);
      preparationByBoundary.set(summary.boundaryId, summaries);
    }
    return (
      <div class="transcript-block-content" data-live-height-content>
        {onToggleFold ? (
          <WorkDisclosure
            workingMs={row.fold.workingMs}
            open={open}
            requestedOpen={requestedOpen ?? open}
            onToggle={(trigger) => {
              const root = viewport.root;
              if (!root) return;
              const blockTop = trigger
                .closest("[data-transcript-block]")
                ?.getBoundingClientRect().top;
              onToggleFold(
                entry,
                (blockTop ?? trigger.getBoundingClientRect().top) -
                  root.getBoundingClientRect().top,
              );
            }}
          />
        ) : (
          <div class="transcript-work-summary">{workDisclosureLabel(row.fold.workingMs)}</div>
        )}
        {open &&
          responseStatusContext &&
          [...preparationByBoundary].map(([boundary, preparation]) => (
            <PrepassRows
              key={boundary}
              preparation={preparation}
              context={responseStatusContext}
              historyRevision={entry.historyRevision}
              executionId={entry.executionId}
            />
          ))}
      </div>
    );
  }
  let content;
  if (block.kind === "markdown" || block.kind === "user" || block.kind === "text") {
    const markdown = block.markdown && (
      <MarkdownContent
        markdown={block.markdown}
        liveAssistant={
          last && descriptor.text?.from.message.role === "assistant" && !descriptor.text.isClosed
        }
        followsTable={followsTable}
        browserLinks={entry.kind === "text" ? "message" : undefined}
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
    const images = descriptor.images;
    const attachments = first && !!images?.length && (
      <TranscriptUserImages
        images={images}
        sessionId={sessionId}
        viewport={viewport}
        submissionId={entry.entryId}
        historyRevision={entry.historyRevision}
      />
    );
    const body =
      entry.kind === "user" && !descriptor.agentQuestion ? (
        <UserMessageBubble
          first={first}
          last={last}
          multiline={(block.markdown?.geometry.lineBreaks ?? 0) > 0}
          images={attachments}
        >
          {markdown}
        </UserMessageBubble>
      ) : (
        markdown && (
          <div class="message message-assistant">
            <div class="markdown-renderer">{markdown}</div>
          </div>
        )
      );
    content = descriptor.agentQuestion ? (
      <AgentQuestionExchange senderTitle={descriptor.agentQuestion.senderTitle} body={body} />
    ) : editable ? (
      <EditableMessage entry={entry} text={descriptor.text ?? undefined} images={images}>
        {body}
      </EditableMessage>
    ) : (
      body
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
      <TranscriptToolRow
        row={row}
        client={client}
        sessionId={sessionId}
        viewport={viewport}
        joinsPrevious={joinsPrevious}
        batchContinues={batchContinues}
        draftLabel={draftLabel}
      />
    );
  }
  return (
    <div class="transcript-block-content" data-live-height-content>
      {first && status?.before}
      {content}
      {last && status?.after}
      {last && descriptor.executionError && (
        <div class="chat-status" role="status">
          <span class="inline-error">{descriptor.executionError}</span>
        </div>
      )}
    </div>
  );
});

function TranscriptToolRow({
  row,
  client,
  sessionId,
  viewport,
  joinsPrevious,
  batchContinues,
  draftLabel,
}: {
  row: TranscriptRow;
  client: SessionClient;
  sessionId: string;
  viewport: ViewportActivity;
  joinsPrevious: boolean;
  batchContinues: boolean;
  draftLabel?: ToolRowLabel | undefined;
}) {
  const { entry: descriptor, toolLabel } = row;
  const { tool, entry } = descriptor;
  const completion = entry.kind === "toolCompletion";
  const live = useContext(LiveExecutionContext) === entry.executionId;
  const root = useViewport(
    viewport,
    Boolean(live && tool && toolRowStatus(tool, completion) === "running"),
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
    <ToolRow
      tool={tool}
      label={draftLabel?.title ? draftLabel : toolLabel}
      completion={completion}
      root={root}
      paused={!root}
      joinsPrevious={joinsPrevious}
      batchContinues={batchContinues}
    />
  );
}
