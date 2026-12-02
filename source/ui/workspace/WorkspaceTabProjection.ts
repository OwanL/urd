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
) {
  if (!layoutKnown) return { visibleTabs: openTabs, workingTabs: [] };

  const visibleTabs: string[] = [];
  const workingTabs: string[] = [];
  for (const id of openTabs) {
    if (
      id !== activeId &&
      !pinnedTabs.has(id) &&
      !questionStatuses[id] &&
      isBusySessionStatus(statuses[id])
    )
      workingTabs.push(id);
    else visibleTabs.push(id);
  }
  return { visibleTabs, workingTabs };
}
