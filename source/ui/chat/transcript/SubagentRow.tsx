import { useContext, useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { HoverPopover } from "../../controls/HoverPopover.tsx";
import { Icon } from "../../controls/Icon.tsx";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { SubagentCall } from "../../sessions/SubagentCall.ts";
import type { TranscriptRow } from "../../sessions/transcript/TranscriptProtocol.ts";
import { toolCallIcons } from "../ToolCallIcons.ts";
import { formatTokenCount } from "../TokenCountFormatting.ts";
import { modelDisplayName } from "../prepass/PrepassPresentation.ts";
import {
  shortSubagentModel,
  subagentCostLabel,
  subagentElapsed,
} from "../subagents/SubagentMetrics.ts";
import { SubagentNavigationContext } from "../subagents/SubagentNavigation.ts";
import { useViewport, type ViewportActivity } from "./ViewportActivity.ts";
import { SubagentCostControl } from "./tool-calls/SubagentCostControl.tsx";
import type { SubagentRowPresentation } from "./tool-calls/SubagentPresentation.ts";
import { SubagentReport } from "./tool-calls/SubagentReport.tsx";
import { InlineMarkdownPreview } from "./tool-calls/InlineMarkdownPreview.tsx";
import { subscribeToToolRowClock } from "./tool-calls/ToolRowClock.ts";
import {
  toolCallDisplay,
  toolElapsedMilliseconds,
  toolRowStatus,
  type ToolRowStatus,
} from "./tool-calls/ToolRowPresentation.ts";
import { useToolRowInteractions } from "./tool-calls/ToolRowInteractions.tsx";
import { useSubagentCall } from "./tool-calls/useSubagentCall.ts";
import "./tool-calls/subagent-row.css";

const statusText: Record<ToolRowStatus, string> = {
  pending: "Queued",
  running: "",
  completed: "Completed",
  failed: "Failed",
  cancelled: "Cancelled",
  interrupted: "Interrupted",
  unknown: "Outcome unavailable",
  "not-run": "Not run",
};

type SubagentState = ToolRowStatus | "naming" | "waiting";

function useSubagentMotion(state: SubagentState, title: string, settled: boolean) {
  const previous = useRef({ state, title, settled });
  const [motion, setMotion] = useState({ reveal: false, flash: false });
  useLayoutEffect(() => {
    const old = previous.current;
    previous.current = { state, title, settled };
    if (prefersReducedMotion()) return;
    const reveal = old.state === "naming" && title !== old.title;
    const flash = !old.settled && settled;
    if (!reveal && !flash) return;
    setMotion({ reveal, flash });
  }, [state, title, settled]);
  useEffect(() => {
    if (!motion.reveal && !motion.flash) return;
    const timer = window.setTimeout(() => setMotion({ reveal: false, flash: false }), 420);
    return () => window.clearTimeout(timer);
  }, [motion]);
  return motion;
}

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
  const inspectButton = useRef<HTMLButtonElement>(null);
  const interactions = useToolRowInteractions();
  const [visible, setVisible] = useState(false);
  const [now, setNow] = useState(Date.now);
  const root = useViewport(viewport);
  const details = useSubagentCall(
    client,
    sessionId,
    row.entry.entry.historyRevision,
    tool,
    visible,
  );
  const polledDetails = details && (!child || details.id === child.sessionId) ? details : null;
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
  const outcome = tool ? toolRowStatus(tool, presentation.kind === "completion") : "unknown";
  // For a started background tool, the origin's output is only a start acknowledgement.
  // The child report, including failures, is published separately from the tool outcome.
  const returned = presentation.kind === "completion" || Boolean(tool?.background && tool.started);
  const settled = presentation.hasCompletion || tool?.isClosed === true;
  const showReport =
    settled &&
    (presentation.hasCompletion ||
      (outcome !== "not-run" && (tool?.outcome != null || (tool?.started && !returned))));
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
    !settled && currentDetails?.live === true && currentDetails.waitingForBackgroundTools === true;
  const state = naming ? "naming" : waiting ? "waiting" : outcome;
  const title = naming
    ? "Starting subagent…"
    : knownTitle || (presentation.kind === "completion" ? "Subagent result" : "Subagent call");
  const motion = useSubagentMotion(state, title, settled);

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
  const inspectReturned =
    presentation.kind === "completion" || Boolean(tool?.background && tool.started && settled);
  const elapsedMs = tool
    ? toolElapsedMilliseconds(tool, now, presentation.kind === "completion")
    : null;
  const registerInspection = interactions.registerInspection;
  useLayoutEffect(() => {
    if (!inspectButton.current || !tool) return;
    return registerInspection(inspectButton.current, {
      focusAnchor: inspectButton.current,
      requestId: tool.requestId,
      callId: tool.callId,
      returned: inspectReturned,
      label: "Subagent",
      iconName: toolCallIcons.subagent.name,
      toolName: tool.name,
      target: knownTitle || null,
      status: outcome,
      elapsedMs,
      payloadFinished: Boolean(settled && (tool.outcome !== null || presentation.hasCompletion)),
      resultStamp: JSON.stringify([
        tool.isClosed,
        tool.outcome,
        tool.endedAt,
        presentation.hasCompletion,
      ]),
    });
  }, [
    registerInspection,
    tool,
    inspectReturned,
    knownTitle,
    outcome,
    elapsedMs,
    settled,
    presentation.hasCompletion,
  ]);
  if (!tool || !elapsed) return null;

  const model = modelDisplayName(child?.modelId ?? currentDetails?.modelId, modelNames ?? null);
  const cost = child ? { usd: child.costUsd, partial: child.costPartial } : null;
  const costLabel = cost && (cost.usd !== null || cost.partial) ? subagentCostLabel(cost) : "—";
  const childId = currentDetails?.id ?? child?.sessionId;
  const titleText = (
    <span class="subagent-title-text" data-streaming-field="title">
      {title}
    </span>
  );
  const open = interactions.openAnchor === inspectButton.current;

  return (
    <div ref={node} class="subagent-row" data-subagent-row="" data-tool-call-id={tool.callId}>
      <div
        class="subagent-surface"
        data-subagent-state={state}
        data-title-arrived={motion.reveal || undefined}
        data-subagent-flash={motion.flash || undefined}
      >
        <div class="subagent-line">
          <div class="subagent-inspection-anchor">
            <button
              type="button"
              ref={inspectButton}
              class="subagent-call-icon"
              data-tool-icon={toolCallIcons.subagent.name}
              aria-label="Inspect subagent call"
              aria-haspopup="dialog"
              aria-expanded={open}
              onPointerEnter={(event) => {
                if (event.pointerType !== "touch")
                  interactions.openInspection(event.currentTarget, "hover", {
                    x: event.clientX,
                    y: event.clientY,
                  });
              }}
              onPointerLeave={(event) => {
                if (event.pointerType !== "touch") interactions.leaveSource(event.currentTarget);
              }}
              onClick={() => {
                if (inspectButton.current)
                  interactions.openInspection(inspectButton.current, "click");
              }}
            >
              <Icon name={toolCallIcons.subagent.name} />
            </button>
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
            {tool.background && (
              <span
                class="tool-row-background"
                role="img"
                aria-label="Background call"
                title="Background call"
              >
                <Icon name="background" />
              </span>
            )}
            <span class="subagent-elapsed-value" title={elapsed.description}>
              {elapsed.text}
            </span>
          </span>
        </div>
        {showReport ? (
          <SubagentReport
            client={client}
            sessionId={sessionId}
            historyRevision={row.entry.entry.historyRevision}
            tool={tool}
            returned={returned}
            visible={visible}
            hasCompletion={presentation.hasCompletion}
            fallbackText={currentDetails?.activity?.text}
            fallbackMarkdown={currentDetails?.activity?.markdown}
          />
        ) : (
          <div class="subagent-preview">
            {waiting ? (
              backgroundWaitText(currentDetails?.backgroundTools)
            ) : !settled && (outcome === "running" || naming) ? (
              <SubagentActivity activity={currentDetails?.activity} />
            ) : (
              statusText[outcome]
            )}
          </div>
        )}
      </div>
    </div>
  );
}

