import type { FileTreeNode } from "../controls/FileTree.tsx";
import type { DirectoryEntry } from "../folder-browser/DirectoryClient.ts";
import type { SourcesPreview } from "../preferences/PreferencesClient.ts";
import {
  isWithin,
  parentPath,
  pathName,
  sourceKinds,
  sourceLabel,
  sourceTargetId,
  type SourceTarget,
  type sourceChecks,
} from "./sourceRules.ts";

interface SourceEntry extends SourceTarget {
  name: string;
}

export const externalSourcesId = "external-sources";

export function buildSourceCatalog(
  preview: Pick<SourcesPreview, "workingDirectory" | "instructions" | "skills">,
) {
  const root: SourceEntry = {
    kind: "directory",
    path: preview.workingDirectory,
    name: pathName(preview.workingDirectory),
  };
  const rootId = sourceTargetId(root);
  const children = new Map<string, Map<string, SourceEntry>>();
  const knownIds = new Set([rootId]);
  const external = new Map<string, Map<string, SourceEntry>>();
  const insert = (groups: typeof children, parent: string, item: SourceEntry) => {
    const id = sourceTargetId(item);
    let entries = groups.get(parent);
    if (!entries) groups.set(parent, (entries = new Map()));
    entries.set(id, item);
    knownIds.add(id);
    return id;
  };

  for (const kind of sourceKinds) {
    for (const path of preview[kind].paths) {
      const file = { kind, path, name: pathName(path) };
      const parent = parentPath(path);
      if (!parent || !isWithin(path, root.path)) {
        insert(external, parent ?? path, file);
        continue;
      }
      let item: SourceEntry = file;
      for (let dir: string | null = parent; dir !== null; dir = parentPath(dir)) {
        const folder = { kind: "directory", path: dir, name: pathName(dir) } as const;
        const id = sourceTargetId(folder);
        insert(children, id, item);
        if (id === rootId || knownIds.has(id)) break;
        item = folder;
      }
    }
  }
  return { root, rootId, children, external, knownIds };
}

const fileIcons = {
  instructions: "M4 3.5h12v13H4z M6.8 7.5h6.4 M6.8 10h6.4 M6.8 12.5h4",
  skills: "m10 2.8 1.8 5.4 5.4 1.8-5.4 1.8-1.8 5.4-1.8-5.4-5.4-1.8 5.4-1.8z",
} as const;

// Merge inferred source ancestors with lazy listings, projecting only expanded branches.
export function projectSourceTree(
  catalog: ReturnType<typeof buildSourceCatalog>,
  directories: ReadonlyMap<string, { directories?: readonly DirectoryEntry[] }>,
  expanded: ReadonlySet<string>,
  checks: ReturnType<typeof sourceChecks>,
) {
  const targets = new Map<string, SourceTarget>();
  const reachable = new Map<string, string>();
  const visibleExpansions = new Set<string>();
  const knownIds = new Set(catalog.knownIds);
  const sorted = (entries: Iterable<SourceEntry>) =>
    [...entries].sort((a, b) => {
      const order = Number(b.kind === "directory") - Number(a.kind === "directory");
      return order || a.name.localeCompare(b.name) || a.kind.localeCompare(b.kind);
    });
  const entry = (item: SourceEntry): FileTreeNode => {
    const id = sourceTargetId(item);
    const { kind, name, path } = item;
    targets.set(id, { kind, path });
    const base = { id, name, detail: path };
    if (kind !== "directory") {
      const label = sourceLabel[kind];
      const blocked = checks.blockedByName(item);
      return {
        ...base,
        kind: "file",
        accessibleLabel: `${name}, ${label}`,
        iconPath: fileIcons[kind],
        detail: `${label === "skill" ? "Skill" : "Instruction"}: ${path}`,
        check: {
          state: checks.check(item),
          ...(blocked && { disabled: true, reason: "Excluded by filename" }),
        },
      };
    }
    const node: FileTreeNode = {
      ...base,
      kind: "folder",
      expandable: true,
      check: { state: checks.check(item) },
    };
    if (!expanded.has(id)) return node;
    reachable.set(id, path);
    visibleExpansions.add(id);
    const merged = new Map(catalog.children.get(id));
    for (const folder of directories.get(id)?.directories ?? []) {
      const child = { ...folder, kind: "directory" } as const;
      const childId = sourceTargetId(child);
      knownIds.add(childId);
      merged.set(childId, child);
    }
    return { ...node, children: sorted(merged.values()).map(entry) };
  };
  const nodes = [entry(catalog.root)];
  if (catalog.external.size) {
    const open = expanded.has(externalSourcesId);
    if (open) visibleExpansions.add(externalSourcesId);
    nodes.push({
      id: externalSourcesId,
      name: "Outside working directory",
      kind: "folder",
      expandable: true,
      children: open
        ? [...catalog.external].map(([parent, files]) => {
            const id = `external:${parent}`;
            const expandedParent = expanded.has(id);
            if (expandedParent) visibleExpansions.add(id);
            return {
              id,
              name: parent,
              kind: "folder",
              expandable: true,
              children: expandedParent ? sorted(files.values()).map(entry) : [],
            };
          })
        : [],
    });
  }
  return { nodes, targets, reachable, visibleExpansions, knownIds };
}
