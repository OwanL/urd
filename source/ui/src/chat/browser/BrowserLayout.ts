import { isRecord } from "../ChatState.ts";

export type DockEdge = "top" | "bottom" | "left" | "right";

export interface Rect {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface BrowserLayout {
  mode: "floating" | DockEdge;
  maximized: boolean;
  rect: Rect | null;
  split: number;
}

export interface BrowserLayoutStore {
  load(): BrowserLayout | null;
  save(layout: BrowserLayout): void;
}

export const defaultBrowserLayout: BrowserLayout = {
  mode: "floating",
  maximized: false,
  rect: null,
  split: 50,
};

export function isBrowserLayout(value: unknown): value is BrowserLayout {
  if (!isRecord(value)) return false;
  const { mode, maximized, rect, split } = value;
  return (
    (mode === "floating" ||
      mode === "left" ||
      mode === "right" ||
      mode === "top" ||
      mode === "bottom") &&
    typeof maximized === "boolean" &&
    typeof split === "number" &&
    split >= 20 &&
    split <= 80 &&
    (rect === null ||
      (isRecord(rect) &&
        Number.isFinite(rect.x) &&
        Number.isFinite(rect.y) &&
        typeof rect.width === "number" &&
        Number.isFinite(rect.width) &&
        rect.width > 0 &&
        typeof rect.height === "number" &&
        Number.isFinite(rect.height) &&
        rect.height > 0))
  );
}
