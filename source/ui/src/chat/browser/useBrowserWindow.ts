import { useLayoutEffect, useRef, useState } from "preact/hooks";
import {
  defaultBrowserLayout,
  type BrowserLayout,
  type BrowserLayoutStore,
  type DockEdge,
  type Rect,
} from "./BrowserLayout.ts";

type BrowserWindowMode = BrowserLayout["mode"] | "maximized";
export type ResizeEdge = "n" | "s" | "e" | "w" | "ne" | "nw" | "se" | "sw";
export const dividerEdge = { left: "e", right: "w", top: "s", bottom: "n" } as const;

interface Gesture {
  id: number;
  x: number;
  y: number;
  rect: Rect;
  edge?: ResizeEdge;
  split: number;
  mode: BrowserWindowMode;
  started: boolean;
  snapArmed: boolean;
}

const clamp = (value: number, min: number, max: number) => Math.min(Math.max(value, min), max);
const sideways = (edge: DockEdge) => edge === "left" || edge === "right";
const docked = (mode: BrowserWindowMode): mode is DockEdge =>
  mode !== "floating" && mode !== "maximized";

function fit(rect: Rect | null, bounds: DOMRect): Rect {
  const width = clamp(rect?.width ?? 720, 240, bounds.width);
  const height = clamp(rect?.height ?? 480, 160, bounds.height);
  return {
    width,
    height,
    x: clamp(rect?.x ?? (bounds.width - width) / 2, 0, bounds.width - width),
    y: clamp(rect?.y ?? (bounds.height - height) / 2, 0, bounds.height - height),
  };
}

function resize(rect: Rect, edge: ResizeEdge, dx: number, dy: number, bounds: DOMRect) {
  const right = rect.x + rect.width,
    bottom = rect.y + rect.height;
  const minWidth = Math.min(240, bounds.width),
    minHeight = Math.min(160, bounds.height);
  const x = edge.includes("w") ? clamp(rect.x + dx, 0, right - minWidth) : rect.x;
  const y = edge.includes("n") ? clamp(rect.y + dy, 0, bottom - minHeight) : rect.y;
  const width = (edge.includes("e") ? clamp(right + dx, x + minWidth, bounds.width) : right) - x;
  const height =
    (edge.includes("s") ? clamp(bottom + dy, y + minHeight, bounds.height) : bottom) - y;
  return fit({ x, y, width, height }, bounds);
}

function fitSplit(percent: number, mode: DockEdge, bounds: DOMRect) {
  const minimum = sideways(mode) ? 240 / bounds.width : 160 / bounds.height;
  const limit = clamp(minimum * 100, 20, 50);
  return clamp(percent, limit, 100 - limit);
}

function snapEdge(x: number, y: number, bounds: DOMRect): DockEdge | null {
  const distances: [DockEdge, number][] = [
    ["left", x - bounds.left],
    ["right", bounds.right - x],
    ["top", y - bounds.top],
    ["bottom", bounds.bottom - y],
  ];
  const nearest = distances.reduce((a, b) => (b[1] < a[1] ? b : a));
  return nearest[1] <= 24 ? nearest[0] : null;
}

