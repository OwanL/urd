import { useContext, useEffect, useRef, useState } from "preact/hooks";
import { HoverPopover } from "../../controls/HoverPopover.tsx";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import { SubagentCostControl } from "./tool-calls/SubagentCostControl.tsx";
import { useSubagentCall } from "./tool-calls/useSubagentCall.ts";
import { SubagentReport } from "./tool-calls/SubagentReport.tsx";
import { subscribeToToolRowClock } from "./tool-calls/ToolRowClock.ts";
import { Icon } from "../../controls/Icon.tsx";
import { toolCallIcons } from "../ToolCallIcons.ts";
import type { TranscriptRow } from "../../sessions/transcript/TranscriptProtocol.ts";
import { modelDisplayName } from "../prepass/PrepassPresentation.ts";
import {
  shortSubagentModel,
  subagentCostLabel,
  subagentElapsed,
} from "../subagents/SubagentMetrics.ts";
import { SubagentNavigationContext } from "../subagents/SubagentNavigation.ts";
import type { SubagentRowPresentation } from "./tool-calls/SubagentPresentation.ts";
import { useViewport, type ViewportActivity } from "./ViewportActivity.ts";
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
  const details = useSubagentCall(
    client,
    sessionId,
    row.entry.entry.historyRevision,
    tool,
    visible,
  );
  const elapsed = tool ? subagentElapsed(details, tool, now) : null;
  const running = elapsed?.running ?? false;
  const showReport = Boolean(
    tool &&
    (tool.isClosed || presentation.hasCompletion) &&
    (!(child || details) ||
      !navigate ||
      tool.interrupted ||
      (tool.outcome !== null && tool.outcome !== "completed")),
  );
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
  if (!tool || !elapsed) return null;

  const title =
    details?.title?.trim() ||
    child?.title?.trim() ||
    (child
      ? `Subagent ${child.sessionId}`
      : presentation.kind === "completion"
        ? "Subagent result"
        : "Subagent call");
  const model = modelDisplayName(details?.modelId ?? child?.modelId, modelNames ?? null);
  const cost = child ? { usd: child.costUsd, partial: child.costPartial } : null;
  const costLabel = cost && (cost.usd !== null || cost.partial) ? subagentCostLabel(cost) : "—";
  const titleContent = (
    <>
      <span class="subagent-call-icon" data-tool-icon={toolCallIcons.subagent.name}>
        <Icon name={toolCallIcons.subagent.name} />
      </span>
      <span data-streaming-field="title">{title}</span>
    </>
  );

  return (
    <div ref={node} class="subagent-row" data-subagent-row="" data-tool-call-id={tool.callId}>
      {presentation.heading !== null && <h3 class="subagent-heading">{presentation.heading}</h3>}
      <div class="subagent-line">
        {(child || details) && navigate ? (
          <button
            type="button"
            class="subagent-title"
            title={title}
            onClick={() =>
              navigate({ id: details?.id ?? child!.sessionId, parentId: sessionId, title })
            }
          >
            {titleContent}
            <Icon name="chevron" />
          </button>
        ) : (
          <span class="subagent-title" title={title}>
            {titleContent}
          </span>
        )}
        <span class="subagent-model" title={model ?? "Model unavailable"}>
          <span class="subagent-model-full">{model ?? "—"}</span>
          <span class="subagent-model-short">
            {model === null ? "—" : shortSubagentModel(model)}
          </span>
        </span>
        <span class="subagent-elapsed" title={elapsed.description}>
          {showReport ? (
            <HoverPopover
              label={`${elapsed.description}. Open subagent report`}
              surfaceLabel="Subagent report"
              class="subagent-metric-control"
              surfaceClass="subagent-report-popover"
              enabled={visible}
              content={
                <SubagentReport
                  client={client}
                  sessionId={sessionId}
                  historyRevision={row.entry.entry.historyRevision}
                  tool={tool}
                  returned={presentation.kind === "completion" || (tool.background && tool.started)}
                  visible={visible}
                  hasCompletion={presentation.hasCompletion}
                />
              }
            >
              <Icon name="return" />
              <span class="subagent-elapsed-value">{elapsed.text}</span>
            </HoverPopover>
          ) : (
            <span title={elapsed.description}>
              {elapsed.running && <span class="subagent-running" aria-hidden="true" />}
              <span class="subagent-elapsed-value">{elapsed.text}</span>
            </span>
          )}
        </span>
        {details ? (
          <SubagentCostControl cost={details.cost} visible={visible} />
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
      </div>
    </div>
  );
}
