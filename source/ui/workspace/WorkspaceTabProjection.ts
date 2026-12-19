import { isBusySessionStatus, type PendingQuestionStatus } from "./SessionActivity.ts";
import { tabGroup, type TabGroup } from "./tabs/TabOrder.ts";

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
  presentation: "strip" | "menu" = "strip",
) {
  if (!layoutKnown) return { visibleTabs: openTabs, workingTabs: [], workingTabId: null };

  const groups: Record<TabGroup, string[]> = { pinned: [], waiting: [], regular: [] };
  const workingTabs: string[] = [];
  let workingTabId: string | null = null;
  for (const id of openTabs) {
    const group = tabGroup(pinnedTabs.has(id), !!questionStatuses[id]);
    const working = id !== exposedTabId && group === "regular" && isBusySessionStatus(statuses[id]);
    if (presentation === "strip" && working) {
      workingTabs.push(id);
      if (id !== activeId) continue;
      workingTabId = id;
    }
    groups[group].push(id);
  }
  const visibleTabs = [...groups.pinned, ...groups.waiting, ...groups.regular];
  return { visibleTabs, workingTabs, workingTabId };
}
