import { createContext, type ComponentChildren } from "preact";
import { useCallback, useContext, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { Popover } from "../../../controls/Popover.tsx";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import type { InspectionSource, InspectionTarget, Preview } from "./ToolRowInteractionTypes.ts";
import { ToolInspection } from "./ToolInspection.tsx";
import { useToolPreview } from "./useToolPreview.ts";
import { isToolAnchorVisible, useToolAnchorVisibility } from "./useToolAnchorVisibility.ts";
import "./tool-row-interactions.css";

interface ToolRowInteractionContext {
  readonly openInspection: (
    anchor: HTMLElement,
    activation: "hover" | "focus" | "touch" | "click",
    point?: { readonly x: number; readonly y: number },
  ) => void;
  readonly registerInspection: (anchor: HTMLElement, source: InspectionSource) => () => void;
  readonly leaveSource: (anchor: HTMLElement) => void;
  readonly blurSource: (anchor: HTMLElement, relatedTarget: EventTarget | null) => void;
  readonly openAnchor: HTMLElement | null;
}

const ToolRowInteractionContext = createContext<ToolRowInteractionContext | null>(null);

export function useToolRowInteractions(): ToolRowInteractionContext {
  const interactions = useContext(ToolRowInteractionContext);
  if (!interactions) throw new Error("Tool rows must be rendered inside a transcript.");
  return interactions;
}

function sameCall(source: InspectionSource, target: InspectionSource) {
  return source.requestId === target.requestId && source.callId === target.callId;
}

export function ToolRowInteractionsProvider({
  children,
  client,
  sessionId,
  historyRevision,
  root,
  enabled = true,
}: {
  children: ComponentChildren;
  client: SessionClient;
  sessionId: string;
  historyRevision: number | null;
  root: HTMLElement | null;
  enabled?: boolean;
}) {
  const [active, setActive] = useState<InspectionTarget | null>(null);
  const activeRef = useRef<InspectionTarget | null>(null);
  const scope = useRef({ historyRevision, enabled, root });
  scope.current = { historyRevision, enabled, root };
  const sources = useRef(new Map<HTMLElement, InspectionSource>());
  const inspectionSyncQueued = useRef(false);
  const [preview, setPreview] = useState<Preview | null>(null);
  const nextId = useRef(0);
  const closeTimer = useRef<number | undefined>(undefined);
  const popoverHoveredRef = useRef(false);
  const popoverFocusedRef = useRef(false);
  const pointer = useRef<{ x: number; y: number } | null>(null);
  const suppressHoverAt = useRef<{ x: number; y: number } | null>(null);
  const dismissedHover = useRef<HTMLElement | null>(null);
  const popoverAnchor = useRef<HTMLElement | null>(null);
  popoverAnchor.current = active?.anchor ?? null;
  const focusAnchor = useRef<HTMLElement | null>(null);
  focusAnchor.current = active?.focusAnchor ?? active?.anchor ?? null;

  useLayoutEffect(() => {
    if (!enabled) return;
    function trackPointer(event: PointerEvent) {
      if (event.pointerType === "touch") return;
      if (event.type === "pointerout") {
        if (!event.relatedTarget) {
          pointer.current = null;
          suppressHoverAt.current = null;
        }
      } else {
        if (
          suppressHoverAt.current &&
          (suppressHoverAt.current.x !== event.clientX ||
            suppressHoverAt.current.y !== event.clientY)
        )
          suppressHoverAt.current = null;
        if (pointer.current) {
          pointer.current.x = event.clientX;
          pointer.current.y = event.clientY;
        } else {
          pointer.current = { x: event.clientX, y: event.clientY };
        }
      }
    }
    document.addEventListener("pointermove", trackPointer, true);
    document.addEventListener("pointerout", trackPointer, true);
    return () => {
      pointer.current = null;
      suppressHoverAt.current = null;
      document.removeEventListener("pointermove", trackPointer, true);
      document.removeEventListener("pointerout", trackPointer, true);
    };
  }, [enabled]);

  const isHovered = useCallback((node: HTMLElement) => {
    if (node.matches(":hover")) return true;
    // Chromium can leave :hover unset after replacing a node under a stationary
    // pointer. Hit-test the last position instead of waiting for another move.
    const position = pointer.current;
    return position !== null && node.contains(document.elementFromPoint(position.x, position.y));
  }, []);

  const clearTimers = useCallback(() => {
    clearTimeout(closeTimer.current);
    closeTimer.current = undefined;
  }, []);

  const dismiss = useCallback(() => {
    clearTimers();
    if (activeRef.current && pointer.current) suppressHoverAt.current = { ...pointer.current };
    popoverHoveredRef.current = false;
    popoverFocusedRef.current = false;
    activeRef.current = null;
    setActive(null);
    setPreview(null);
  }, [clearTimers]);

  const syncInspection = useCallback(() => {
    if (inspectionSyncQueued.current) return;
    inspectionSyncQueued.current = true;
    // During a surface commit, cleanup and registration can run in either order,
    // and the staged row does not become eligible until its surface is revealed.
    queueMicrotask(() => {
      inspectionSyncQueued.current = false;
      const current = activeRef.current;
      const view = scope.current;
      if (!current) return;
      if (!view.enabled || view.historyRevision !== current.historyRevision) {
        dismiss();
        return;
      }
      let anchor = current.anchor;
      let source = sources.current.get(anchor);
      if (!source || !sameCall(source, current) || !isToolAnchorVisible(anchor, view.root)) {
        const replacement = [...sources.current].find(
          ([node, call]) =>
            sameCall(call, current) &&
            isToolAnchorVisible(node, view.root) &&
            (isHovered(node) ||
              popoverHoveredRef.current ||
              popoverFocusedRef.current ||
              node === document.activeElement ||
              current.touchOpen),
        );
        if (!replacement) {
          dismiss();
          return;
        }
        [anchor, source] = replacement;
      }
      const updated = { ...current, ...source, anchor };
      activeRef.current = updated;
      setActive(updated);
    });
  }, [dismiss, isHovered]);

  const registerInspection = useCallback(
    (anchor: HTMLElement, source: InspectionSource) => {
      sources.current.set(anchor, source);
      const current = activeRef.current;
      const view = scope.current;
      if (
        current &&
        current.focusOpen &&
        sameCall(source, current) &&
        document.activeElement === anchor &&
        (!current.anchor.isConnected ||
          !sources.current.has(current.anchor) ||
          !isToolAnchorVisible(current.anchor, view.root)) &&
        isToolAnchorVisible(anchor, view.root)
      ) {
        const rebound = { ...current, ...source, anchor, focusAnchor: anchor };
        activeRef.current = rebound;
        setActive(rebound);
      }
      function changed() {
        const current = activeRef.current;
        if (current && sameCall(source, current)) syncInspection();
      }
      changed();
      return () => {
        sources.current.delete(anchor);
        if (dismissedHover.current === anchor) dismissedHover.current = null;
        changed();
      };
    },
    [syncInspection],
  );

  const openInspection = useCallback(
    (
      anchor: HTMLElement,
      activation: "hover" | "focus" | "touch" | "click",
      point?: { readonly x: number; readonly y: number },
    ) => {
      const view = scope.current;
      const source = sources.current.get(anchor);
      if (
        !view.enabled ||
        view.historyRevision === null ||
        !source ||
        !isToolAnchorVisible(anchor, view.root)
      )
        return;
      const current = activeRef.current;
      if (activation === "hover") {
        if (
          suppressHoverAt.current &&
          point &&
          (suppressHoverAt.current.x !== point.x || suppressHoverAt.current.y !== point.y)
        )
          suppressHoverAt.current = null;
        if (
          dismissedHover.current === anchor ||
          suppressHoverAt.current !== null ||
          current?.touchOpen ||
          popoverHoveredRef.current ||
          popoverFocusedRef.current
        )
          return;
      }
      clearTimers();
      const focusOpen = activation === "focus";
      const touchOpen = activation === "touch" || activation === "click";
      if (current?.anchor === anchor) {
        if (activation === "click" && current.touchOpen) dismiss();
        else if (touchOpen || (focusOpen && !current.focusOpen)) {
          const updated = { ...current, touchOpen: touchOpen || current.touchOpen, focusOpen };
          activeRef.current = updated;
          setActive(updated);
        }
        return;
      }
      const next: InspectionTarget = {
        ...source,
        id: ++nextId.current,
        anchor,
        historyRevision: view.historyRevision,
        touchOpen,
        focusOpen,
      };
      popoverHoveredRef.current = false;
      popoverFocusedRef.current = false;
      activeRef.current = next;
      setActive(next);
      setPreview(null);
    },
    [clearTimers, dismiss],
  );

  const scheduleClose = useCallback(() => {
    clearTimeout(closeTimer.current);
    const id = activeRef.current?.id;
    if (id === undefined) return;
    closeTimer.current = window.setTimeout(() => {
      closeTimer.current = undefined;
      const current = activeRef.current;
      if (
        current?.id === id &&
        !isHovered(current.anchor) &&
        !(current.focusOpen && current.anchor.matches(":focus-visible")) &&
        !popoverHoveredRef.current &&
        !popoverFocusedRef.current &&
        !current.touchOpen
      )
        dismiss();
    }, 220);
  }, [dismiss, isHovered]);

  const leaveSource = useCallback(
    (anchor: HTMLElement) => {
      if (dismissedHover.current === anchor) dismissedHover.current = null;
      scheduleClose();
    },
    [scheduleClose],
  );

  const blurSource = useCallback(
    (anchor: HTMLElement, relatedTarget: EventTarget | null) => {
      if (activeRef.current?.anchor !== anchor) return;
      if (relatedTarget instanceof Element && relatedTarget.closest(".tool-inspection-popover"))
        return;
      scheduleClose();
    },
    [scheduleClose],
  );

  const openAnchor = active?.anchor ?? null;
  const interactions = useMemo(
    () => ({
      openInspection,
      registerInspection,
      leaveSource,
      blurSource,
      openAnchor,
    }),
    [blurSource, leaveSource, openAnchor, openInspection, registerInspection],
  );

  useLayoutEffect(() => {
    dismissedHover.current = null;
    dismiss();
  }, [dismiss, enabled, historyRevision, sessionId]);

  useLayoutEffect(
    () => () => {
      activeRef.current = null;
      clearTimers();
    },
    [clearTimers],
  );

  useToolPreview(active, activeRef, client, sessionId, setPreview);
  useToolAnchorVisibility(active, activeRef, root, dismiss);

  return (
    <ToolRowInteractionContext.Provider value={interactions}>
      {children}
      {active && (
        <Popover
          key={active.id}
          onPointerEnter={() => {
            popoverHoveredRef.current = true;
            clearTimers();
          }}
          onPointerLeave={() => {
            popoverHoveredRef.current = false;
            scheduleClose();
          }}
          anchor={popoverAnchor}
          focusAnchor={focusAnchor}
          class="tool-inspection-popover"
          label="Tool call details"
          placement="below"
          growFromAnchor
          autoFocus={false}
          followAnchorTabOrder
          closeOnOutsideFocus={false}
          onClose={() => {
            const current = activeRef.current;
            if (current?.id !== active.id) return;
            if (isHovered(current.anchor)) dismissedHover.current = current.anchor;
            dismiss();
          }}
        >
          <ToolInspection
            client={client}
            sessionId={sessionId}
            active={active}
            shownPreview={preview?.id === active.id ? preview : null}
            onFocusIn={() => {
              popoverFocusedRef.current = true;
              clearTimers();
            }}
            onFocusOut={(event: FocusEvent) => {
              if (
                event.currentTarget instanceof Element &&
                event.relatedTarget instanceof Node &&
                event.currentTarget.contains(event.relatedTarget)
              )
                return;
              popoverFocusedRef.current = false;
              scheduleClose();
            }}
          />
        </Popover>
      )}
    </ToolRowInteractionContext.Provider>
  );
}
