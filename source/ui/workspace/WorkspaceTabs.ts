import type { WorkspaceState } from "./WorkspaceState.ts";

export function toggleWorkspaceTabPin(state: WorkspaceState, id: string): WorkspaceState {
  const index = state.tabs.indexOf(id);
  if (index < 0) return state;
  const pinnedCount = state.tabPins?.ids.length ?? 0;
  const nextCount = pinnedCount + (index < pinnedCount ? -1 : 1);
  const tabs = state.tabs.filter((tab) => tab !== id);
  // Both actions put the tab on the boundary, preserving the order of its neighbours.
  tabs.splice(Math.min(pinnedCount, nextCount), 0, id);
  return withPins(state, tabs, nextCount);
}

export function reorderWorkspaceTab(
  state: WorkspaceState,
  id: string,
  beforeId: string | null,
): WorkspaceState {
  const index = state.tabs.indexOf(id);
  if (index < 0 || id === beforeId) return state;
  const tabs = state.tabs.filter((tab) => tab !== id);
  const requested = beforeId === null ? tabs.length : tabs.indexOf(beforeId);
  if (requested < 0) return state;
  const pinnedCount = state.tabPins?.ids.length ?? 0;
  // The visible strip may omit snoozed tabs, including the last tab in a group.
  const pinned = index < pinnedCount;
  const destination = pinned
    ? Math.min(requested, pinnedCount - 1)
    : Math.max(requested, pinnedCount);
  if (destination === index) return state;
  tabs.splice(destination, 0, id);
  return pinned ? withPins(state, tabs, pinnedCount) : { ...state, tabs };
}

function withPins(state: WorkspaceState, tabs: string[], pinnedCount: number): WorkspaceState {
  return { ...state, tabs, tabPins: { version: 1, ids: tabs.slice(0, pinnedCount) } };
}
