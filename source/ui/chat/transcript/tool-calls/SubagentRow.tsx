import { useContext, useEffect, useRef, useState } from "preact/hooks";
import { HoverPopover } from "../../../controls/HoverPopover.tsx";
import { Icon } from "../../../controls/Icon.tsx";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { TranscriptToolFacts } from "../../../sessions/transcript/Messages.ts";
import { modelDisplayName } from "../../prepass/PrepassPresentation.ts";
import { SubagentNavigationContext } from "../../subagents/SubagentNavigation.ts";
import { SubagentCostControl } from "./SubagentCostControl.tsx";
import { shortSubagentModel, subagentElapsed } from "../../subagents/SubagentMetrics.ts";
import type { SubagentRowPresentation } from "./SubagentPresentation.ts";
import { SubagentReport } from "./SubagentReport.tsx";
import { subscribeToToolRowClock } from "./ToolRowClock.ts";
import { useSubagentCall } from "./useSubagentCall.ts";
import "./subagent-row.css";

export function SubagentRow({
  client,
  sessionId,
  historyRevision,
  tool,
  presentation,
  root,
  paused,
  modelNames,
}: {
  client: SessionClient;
  sessionId: string;
  historyRevision: number;
  tool: TranscriptToolFacts;
  presentation: Exclude<SubagentRowPresentation, { kind: "hidden" }>;
  root: HTMLElement | null;
  paused: boolean;
  modelNames?: ReadonlyMap<string, string>;
}) {
  const row = useRef<HTMLDivElement>(null);
  const [intersecting, setIntersecting] = useState(false);
  const navigate = useContext(SubagentNavigationContext);
  const visible = root !== null && intersecting && !paused;
  const child = useSubagentCall(client, sessionId, historyRevision, tool, visible);
  const orphan = presentation.kind === "completion";
  const title = child?.title.trim() || (orphan ? "Subagent result" : "Subagent call");
  const model = modelDisplayName(child?.modelId, modelNames ?? null);
  const [now, setNow] = useState(Date.now);
  const elapsed = subagentElapsed(child, tool, now);
  const showReport =
    (tool.isClosed || presentation.hasCompletion) &&
    (!child ||
      !navigate ||
      tool.interrupted ||
      (tool.outcome !== null && tool.outcome !== "completed"));

  useEffect(() => {
    if (!visible || !elapsed.running) return;
    setNow(Date.now());
    return subscribeToToolRowClock(setNow);
  }, [visible, elapsed.running]);

  useEffect(() => {
    const node = row.current;
    if (!node || !root) return;
    let observing = true;
    const observer = new IntersectionObserver(
      ([intersection]) => {
        if (observing) setIntersecting(intersection?.isIntersecting ?? false);
      },
      { root },
    );
    observer.observe(node);
    return () => {
      observing = false;
      observer.disconnect();
    };
  }, [root]);

  return (
    <div ref={row} class="subagent-row" data-subagent-row="" data-tool-call-id={tool.callId}>
      {presentation.heading !== null && <h3 class="subagent-heading">{presentation.heading}</h3>}
      <div class="subagent-line">
        {child && navigate ? (
          <button
            type="button"
            class="subagent-title"
            title={title}
            onClick={() => navigate(child)}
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
        <span class="subagent-elapsed">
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
                  historyRevision={historyRevision}
                  tool={tool}
                  returned={orphan || (tool.background && tool.started)}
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
        <SubagentCostControl cost={child?.cost} visible={visible} />
      </div>
    </div>
  );
}
