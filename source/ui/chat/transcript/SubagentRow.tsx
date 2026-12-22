import { useContext, useEffect, useRef, useState } from "preact/hooks";
import { HoverPopover } from "../../controls/HoverPopover.tsx";
import { BackgroundCallIcon } from "../BackgroundCallIcon.tsx";
import { Icon } from "../../controls/Icon.tsx";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { SubagentCall } from "../../sessions/SubagentCall.ts";
import type { TranscriptRow } from "../../sessions/transcript/TranscriptProtocol.ts";
import { toolCallIcons } from "../ToolCallIcons.ts";
import { backgroundWaitLabel } from "../RunActivity.ts";
import { RunActivityIndicator } from "../RunActivityLine.tsx";
import { contextMeter } from "../TokenCountFormatting.ts";
import { modelDisplayName } from "../prepass/PrepassPresentation.ts";
import {
  shortSubagentModel,
  subagentCostLabel,
  subagentElapsed,
} from "../subagents/SubagentMetrics.ts";
import { SubagentNavigationContext } from "../subagents/SubagentNavigation.ts";
import { LiveExecutionContext, useViewport, type ViewportActivity } from "./ViewportActivity.ts";
import { SubagentCostControl } from "./tool-calls/SubagentCostControl.tsx";
import type { SubagentRowPresentation } from "./tool-calls/SubagentPresentation.ts";
import { InlineMarkdownPreview } from "./tool-calls/InlineMarkdownPreview.tsx";
import { ToolRowPreview } from "./tool-calls/ToolRow.tsx";
import { subscribeToToolRowClock } from "./tool-calls/ToolRowClock.ts";
import {
  toolElapsedMilliseconds,
  toolRowStatus,
  toolStatusLabels,
} from "./tool-calls/ToolRowPresentation.ts";
import { ToolInspectionButton } from "./tool-calls/ToolInspectionButton.tsx";
import { useSubagentCall } from "./tool-calls/useSubagentCall.ts";
import "./tool-calls/subagent-row.css";

export function SubagentRow({
  row,
  sessionId,
  presentation,
  modelNames,
  client,
  viewport,
}: {
  row: TranscriptRow;
  sessionId: string;
  presentation: Exclude<SubagentRowPresentation, { kind: "hidden" }>;
  modelNames?: ReadonlyMap<string, string> | undefined;
  client: SessionClient;
  viewport: ViewportActivity;
}) {
  const navigate = useContext(SubagentNavigationContext);
  const { child } = row;
  const tool = row.entry.tool;
  const node = useRef<HTMLDivElement>(null);
  const [visible, setVisible] = useState(false);
  const [now, setNow] = useState(Date.now);
  const root = useViewport(viewport);
  const live = useContext(LiveExecutionContext) === row.entry.entry.executionId;
  const { details: polledDetails, fresh } = useSubagentCall(client, sessionId, row, visible);
  const boardTitle = child?.title?.trim() ?? "";
  const boardCostUsd = child?.costUsd ?? null;
  const boardCostPartial = child?.costPartial ?? false;
  const freshness = useRef({
    polled: polledDetails,
    boardTitle,
    boardCostUsd,
    boardCostPartial,
    preferBoardTitle: false,
    preferBoardCost: false,
  });
  if (freshness.current.polled !== polledDetails) {
    freshness.current.polled = polledDetails;
    freshness.current.preferBoardTitle = false;
    freshness.current.preferBoardCost = false;
  }
  if (freshness.current.boardTitle !== boardTitle) {
    freshness.current.boardTitle = boardTitle;
    if (boardTitle) freshness.current.preferBoardTitle = true;
  }
  if (
    freshness.current.boardCostUsd !== boardCostUsd ||
    freshness.current.boardCostPartial !== boardCostPartial
  ) {
    freshness.current.boardCostUsd = boardCostUsd;
    freshness.current.boardCostPartial = boardCostPartial;
    if (boardCostUsd !== null || boardCostPartial) freshness.current.preferBoardCost = true;
  }
  const currentDetails =
    polledDetails &&
    child &&
    (child.costUsd !== null || child.costPartial) &&
    (freshness.current.preferBoardCost ||
      (polledDetails.cost.total.usd === null && !polledDetails.cost.total.partial))
      ? {
          ...polledDetails,
          cost: {
            ...polledDetails.cost,
            total: { usd: child.costUsd, partial: child.costPartial },
          },
        }
      : polledDetails;
  const elapsed = tool ? subagentElapsed(currentDetails, tool, now) : null;
  const running = elapsed?.running ?? false;
  const outcome = tool ? toolRowStatus(tool, presentation.hasCompletion) : "unknown";
  const settled = presentation.hasCompletion || tool?.isClosed === true;
  const fallback =
    settled && !currentDetails?.live && currentDetails?.activity?.kind === "text"
      ? currentDetails.activity
      : null;
  const polledTitle = currentDetails?.titlePending ? "" : (currentDetails?.title?.trim() ?? "");
  const knownTitle =
    (freshness.current.preferBoardTitle ? boardTitle || polledTitle : polledTitle || boardTitle) ||
    currentDetails?.title?.trim() ||
    "";
  const naming = Boolean(
    !settled &&
    ((currentDetails?.titlePending && !boardTitle) || (!knownTitle && outcome === "running")),
  );
  const waiting =
    live &&
    fresh &&
    !settled &&
    currentDetails?.live === true &&
    currentDetails.waitingForBackgroundTools === true;
  const state = naming ? "naming" : waiting ? "waiting" : outcome;
  const title = naming
    ? "Starting subagent…"
    : knownTitle || (presentation.kind === "completion" ? "Subagent result" : "Subagent call");

  useEffect(() => {
    if (!root || !node.current) {
      setVisible(false);
      return;
    }
    const observer = new IntersectionObserver(
      ([entry]) => setVisible(entry?.isIntersecting ?? false),
      { root },
    );
    observer.observe(node.current);
    return () => observer.disconnect();
  }, [root]);
  useEffect(() => {
    if (!visible || !running) return;
    setNow(Date.now());
    return subscribeToToolRowClock(setNow);
  }, [visible, running]);
  // Background origins only acknowledge startup; the report belongs to the return.
  const inspectReturned =
    presentation.hasCompletion || Boolean(tool?.background && tool.started && settled);
  const elapsedMs = tool ? toolElapsedMilliseconds(tool, now, presentation.hasCompletion) : null;
  if (!tool || !elapsed) return null;

  const model = modelDisplayName(child?.modelId ?? currentDetails?.modelId, modelNames ?? null);
  const cost = child ? { usd: child.costUsd, partial: child.costPartial } : null;
  const costLabel = cost && (cost.usd !== null || cost.partial) ? subagentCostLabel(cost) : "—";
  const childId = child?.sessionId;
  const titleText = <span class="subagent-title-text">{title}</span>;

  return (
    <div ref={node} class="subagent-row" data-tool-call-id={tool.callId}>
      <div class="subagent-surface" data-subagent-state={state}>
        <div class="subagent-line">
          <div class="subagent-inspection-anchor">
            <ToolInspectionButton
              tool={tool}
              className="subagent-call-icon"
              inspectLabel="subagent call"
              label={toolCallIcons.subagent.label}
              iconName={toolCallIcons.subagent.name}
              target={knownTitle || null}
              status={outcome}
              elapsedMs={elapsedMs}
              returned={inspectReturned}
              hasCompletion={presentation.hasCompletion}
              fallbackText={fallback?.text}
              fallbackMarkdown={fallback?.markdown}
            />
            {childId && navigate ? (
              <button
                type="button"
                class="subagent-title"
                title={title}
                onClick={() =>
                  navigate({ id: childId, parentId: sessionId, title: knownTitle || title })
                }
              >
                {titleText}
                <Icon name="chevron" />
              </button>
            ) : (
              <span class="subagent-title" title={title}>
                {titleText}
              </span>
            )}
          </div>
          {model !== null && (
            <span class="subagent-model" title={model}>
              {shortSubagentModel(model)}
            </span>
          )}
          {currentDetails && (
            <SubagentContext details={currentDetails} model={model} visible={visible} />
          )}
          {currentDetails ? (
            <SubagentCostControl cost={currentDetails.cost} visible={visible} />
          ) : (
            <span
              class={`subagent-cost${costLabel === "—" ? " subagent-cost-missing" : ""}`}
              title={
                cost?.partial
                  ? "Subagent cost incomplete"
                  : costLabel === "—"
                    ? "Cost not available"
                    : "Subagent cost"
              }
            >
              {costLabel}
            </span>
          )}
          <span class="subagent-elapsed">
            {tool.background && <BackgroundCallIcon className="tool-row-background" />}
            <span class="subagent-elapsed-value" title={elapsed.description}>
              {elapsed.text}
            </span>
          </span>
        </div>
        <div class="subagent-preview">
          {waiting ? (
            <RunActivityIndicator label={backgroundWaitLabel(currentDetails.backgroundTools)} />
          ) : !settled && (outcome === "running" || naming) ? (
            <SubagentActivity details={live ? currentDetails : null} fresh={fresh} />
          ) : outcome === "pending" ? (
            "Queued"
          ) : (
            toolStatusLabels[outcome]
          )}
        </div>
      </div>
    </div>
  );
}

