import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { UsageControl } from "../../usage/UsageControl.tsx";
import type { SessionContextUsage, SessionWorkingTime } from "../../sessions/SessionSnapshot.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { SessionMetricsValue } from "../../sessions/SessionMetrics.ts";
import { contextMeter } from "../TokenCountFormatting.ts";
import type { PromptCacheState } from "./prompt-cache/usePromptCache.ts";
import { SessionContextControl, type ContextCompaction } from "./SessionContextControl.tsx";
import { PromptCacheWarning } from "./prompt-cache/PromptCacheWarning.tsx";
import { WorkingTimeControl } from "./working-time/WorkingTimeControl.tsx";

interface SessionIndicatorsProps {
  focusFallback?: () => void;
  contextUsage: SessionContextUsage | null;
  contextWindow: number | null;
  workingTime: SessionWorkingTime | null;
  agentTimeClient?: SessionClient;
  active: boolean;
  fenced: boolean;
  sessionId: string;
  usageActive: boolean;
  usageBusy: boolean;
  usageRefresh: number | string;
  pushedUsage?: SessionMetricsValue | null | undefined;
  promptCache: PromptCacheState;
  compaction?: ContextCompaction;
}

function useIndicatorLayout(focusFallback?: () => void) {
  const row = useRef<HTMLDivElement>(null);
  const cost = useRef<HTMLDivElement>(null);
  const context = useRef<HTMLDivElement>(null);
  const time = useRef<HTMLDivElement>(null);
  const [visible, setVisible] = useState({ cost: true, context: true, time: true });

  useLayoutEffect(() => {
    const group = row.current!;
    const observer = new ResizeObserver(() => {
      if (!group.getClientRects().length) return;
      let remaining = group.getBoundingClientRect().width;
      let lostFocus = false;
      function fits(item: HTMLDivElement) {
        const width = item.getBoundingClientRect().width;
        if (width > remaining) {
          lostFocus ||= item.contains(document.activeElement);
          return false;
        }
        remaining -= width;
        return true;
      }

      // Allocate space in priority order without changing the desktop reading order.
      const next = {
        cost: fits(cost.current!),
        context: fits(context.current!),
        time: fits(time.current!),
      };
      if (lostFocus) focusFallback?.();
      setVisible((previous) =>
        previous.cost === next.cost &&
        previous.context === next.context &&
        previous.time === next.time
          ? previous
          : next,
      );
    });
    for (const item of [group, cost.current!, context.current!, time.current!])
      observer.observe(item);
    return () => observer.disconnect();
  }, [focusFallback]);

  return { row, cost, context, time, visible };
}

export function SessionIndicators({
  focusFallback,
  contextUsage,
  contextWindow,
  workingTime,
  agentTimeClient,
  active,
  fenced,
  sessionId,
  usageActive,
  usageBusy,
  usageRefresh,
  pushedUsage,
  promptCache,
  compaction,
}: SessionIndicatorsProps) {
  const layout = useIndicatorLayout(focusFallback);
  const [query] = useState(() => window.matchMedia("(hover: none)"));
  const [touch, setTouch] = useState(query.matches);
  useLayoutEffect(() => {
    const update = () => setTouch(query.matches);
    query.addEventListener("change", update);
    return () => query.removeEventListener("change", update);
  }, [query]);

  const warning =
    usageActive && !promptCache.failed && !promptCache.refreshing
      ? promptCache.summary?.warning
      : null;

  return (
    <div class="session-indicators" ref={layout.row}>
      <div ref={layout.time} inert={!layout.visible.time}>
        {!touch && (
          <WorkingTimeControl
            time={workingTime}
            active={active}
            fenced={fenced}
            visible={usageActive && layout.visible.time}
            agentTimeClient={agentTimeClient}
            sessionId={sessionId}
            busy={usageBusy}
          />
        )}
      </div>
      <div ref={layout.cost} inert={!layout.visible.cost}>
        <UsageControl
          label="Session"
          sessionId={sessionId}
          active={usageActive && layout.visible.cost}
          busy={usageBusy}
          refreshKey={usageRefresh}
          pushed={pushedUsage}
          class="session-usage-control"
        />
      </div>
      <div ref={layout.context} inert={!layout.visible.context}>
        <SessionContextControl
          key={sessionId}
          context={contextMeter(contextUsage, contextWindow)}
          touch={touch}
          visible={layout.visible.context && usageActive}
          promptCache={promptCache}
          compaction={compaction}
        />
        {warning && (
          <PromptCacheWarning
            key={`${sessionId}:${layout.visible.context}`}
            warning={warning}
            cache={promptCache}
          />
        )}
      </div>
    </div>
  );
}
