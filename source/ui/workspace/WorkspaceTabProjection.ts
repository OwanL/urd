import { isBusySessionStatus, type PendingQuestionStatus } from "./SessionActivity.ts";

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
  if (!layoutKnown) return { visibleTabs: openTabs, workingTabs: [], workingTabId: null };

  const visibleTabs: string[] = [];
  const workingTabs: string[] = [];
  let workingTabId: string | null = null;
  for (const id of openTabs) {
    const working =
      id !== exposedTabId &&
      !pinnedTabs.has(id) &&
      !questionStatuses[id] &&
      isBusySessionStatus(statuses[id]);
    if (working && id !== activeId) workingTabs.push(id);
    else {
      if (working) workingTabId = id;
      visibleTabs.push(id);
    }
  }
  return { visibleTabs, workingTabs, workingTabId };
}