function SubagentActivity({ details, fresh }: { details: SubagentCall | null; fresh: boolean }) {
  const activity = details?.activity;
  if (!activity) {
    if (!details?.live || !details.phaseLabel) return null;
    return fresh ? (
      <RunActivityIndicator label={details.phaseLabel} />
    ) : (
      `Last activity: ${details.phaseLabel}`
    );
  }
  if (activity.kind === "runningTool" || activity.kind === "lastTool")
    return (
      <ToolRowPreview
        name={activity.toolName ?? activity.text}
        label={activity.toolLabel ?? null}
        running={fresh && details.live && activity.kind === "runningTool"}
      />
    );
  return activity.markdown ? (
    <InlineMarkdownPreview markdown={activity.markdown} limit={240} />
  ) : (
    activity.text.replace(/\s+/gu, " ").trim()
  );
}

function SubagentContext({
  details,
  model,
  visible,
}: {
  details: SubagentCall;
  model: string | null;
  visible: boolean;
}) {
  const usage = details.contextUsage;
  const capacity = details.contextWindow;
  if (usage == null && capacity == null) return null;
  const { value, source, level, label } = contextMeter(usage, capacity);
  return (
    <span class="subagent-context" data-context-level={level}>
      <HoverPopover
        label={label}
        surfaceLabel="Subagent context window"
        class="subagent-metric-control"
        surfaceClass="detail-card detail-card-text subagent-cost-popover"
        enabled={visible}
        content={
          <>
            <h2 class="detail-card-title">Context window</h2>
            <dl class="detail-card-fields">
              {model && (
                <div class="detail-card-field">
                  <dt>Model</dt>
                  <dd>{model}</dd>
                </div>
              )}
              <div class="detail-card-field">
                <dt>Tokens</dt>
                <dd>{value}</dd>
              </div>
              {usage && (
                <div class="detail-card-field">
                  <dt>Usage</dt>
                  <dd>{source}</dd>
                </div>
              )}
            </dl>
          </>
        }
      >
        <span class="subagent-context-amount">{value}</span>
      </HoverPopover>
    </span>
  );
}
