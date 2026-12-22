import { isBusySessionStatus, type PendingQuestionStatus } from "../activity/SessionActivity.ts";
import { tabGroup, type TabGroup } from "./TabOrder.ts";

interface TabActivity {
  statuses: Readonly<Record<string, string | undefined>>;
  questionStatuses: Readonly<Record<string, PendingQuestionStatus | undefined>>;
}

// Hidden work keeps its open membership, position and live registration.
export function projectWorkspaceTabs(
  openTabs: readonly string[],
  activeId: string | null,
  pinnedTabs: ReadonlySet<string>,
  layoutKnown: boolean,
  { statuses, questionStatuses }: TabActivity,
  exposedTabId: string | null,
) {
  if (!layoutKnown)
    return { visibleTabs: openTabs, menuTabs: openTabs, workingTabs: [], workingTabId: null };

  const groups: Record<TabGroup, string[]> = { pinned: [], waiting: [], regular: [] };
  const working = new Set<string>();
  for (const id of openTabs) {
    const group = tabGroup(pinnedTabs.has(id), !!questionStatuses[id]);
    groups[group].push(id);
    if (id !== exposedTabId && group === "regular" && isBusySessionStatus(statuses[id]))
      working.add(id);
  }
  // The all-chats menu includes background work; the strip and close fallback never do.
  const menuTabs = [...groups.pinned, ...groups.waiting, ...groups.regular];
  const visibleTabs = working.size
    ? menuTabs.filter((id) => id === activeId || !working.has(id))
    : menuTabs;
  const workingTabId = activeId && working.has(activeId) ? activeId : null;
  return { visibleTabs, menuTabs, workingTabs: [...working], workingTabId };
}
