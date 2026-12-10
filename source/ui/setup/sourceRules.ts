import type {
  SavedSourcePathRule,
  SourceIgnoreRules,
  SourceKind,
  SourceSelection,
} from "../preferences/PreferencesClient.ts";

export const sourceKinds = ["instructions", "skills"] as const;
export const sourceLabel: Record<SourceKind, string> = {
  instructions: "instruction",
  skills: "skill",
};
export type SourceTarget = Omit<SourceSelection, "included">;
export type SourceChange =
  | SourceSelection
  | SavedSourcePathRule
  | { filename: string; ignored: boolean };
export type SourceCheck = boolean | "mixed";

function slashes(path: string): string {
  return /^[a-z]:/i.test(path) || /^(?:\\\\|\/\/)/.test(path) ? path.replaceAll("\\", "/") : path;
}

// Windows rules ignore case; POSIX source paths can differ by case or contain backslashes.
export function pathKey(path: string): string {
  const normalized = slashes(path).replace(/\/+$/, "") || "/";
  return /^(?:[a-z]:|\/\/)/i.test(normalized) ? normalized.toLowerCase() : normalized;
}

export function pathName(path: string): string {
  return slashes(path).replace(/\/+$/, "").split("/").pop() || path;
}

export function parentPath(path: string): string | null {
  const normalized = slashes(path).replace(/\/+$/, "");
  const cut = normalized.lastIndexOf("/");
  if (cut < 0 || (normalized.startsWith("//") && cut === normalized.indexOf("/", 2))) return null;
  // Preserve both POSIX and drive roots when constructing listing requests.
  return cut === 0 || /^[a-z]:$/i.test(normalized.slice(0, cut))
    ? normalized.slice(0, cut + 1)
    : normalized.slice(0, cut);
}

export function isWithin(path: string, parent: string): boolean {
  const key = pathKey(path);
  const root = pathKey(parent);
  return key === root || key.startsWith(root === "/" ? root : `${root}/`);
}

export function filenameKey(name: string): string {
  return name.replaceAll("-", "_").toLowerCase();
}

const includeField = { instructions: "instructionIncludes", skills: "skillIncludes" } as const;

export function sourceTargetId({ kind, path }: SourceTarget): string {
  return `${kind}:${pathKey(path)}`;
}

export function ruleId(rule: SavedSourcePathRule): string {
  return `${sourceTargetId(rule)}:${rule.rule}`;
}

function locationRules(rules: SourceIgnoreRules, kind: SourceKind): Map<string, boolean> {
  const entries = new Map(rules[kind].map((path) => [pathKey(path), false]));
  for (const path of rules[includeField[kind]]) entries.set(pathKey(path), true);
  return entries;
}

function locationIncluded(key: string, entries: ReadonlyMap<string, boolean>): boolean {
  for (let current: string | null = key; current !== null;) {
    const included = entries.get(current);
    if (included !== undefined) return included;
    const parent = parentPath(current);
    current = parent === null ? null : pathKey(parent);
  }
  return true;
}

function mixedLocations(entries: ReadonlyMap<string, boolean>): ReadonlySet<string> {
  const mixed = new Set<string>();
  for (const [path, included] of entries) {
    for (let parent = parentPath(path); parent !== null; parent = parentPath(parent)) {
      const key = pathKey(parent);
      if (locationIncluded(key, entries) !== included) mixed.add(key);
    }
  }
  return mixed;
}

export function sourceChecks(rules: SourceIgnoreRules, instructionPaths: readonly string[]) {
  const locations = {
    instructions: locationRules(rules, "instructions"),
    skills: locationRules(rules, "skills"),
  };
  const mixed = {
    instructions: mixedLocations(locations.instructions),
    skills: mixedLocations(locations.skills),
  };
  const filenames = new Set(rules.filenames.map(filenameKey));
  const filenameExcludedFolders = new Set<string>();
  const blockedByName = ({ kind, path }: SourceTarget) =>
    kind === "instructions" && filenames.has(filenameKey(pathName(path)));
  if (filenames.size) {
    for (const path of instructionPaths) {
      if (!blockedByName({ kind: "instructions", path })) continue;
      for (let parent = parentPath(path); parent !== null; parent = parentPath(parent)) {
        const key = pathKey(parent);
        if (filenameExcludedFolders.has(key)) break;
        filenameExcludedFolders.add(key);
      }
    }
  }

  // Folder state is about the inherited policy for both categories, even when empty.
  const locationCheck = ({ kind, path }: SourceTarget): SourceCheck => {
    const key = pathKey(path);
    if (kind !== "directory") return locationIncluded(key, locations[kind]);
    const instructions = locationIncluded(key, locations.instructions);
    const skills = locationIncluded(key, locations.skills);
    return instructions !== skills || mixed.instructions.has(key) || mixed.skills.has(key)
      ? "mixed"
      : instructions;
  };
  return {
    check(target: SourceTarget): SourceCheck {
      if (blockedByName(target)) return false;
      const location = locationCheck(target);
      return location === true &&
        target.kind === "directory" &&
        filenameExcludedFolders.has(pathKey(target.path))
        ? "mixed"
        : location;
    },
    blockedByName,
    toggle(target: SourceTarget): SourceSelection | null {
      // Filename exclusions don't change which location action the checkbox takes.
      return blockedByName(target) ? null : { ...target, included: locationCheck(target) !== true };
    },
  };
}

export function applySourceChange(
  rules: SourceIgnoreRules,
  change: SourceChange,
): SourceIgnoreRules {
  if ("filename" in change) {
    const filenames = rules.filenames.filter(
      (name) => filenameKey(name) !== filenameKey(change.filename),
    );
    if (change.ignored) filenames.push(change.filename);
    return { ...rules, filenames };
  }
  if ("rule" in change) {
    const field = change.rule === "include" ? includeField[change.kind] : change.kind;
    return {
      ...rules,
      [field]: rules[field].filter((path) => pathKey(path) !== pathKey(change.path)),
    };
  }
  const next = { ...rules };
  for (const kind of change.kind === "directory" ? sourceKinds : [change.kind]) {
    const field = includeField[kind];
    const paths = rules[kind].filter((path) => !isWithin(path, change.path));
    const includes = rules[field].filter((path) => !isWithin(path, change.path));
    const remaining = { ...rules, [kind]: paths, [field]: includes };
    if (locationIncluded(pathKey(change.path), locationRules(remaining, kind)) !== change.included)
      (change.included ? includes : paths).push(change.path);
    Object.assign(next, { [kind]: paths, [field]: includes });
  }
  return next;
}

export function unknownSourceRules(
  rules: SourceIgnoreRules,
  knownIds: ReadonlySet<string>,
): SavedSourcePathRule[] {
  const known = (kind: SourceKind, path: string) =>
    knownIds.has(sourceTargetId({ kind, path })) ||
    knownIds.has(sourceTargetId({ kind: "directory", path }));
  return sourceKinds.flatMap((kind) => [
    ...rules[kind]
      .filter((path) => !known(kind, path))
      .map((path) => ({ path, kind, rule: "exclude" as const })),
    ...rules[includeField[kind]]
      .filter((path) => !known(kind, path))
      .map((path) => ({ path, kind, rule: "include" as const })),
  ]);
}