export function useBrowserWindow(open: boolean, store: BrowserLayoutStore | undefined) {
  const panel = useRef<HTMLElement>(null);
  const gesture = useRef<Gesture | null>(null);
  const [layout, setLayout] = useState(() => store?.load() ?? defaultBrowserLayout);
  const [dragging, setDragging] = useState<{
    layout: BrowserLayout;
    preview: DockEdge | null;
  } | null>(null);
  const [workspaceBounds, setWorkspaceBounds] = useState<DOMRect | null>(null);

  // Fit the displayed window, never the saved placement, to the available space.
  const current = dragging?.layout ?? layout;
  const mode = current.maximized ? "maximized" : current.mode;
  const split =
    docked(mode) && workspaceBounds
      ? fitSplit(current.split, mode, workspaceBounds)
      : current.split;
  const rect = workspaceBounds ? fit(current.rect, workspaceBounds) : null;

  useLayoutEffect(() => {
    const workspace = panel.current?.parentElement;
    if (!open || !workspace) {
      gesture.current = null;
      setDragging(null);
      return;
    }
    const keepInBounds = () => {
      const bounds = workspace.getBoundingClientRect();
      if (!bounds.width || !bounds.height) return;
      setWorkspaceBounds((previous) =>
        previous?.width === bounds.width && previous.height === bounds.height ? previous : bounds,
      );
    };
    keepInBounds();
    const observer = new ResizeObserver(keepInBounds);
    observer.observe(workspace);
    return () => observer.disconnect();
  }, [open]);

  function commit(next: BrowserLayout) {
    setLayout(next);
    store?.save(next);
  }

  function start(event: PointerEvent, edge?: ResizeEdge) {
    const box = panel.current;
    const bounds = box?.parentElement?.getBoundingClientRect();
    if (!box || !bounds || !rect || gesture.current || event.button !== 0 || !event.isPrimary)
      return;
    if (
      !edge &&
      event.target instanceof Element &&
      event.target.closest("button, input, select, label, [popover]")
    )
      return;
    const header = box.getBoundingClientRect();
    const pulledWidth = rect.width > bounds.width * 0.9 ? bounds.width * 0.85 : rect.width;
    const pulledHeight = rect.height > bounds.height * 0.9 ? bounds.height * 0.85 : rect.height;
    const origin =
      mode === "floating" || edge
        ? rect
        : {
            width: pulledWidth,
            height: pulledHeight,
            x:
              event.clientX -
              bounds.left -
              ((event.clientX - header.left) / header.width) * pulledWidth,
            y: header.top - bounds.top,
          };
    gesture.current = {
      id: event.pointerId,
      x: event.clientX,
      y: event.clientY,
      rect: origin,
      ...(edge && { edge }),
      split,
      mode,
      started: false,
      snapArmed: mode === "floating",
    };
    box.setPointerCapture(event.pointerId);
  }

  function move(event: PointerEvent, release = false) {
    const drag = gesture.current;
    if (!drag || drag.id !== event.pointerId) return;
    const bounds = panel.current?.parentElement?.getBoundingClientRect();
    if (!bounds?.width || !bounds.height) return;
    const dx = event.clientX - drag.x,
      dy = event.clientY - drag.y;
    if (!drag.started && Math.hypot(dx, dy) < 5) return;
    drag.started = true;
    let next: BrowserLayout;
    let preview: DockEdge | null = null;
    if (!drag.edge) {
      const edge = snapEdge(event.clientX, event.clientY, bounds);
      // Allow direct drags along a workspace edge to a new dock. A short tug
      // should just restore the window, not immediately snap it back.
      if (!edge || Math.hypot(dx, dy) >= 48) drag.snapArmed = true;
      preview = drag.snapArmed ? edge : null;
      if (release && preview) {
        commit({ ...layout, mode: preview, maximized: false, split: 50 });
        return;
      }
      const rect = fit({ ...drag.rect, x: drag.rect.x + dx, y: drag.rect.y + dy }, bounds);
      next = { ...layout, mode: "floating", maximized: false, rect };
    } else if (docked(drag.mode)) {
      const delta = sideways(drag.mode) ? dx / bounds.width : dy / bounds.height;
      const sign = drag.mode === "left" || drag.mode === "top" ? 1 : -1;
      next = { ...layout, split: fitSplit(drag.split + sign * delta * 100, drag.mode, bounds) };
    } else {
      next = { ...layout, rect: resize(drag.rect, drag.edge, dx, dy, bounds) };
    }
    if (release) commit(next);
    else setDragging({ layout: next, preview });
  }

  function end(event: PointerEvent) {
    if (gesture.current?.id !== event.pointerId) return;
    if (event.type === "pointerup") move(event, true);
    gesture.current = null;
    setDragging(null);
  }

  function onDividerKeyDown(event: KeyboardEvent) {
    const bounds = panel.current?.parentElement?.getBoundingClientRect();
    if (!docked(mode) || !bounds) return;
    const before = sideways(mode) ? "ArrowLeft" : "ArrowUp";
    const after = sideways(mode) ? "ArrowRight" : "ArrowDown";
    if (event.key !== before && event.key !== after) return;
    event.preventDefault();
    const sign = mode === "left" || mode === "top" ? 1 : -1;
    commit({
      ...layout,
      split: fitSplit(split + (event.key === after ? 5 : -5) * sign, mode, bounds),
    });
  }

  return {
    panel,
    mode,
    toggleMaximize: () => commit({ ...layout, maximized: !layout.maximized }),
    rect: mode === "floating" ? rect : null,
    split,
    preview: dragging?.preview,
    onDividerKeyDown,
    onHeaderPointerDown: (event: PointerEvent) => start(event),
    onResizePointerDown: start,
    pointerEvents: {
      onPointerMove: (event: PointerEvent) => move(event),
      onPointerUp: end,
      onPointerCancel: end,
      onLostPointerCapture: end,
    },
  } as const;
}