function backgroundWaitText(tools: SubagentCall["backgroundTools"]) {
  return tools?.names.length
    ? `Waiting on ${tools.names.join(", ")}${tools.additionalCount ? "…" : ""}`
    : "Waiting on background tools";
}

function SubagentActivity({ activity }: { activity: SubagentCall["activity"] }) {
  if (!activity) return null;
  if (activity.kind !== "runningTool" && activity.kind !== "lastTool")
    return activity.markdown ? (
      <InlineMarkdownPreview markdown={activity.markdown} limit={240} />
    ) : (
      activity.text.replace(/\s+/gu, " ").trim()
    );

  const display = toolCallDisplay(activity.toolName ?? activity.text, activity.toolLabel ?? null);
  return (
    <span class={`subagent-activity-tool${display.mono ? " tool-row-mono" : ""}`}>
      <span class="subagent-activity-prefix">
        {activity.kind === "runningTool" ? "Running tool: " : "Last tool: "}
      </span>
      <Icon name={display.iconName} />
      <span class="subagent-activity-title">{display.title || display.iconLabel}</span>
      {display.detail && <span class="subagent-activity-detail">{display.detail}</span>}
    </span>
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
  const estimated = usage?.source === "estimated";
  const source = estimated
    ? "Estimated"
    : usage?.source === "lastMeasured"
      ? "Last measured"
      : "Measured";
  const value = `${estimated ? "~" : ""}${formatTokenCount(usage?.usedTokens)}/${formatTokenCount(capacity)}`;
  return (
    <span
      class="subagent-context"
      data-high-context={
        (usage != null &&
          capacity != null &&
          capacity > 0 &&
          usage.usedTokens / capacity >= 0.75) ||
        undefined
      }
    >
      <HoverPopover
        label={`Context window: ${value}${estimated ? ", estimated" : ""}`}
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
