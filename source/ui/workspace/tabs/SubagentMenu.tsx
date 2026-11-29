import type { RefObject } from "preact";
import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import type { SubagentLink } from "../../chat/subagents/SubagentNavigation.ts";
import { modelDisplayName, uniqueModelNames } from "../../chat/prepass/PrepassPresentation.ts";
import { subagentCostLabel, subagentDuration } from "../../chat/subagents/SubagentMetrics.ts";
import type { ModelOption } from "../../providers/models/ModelOptions.ts";
import type { LiveSubagent } from "../../sessions/SubagentCall.ts";
import { Popover } from "../../controls/Popover.tsx";
import { subagentPaths } from "./SubagentPaths.ts";
import "./subagent-menu.css";

interface MenuTarget {
  rootId: string;
  anchor: RefObject<HTMLButtonElement>;
  explicit: boolean;
}

export function useSubagentMenu() {
  const [target, setTarget] = useState<MenuTarget | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const stay = useCallback(() => clearTimeout(timer.current), []);
  const close = useCallback(() => {
    stay();
    setTarget(null);
  }, [stay]);

  useEffect(() => {
    const visibilityChanged = () => {
      if (document.hidden) close();
    };
    document.addEventListener("visibilitychange", visibilityChanged);
    return () => {
      document.removeEventListener("visibilitychange", visibilityChanged);
      stay();
    };
  }, [close, stay]);

  return {
    target,
    stay,
    close,
    hover(rootId: string, anchor: HTMLButtonElement, event: PointerEvent) {
      if (target?.explicit || event.pointerType === "touch" || event.buttons || document.hidden)
        return;
      stay();
      if (target?.rootId === rootId) return;
      timer.current = setTimeout(
        () => setTarget({ rootId, anchor: { current: anchor }, explicit: false }),
        150,
      );
    },
    open(rootId: string, anchor: HTMLButtonElement) {
      stay();
      setTarget({
        rootId,
        anchor: target?.rootId === rootId ? target.anchor : { current: anchor },
        explicit: true,
      });
    },
    leave() {
      if (target?.explicit) return;
      stay();
      if (target) timer.current = setTimeout(close, 250);
    },
  };
}

export function SubagentMenu({
  target: { rootId, anchor, explicit },
  title,
  modelOptions,
  load,
  onOpen,
  onStay,
  onLeave,
  onClose,
}: {
  target: MenuTarget;
  title: string;
  modelOptions: readonly Pick<ModelOption, "modelId" | "modelLabel">[] | undefined;
  load: (rootId: string, signal: AbortSignal) => Promise<readonly LiveSubagent[]>;
  onOpen: (rootId: string, path: readonly SubagentLink[]) => void;
  onStay: () => void;
  onLeave: () => void;
  onClose: () => void;
}) {
  const [paths, setPaths] = useState<LiveSubagent[][]>([]);
  const modelNames = useMemo(() => uniqueModelNames(modelOptions ?? []), [modelOptions]);
  const [state, setState] = useState<"loading" | "loaded" | "failed">("loading");

  useEffect(() => {
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    let poll = explicit;
    const refresh = async () => {
      try {
        const links = await load(rootId, controller.signal);
        if (controller.signal.aborted) return;
        const nextPaths = subagentPaths(rootId, links);
        setPaths(nextPaths);
        setState("loaded");
        poll = explicit || nextPaths.length > 0;
      } catch {
        if (controller.signal.aborted) return;
        setState("failed");
      }
      if (poll) timer = setTimeout(() => void refresh(), 2000);
    };
    void refresh();
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [rootId, load, explicit]);

  if (!explicit && !paths.length) return null;
  return (
    <Popover
      anchor={anchor}
      class="tab-subagents-popover"
      label={`Agents in ${title}`}
      autoFocus={explicit}
      onClose={onClose}
    >
      <div onPointerEnter={onStay} onPointerLeave={onLeave}>
        {paths.length > 0 && (
          <div class="tab-subagent-head" aria-hidden="true">
            <span>Live agents</span>
            <span>Elapsed</span>
            <span>Own cost</span>
          </div>
        )}
        {paths.map((path) => {
          const agent = path[path.length - 1]!;
          return (
            <SubagentMenuEntry
              key={agent.id}
              agent={agent}
              model={modelDisplayName(agent.modelId, modelNames)}
              depth={path.length - 1}
              onOpen={() => {
                onClose();
                onOpen(rootId, path);
              }}
            />
          );
        })}
        {state === "failed" && paths.length > 0 && (
          <div class="tab-subagent-notice" role="status">
            Updates paused · showing last known values
          </div>
        )}
        {paths.length === 0 && (
          <div class="tab-subagent-empty">
            {state === "loading"
              ? "Loading…"
              : state === "failed"
                ? "Agents unavailable"
                : "No agents"}
          </div>
        )}
      </div>
    </Popover>
  );
}

function SubagentMenuEntry({
  agent,
  model,
  depth,
  onOpen,
}: {
  agent: LiveSubagent;
  model: string | null;
  depth: number;
  onOpen: () => void;
}) {
  const { elapsedMilliseconds, durationIncomplete, ownCost } = agent;
  const elapsed = elapsedMilliseconds === null ? null : subagentDuration(elapsedMilliseconds);
  const timeLabel =
    elapsed === null ? "unavailable" : durationIncomplete ? `at least ${elapsed}` : elapsed;
  const cost = subagentCostLabel(ownCost);
  const costLabel =
    ownCost.usd === null ? "unavailable" : ownCost.partial ? `${cost}, partial` : cost;
  return (
    <button
      type="button"
      class="tab-subagent-entry"
      onClick={onOpen}
      aria-label={`${agent.title}, Model: ${model ?? "unavailable"}, Elapsed: ${timeLabel}, Own cost: ${costLabel}`}
    >
      <span class="tab-subagent-name" style={{ paddingInlineStart: `min(${depth * 12}px, 25%)` }}>
        {depth > 0 && <span class="tab-subagent-elbow" aria-hidden="true" />}
        <span>
          <span class="tab-subagent-title">{agent.title}</span>
          <span class="tab-subagent-model">{model ?? "Model unavailable"}</span>
        </span>
      </span>
      <span class="tab-subagent-metric" title={`Elapsed: ${timeLabel}`}>
        {elapsed !== null && durationIncomplete ? `≥${elapsed}` : (elapsed ?? "—")}
      </span>
      <span class="tab-subagent-metric" title={`Own cost: ${costLabel}`}>
        {cost}
      </span>
    </button>
  );
}
