import { useContext, useEffect, useRef, useState } from "preact/hooks";
import { HoverPopover } from "../../controls/HoverPopover.tsx";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import { SubagentReport } from "../transcript/tool-calls/SubagentReport.tsx";
import { subscribeToToolRowClock } from "../transcript/tool-calls/ToolRowClock.ts";
import { Icon } from "../../controls/Icon.tsx";
import type { ProjectedTranscriptRow } from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { modelDisplayName } from "../prepass/PrepassPresentation.ts";
import {
  shortSubagentModel,
  subagentCostLabel,
  subagentElapsed,
} from "../subagents/SubagentMetrics.ts";
import { SubagentNavigationContext } from "../subagents/SubagentNavigation.ts";
import type { SubagentRowPresentation } from "../transcript/tool-calls/SubagentPresentation.ts";
import {
  useProjectedViewport,
  type ProjectedViewportActivity,
} from "./ProjectedViewportActivity.ts";
import "../transcript/tool-calls/subagent-row.css";

export function ProjectedSubagentRow({
  row,
  sessionId,
  presentation,
  modelNames,
  client,
  viewport,
}: {
  row: ProjectedTranscriptRow;
  sessionId: string;
  presentation: Exclude<SubagentRowPresentation, { kind: "hidden" }>;
  modelNames?: ReadonlyMap<string, string> | undefined;
  client: SessionClient;
  viewport: ProjectedViewportActivity;
}) {
  const navigate = useContext(SubagentNavigationContext);
  const { child } = row;
  const tool = row.entry.tool;
  const node = useRef<HTMLDivElement>(null);
  const [visible, setVisible] = useState(false);
  const [now, setNow] = useState(Date.now);
  const running = tool ? subagentElapsed(null, tool, now).running : false;
  const showReport = Boolean(
    tool &&
    (tool.isClosed || presentation.hasCompletion) &&
    (!child ||
      !navigate ||
      tool.interrupted ||
      (tool.outcome !== null && tool.outcome !== "completed")),
  );
  const root = useProjectedViewport(viewport, running || showReport);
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
  if (!tool) return null;

  const title =
    child?.title?.trim() ||
    (child
      ? `Subagent ${child.sessionId}`
      : presentation.kind === "completion"
        ? "Subagent result"
        : "Subagent call");
  const model = modelDisplayName(child?.modelId, modelNames ?? null);
  const elapsed = subagentElapsed(null, tool, now);
  const cost = child ? { usd: child.costUsd, partial: child.costPartial } : null;
  const costLabel = cost && (cost.usd !== null || cost.partial) ? subagentCostLabel(cost) : "—";

  return (
    <div ref={node} class="subagent-row" data-subagent-row="" data-tool-call-id={tool.callId}>
      {presentation.heading !== null && <h3 class="subagent-heading">{presentation.heading}</h3>}
      <div class="subagent-line">
        {child && navigate ? (
          <button
            type="button"
            class="subagent-title"
            title={title}
            onClick={() => navigate({ id: child.sessionId, parentId: sessionId, title })}
          >
            <span>{title}</span>
            <Icon name="chevron" />
          </button>
        ) : (
          <span class="subagent-title" title={title}>
            <span>{title}</span>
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
            <span class="subagent-elapsed-value">{elapsed.text}</span>
          )}
        </span>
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
      </div>
    </div>
  );
}
