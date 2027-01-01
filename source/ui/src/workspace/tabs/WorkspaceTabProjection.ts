import { isBusySessionStatus, type PendingQuestionStatus } from "../activity/SessionActivity.ts";
import { tabGroup, type TabGroup } from "./TabOrder.ts";

interface TabActivity {
  observedSessions: ReadonlySet<string>;
  knownStatuses: Readonly<Record<string, string | undefined>>;
  questionStatuses: Readonly<Record<string, PendingQuestionStatus | undefined>>;
}

// Hidden work keeps its open membership, position and live registration.
export function projectWorkspaceTabs(
  openTabs: readonly string[],
  activeId: string | null,
  pinnedTabs: ReadonlySet<string>,
  layoutKnown: boolean,
  { observedSessions, knownStatuses, questionStatuses }: TabActivity,
  exposedTabId: string | null,
) {
  if (!layoutKnown)
    return { visibleTabs: openTabs, menuTabs: openTabs, workingTabs: [], workingTabId: null };

  const groups: Record<TabGroup, string[]> = { pinned: [], waiting: [], regular: [] };
  const working = new Set<string>();
  const busy = new Set<string>();
  for (const id of openTabs) {
    const group = tabGroup(pinnedTabs.has(id), !!questionStatuses[id]);
    groups[group].push(id);
    // A visibility pause isn't a completion. Only observed chats will get fresh statuses.
    const status = observedSessions.has(id) ? knownStatuses[id] : undefined;
    if (questionStatuses[id] || !isBusySessionStatus(status)) continue;
    busy.add(id);
    if (id !== exposedTabId && group === "regular") working.add(id);
  }
  const ordered = [...groups.pinned, ...groups.waiting, ...groups.regular];
  const visibleTabs = working.size
    ? ordered.filter((id) => id === activeId || !working.has(id))
    : ordered;
  // Unlike the strip, the phone list keeps even pinned and selected work at the bottom.
  const menuTabs = busy.size ? [...ordered.filter((id) => !busy.has(id)), ...busy] : ordered;
  const workingTabId = activeId && working.has(activeId) ? activeId : null;
  return { visibleTabs, menuTabs, workingTabs: [...working], workingTabId };
}
