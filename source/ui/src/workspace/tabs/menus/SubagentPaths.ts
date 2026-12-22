import type { SubagentLink } from "../../../chat/subagents/SubagentNavigation.ts";

export function subagentPaths<T extends SubagentLink>(rootId: string, links: readonly T[]): T[][] {
  const paths: T[][] = [];
  const visit = (parentId: string, path: T[]) => {
    for (const link of links) {
      if (
        link.parentId !== parentId ||
        link.id === rootId ||
        path.some((item) => item.id === link.id)
      )
        continue;
      const next = [...path, link];
      paths.push(next);
      visit(link.id, next);
    }
  };
  visit(rootId, []);
  return paths;
}
