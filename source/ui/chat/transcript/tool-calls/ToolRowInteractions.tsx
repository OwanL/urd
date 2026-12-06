import { createContext, type ComponentChildren } from "preact";
import { useCallback, useContext, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { Popover } from "../../../controls/Popover.tsx";
import type { SessionClient } from "../../../sessions/SessionClient.ts";
import { reusableToolCallPreview, toolCallClipboardText } from "./ToolCallInspection.ts";
import type {
  ActiveTarget,
  CopyState,
  InspectionSource,
  InspectionTarget,
  MenuTarget,
  Preview,
} from "./ToolRowInteractionTypes.ts";
import { ToolFileMenu } from "./ToolFileMenu.tsx";
import { ToolInspection } from "./ToolInspection.tsx";
import { useToolPreview } from "./useToolPreview.ts";
import { isToolAnchorVisible, useToolAnchorVisibility } from "./useToolAnchorVisibility.ts";
import "./tool-row-interactions.css";

interface ToolRowInteractionContext {
  readonly openInspection: (anchor: HTMLElement, pin: boolean) => void;
  readonly scheduleInspection: (anchor: HTMLElement) => void;
  readonly registerInspection: (anchor: HTMLElement, source: InspectionSource) => () => void;
  readonly leaveSource: (anchor: HTMLElement) => void;
  readonly openFileMenu: (anchor: HTMLElement, path: string) => void;
  readonly isOpen: (anchor: HTMLElement, kind: ActiveTarget["kind"]) => boolean;
  readonly fileMenuUnmounted: (anchor: HTMLElement) => void;
}

const ToolRowInteractionContext = createContext<ToolRowInteractionContext | null>(null);

export function useToolRowInteractions(): ToolRowInteractionContext {
  const interactions = useContext(ToolRowInteractionContext);
  if (!interactions) throw new Error("Tool rows must be rendered inside a transcript.");
  return interactions;
}

function sameCall(source: InspectionSource, target: InspectionSource) {
  return (
    source.requestId === target.requestId &&
    source.callId === target.callId &&
    source.returned === target.returned
  );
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
  const [active, setActive] = useState<ActiveTarget | null>(null);
  const activeRef = useRef<ActiveTarget | null>(null);
  const scope = useRef({ historyRevision, enabled, root });
  scope.current = { historyRevision, enabled, root };
  const sources = useRef(new Map<HTMLElement, InspectionSource>());
  const inspectionSyncQueued = useRef(false);
  const [preview, setPreview] = useState<Preview | null>(null);
  const [copyState, setCopyState] = useState<CopyState>("idle");
  const [menuMessage, setMenuMessage] = useState<{ id: number; text: string } | null>(null);
  const [announcement, setAnnouncement] = useState("");
  const nextId = useRef(0);
  const hoverTimer = useRef<number | undefined>(undefined);
  const closeTimer = useRef<number | undefined>(undefined);
  const copyTimer = useRef<number | undefined>(undefined);
  const menuMessageTimer = useRef<number | undefined>(undefined);
  const announcementTimer = useRef<number | undefined>(undefined);
  const copyController = useRef<AbortController | null>(null);
  const popoverAnchor = useRef<HTMLElement | null>(null);
  popoverAnchor.current = active?.anchor ?? null;

  const dismiss = useCallback((returnFocus: boolean) => {
    clearTimeout(hoverTimer.current);
    clearTimeout(closeTimer.current);
    hoverTimer.current = undefined;
    closeTimer.current = undefined;
    copyController.current?.abort();
    copyController.current = null;
    const current = activeRef.current;
    if (!current) return;
    activeRef.current = null;
    setActive(null);
    setPreview(null);
    setCopyState("idle");
    setMenuMessage(null);
    if (returnFocus && current.anchor.isConnected) current.anchor.focus({ preventScroll: true });
  }, []);

  const syncInspection = useCallback(() => {
    if (inspectionSyncQueued.current) return;
    inspectionSyncQueued.current = true;
    // During a surface commit, cleanup and registration can run in either order,
    // and the staged row does not become eligible until its surface is revealed.
    queueMicrotask(() => {
      inspectionSyncQueued.current = false;
      const current = activeRef.current;
      const view = scope.current;
      if (current?.kind !== "inspection") return;
      if (!view.enabled || view.historyRevision !== current.historyRevision) {
        dismiss(false);
        return;
      }
      let anchor = current.anchor;
      let source = sources.current.get(anchor);
      if (!source || !sameCall(source, current) || !isToolAnchorVisible(anchor, view.root)) {
        // A hover belongs to the original pointer target, never a replacement.
        const replacement = current.pinned
          ? [...sources.current].find(
              ([node, call]) => sameCall(call, current) && isToolAnchorVisible(node, view.root),
            )
          : undefined;
        if (!replacement) {
          dismiss(false);
          return;
        }
        [anchor, source] = replacement;
      }
      if (
        anchor === current.anchor &&
        source.label === current.label &&
        source.resultStamp === current.resultStamp
      )
        return;
      const updated = { ...current, ...source, anchor };
      activeRef.current = updated;
      setActive(updated);
    });
  }, [dismiss]);

  const registerInspection = useCallback(
    (anchor: HTMLElement, source: InspectionSource) => {
      sources.current.set(anchor, source);
      function changed() {
        const current = activeRef.current;
        if (current?.kind === "inspection" && sameCall(source, current)) syncInspection();
      }
      changed();
      return () => {
        sources.current.delete(anchor);
        changed();
      };
    },
    [syncInspection],
  );

  const openInspection = useCallback(
    (anchor: HTMLElement, pin: boolean) => {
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
      if (!pin && current?.kind === "inspection" && current.pinned) return;
      clearTimeout(hoverTimer.current);
      clearTimeout(closeTimer.current);
      hoverTimer.current = undefined;
      closeTimer.current = undefined;
      if (current?.kind === "inspection" && current.anchor === anchor) {
        if (!pin) return;
        if (current.pinned) {
          dismiss(false);
          return;
        }
        const pinned = { ...current, pinned: true };
        activeRef.current = pinned;
        setActive(pinned);
        return;
      }
      const next: InspectionTarget = {
        ...source,
        kind: "inspection",
        id: ++nextId.current,
        anchor,
        historyRevision: view.historyRevision,
        pinned: pin,
      };
      copyController.current?.abort();
      copyController.current = null;
      activeRef.current = next;
      setActive(next);
      setPreview(null);
      setCopyState("idle");
      setMenuMessage(null);
    },
    [dismiss],
  );

  const scheduleInspection = useCallback(
    (anchor: HTMLElement) => {
      if (anchor.closest(".transcript-work-entry")) return;
      clearTimeout(hoverTimer.current);
      clearTimeout(closeTimer.current);
      closeTimer.current = undefined;
      hoverTimer.current = window.setTimeout(() => {
        hoverTimer.current = undefined;
        openInspection(anchor, false);
      }, 300);
    },
    [openInspection],
  );

  const leaveSource = useCallback(
    (anchor: HTMLElement) => {
      clearTimeout(hoverTimer.current);
      hoverTimer.current = undefined;
      clearTimeout(closeTimer.current);
      closeTimer.current = window.setTimeout(() => {
        closeTimer.current = undefined;
        const current = activeRef.current;
        if (current?.anchor === anchor && (current.kind !== "inspection" || !current.pinned))
          dismiss(false);
      }, 220);
    },
    [dismiss],
  );

  const openFileMenu = useCallback((anchor: HTMLElement, path: string) => {
    clearTimeout(hoverTimer.current);
    clearTimeout(closeTimer.current);
    hoverTimer.current = undefined;
    closeTimer.current = undefined;
    copyController.current?.abort();
    copyController.current = null;
    const next: MenuTarget = {
      kind: "menu",
      id: ++nextId.current,
      anchor,
      path,
    };
    activeRef.current = next;
    setActive(next);
    setPreview(null);
    setCopyState("idle");
    setMenuMessage(null);
  }, []);

  const fileMenuUnmounted = useCallback(
    (anchor: HTMLElement) => {
      if (activeRef.current?.kind === "menu" && activeRef.current.anchor === anchor) dismiss(false);
    },
    [dismiss],
  );

  const isOpen = useCallback(
    (anchor: HTMLElement, kind: ActiveTarget["kind"]) =>
      active?.anchor === anchor && active.kind === kind,
    [active],
  );

  const interactions = useMemo(
    () => ({
      openInspection,
      scheduleInspection,
      leaveSource,
      openFileMenu,
      isOpen,
      fileMenuUnmounted,
      registerInspection,
    }),
    [
      isOpen,
      leaveSource,
      openFileMenu,
      openInspection,
      scheduleInspection,
      fileMenuUnmounted,
      registerInspection,
    ],
  );

  useLayoutEffect(() => {
    dismiss(false);
  }, [dismiss, enabled, historyRevision]);

  useLayoutEffect(
    () => () => {
      activeRef.current = null;
      copyController.current?.abort();
      for (const timer of [hoverTimer, closeTimer, copyTimer, menuMessageTimer, announcementTimer])
        clearTimeout(timer.current);
    },
    [],
  );

  useToolPreview(active, activeRef, client, sessionId, setPreview);

  useToolAnchorVisibility(active, activeRef, root, dismiss);

  async function copyFullTranscript(target: InspectionTarget) {
    if (copyController.current) return;
    const controller = new AbortController();
    copyController.current = controller;
    clearTimeout(copyTimer.current);
    setCopyState("copying");
    try {
      const current = activeRef.current;
      const readyPreview =
        current?.kind === "inspection" && current.id === target.id
          ? reusableToolCallPreview(
              preview?.state === "ready" ? preview : null,
              current,
              scope.current.historyRevision,
            )
          : null;
      const transcript =
        readyPreview ??
        (await client.readToolCallTranscript(
          sessionId,
          target.requestId,
          target.callId,
          {
            expectedHistoryRevision: target.historyRevision,
            returned: target.returned,
            full: true,
          },
          controller.signal,
        ));
      if (controller.signal.aborted || activeRef.current?.id !== target.id) return;
      if (!transcript) throw new Error("Tool call is no longer available.");
      if (!navigator.clipboard?.writeText) throw new Error("Clipboard is unavailable.");
      await navigator.clipboard.writeText(toolCallClipboardText(transcript));
      if (controller.signal.aborted || activeRef.current?.id !== target.id) return;
      setCopyState("copied");
      copyTimer.current = window.setTimeout(() => {
        if (activeRef.current?.id === target.id) setCopyState("idle");
      }, 1_500);
    } catch {
      if (!controller.signal.aborted && activeRef.current?.id === target.id) setCopyState("error");
    } finally {
      if (copyController.current === controller) copyController.current = null;
    }
  }

  function showMenuMessage(target: MenuTarget, text: string) {
    if (activeRef.current?.id !== target.id) return;
    clearTimeout(menuMessageTimer.current);
    setMenuMessage({ id: target.id, text });
    menuMessageTimer.current = window.setTimeout(() => {
      if (activeRef.current?.id === target.id) setMenuMessage(null);
      menuMessageTimer.current = undefined;
    }, 2_200);
  }

  async function copyPath(target: MenuTarget) {
    try {
      if (!navigator.clipboard?.writeText) throw new Error("Clipboard is unavailable.");
      await navigator.clipboard.writeText(target.path);
      if (activeRef.current?.id !== target.id) return;
      setAnnouncement("Path copied.");
      clearTimeout(announcementTimer.current);
      announcementTimer.current = window.setTimeout(() => setAnnouncement(""), 2_000);
      dismiss(true);
    } catch {
      showMenuMessage(target, "Could not copy path.");
    }
  }

  async function revealPath(target: MenuTarget) {
    try {
      await client.revealPath(target.path);
      if (activeRef.current?.id === target.id) dismiss(true);
    } catch {
      showMenuMessage(target, "Could not reveal in Explorer.");
    }
  }

  const shownPreview = active?.kind === "inspection" && preview?.id === active.id ? preview : null;
  const shownMenuMessage =
    active?.kind === "menu" && menuMessage?.id === active.id ? menuMessage.text : null;

  return (
    <ToolRowInteractionContext.Provider value={interactions}>
      {children}
      {active && (
        <Popover
          key={active.id}
          anchor={popoverAnchor}
          class={
            active.kind === "inspection"
              ? "detail-card detail-card-text tool-inspection-popover"
              : "tool-file-menu"
          }
          label={active.kind === "inspection" ? "Tool call details" : "File actions"}
          role={active.kind === "inspection" ? "dialog" : "menu"}
          placement="below"
          growFromAnchor={active.kind === "inspection"}
          autoFocus={active.kind === "menu" || active.pinned}
          onClose={(returnFocus) => {
            if (activeRef.current?.id === active.id) dismiss(returnFocus);
          }}
        >
          {active.kind === "inspection" ? (
            <ToolInspection
              client={client}
              sessionId={sessionId}
              active={active}
              shownPreview={shownPreview}
              copyState={copyState}
              onPointerEnter={() => {
                clearTimeout(closeTimer.current);
                closeTimer.current = undefined;
              }}
              onPointerLeave={() => leaveSource(active.anchor)}
              onCopy={() => void copyFullTranscript(active)}
            />
          ) : (
            <ToolFileMenu
              shownMenuMessage={shownMenuMessage}
              onCopy={() => void copyPath(active)}
              onReveal={() => void revealPath(active)}
            />
          )}
        </Popover>
      )}
      <span class="tool-overlay-announcement" role="status" aria-live="polite">
        {announcement}
      </span>
    </ToolRowInteractionContext.Provider>
  );
}
