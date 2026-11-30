export interface WorkspaceTabLayout {
  revision: number;
  tabs: readonly string[];
  pinnedCount: number;
}

export type WorkspaceTabChange = { sessionId: string } & (
  | { pinned: boolean }
  | { beforeId: string | null }
);

// Preview the server's tab mutation without touching this client's chat state.
export function changeTabLayout(
  layout: WorkspaceTabLayout,
  change: WorkspaceTabChange,
): WorkspaceTabLayout {
  const index = layout.tabs.indexOf(change.sessionId);
  if (index < 0) return layout;
  const pinned = index < layout.pinnedCount;
  const tabs = layout.tabs.filter((id) => id !== change.sessionId);
  let pinnedCount = layout.pinnedCount;
  let destination: number;
  if ("pinned" in change) {
    if (pinned === change.pinned) return layout;
    pinnedCount += change.pinned ? 1 : -1;
    destination = Math.min(layout.pinnedCount, pinnedCount);
  } else {
    const requested = change.beforeId === null ? tabs.length : tabs.indexOf(change.beforeId);
    if (requested < 0) return layout;
    // Snoozed tabs are still in the layout, even when the visible strip omits an anchor.
    destination = pinned ? Math.min(requested, pinnedCount - 1) : Math.max(requested, pinnedCount);
    if (destination === index) return layout;
  }
  tabs.splice(destination, 0, change.sessionId);
  return { ...layout, tabs, pinnedCount };
}

// Discovery and close are independent of ordering. Keep a newly discovered tab visible even
// if the layout read has not seen it yet; never recreate a removed local chat from an order read.
export function orderedWorkspaceTabs(
  localTabs: readonly string[],
  layout: WorkspaceTabLayout | null,
) {
  if (!layout) return localTabs;
  const remaining = new Set(localTabs);
  return [...layout.tabs.filter((id) => remaining.delete(id)), ...remaining];
}
