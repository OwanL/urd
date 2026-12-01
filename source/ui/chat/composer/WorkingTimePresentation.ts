import type { SessionWorkingTime, WorkingTimeCategory } from "../../sessions/SessionSnapshot.ts";
import { formatWorkingTime } from "./SessionWorkingTime.ts";

type Breakdown = NonNullable<SessionWorkingTime["breakdown"]>;
type Part = Breakdown["completed"][number];

export interface WorkingTimeRow {
  key: string;
  label: string;
  milliseconds: number;
}

export interface WorkingTimeGroup extends WorkingTimeRow {
  key: WorkingTimeCategory;
  shade: string;
  parts: readonly WorkingTimeRow[];
  note: string | null;
}

const categories = {
  model: { label: "Model", shade: "#aaa" },
  tools: { label: "Tools", shade: "#818181" },
  backgroundWait: { label: "Background wait", shade: "#606060" },
  retryWait: { label: "Retry wait", shade: "#454545" },
  other: { label: "Other", shade: "#747474" },
  unattributed: { label: "Unclassified", shade: "#505050" },
} satisfies Record<WorkingTimeCategory, { label: string; shade: string }>;

const modelPhases = new Map([
  ["waitingForResponse", "Waiting for response"],
  ["reasoning", "Reasoning"],
  ["generation", "Response generation"],
]);

const retryReasons = new Map([
  ["retryDelay", "Retry delay"],
  ["probeInFlight", "Checking provider availability"],
  ["recoveryCapacity", "Waiting for recovery capacity"],
]);

const overlap = "overlap";
const unclassified = "unclassified";

function partKey(part: Part) {
  if (part.overlap) return overlap;
  const kind = part.kind;
  if (!kind || part.category === "unattributed") return unclassified;
  if (part.category === "model" && !modelPhases.has(kind)) return unclassified;
  if (part.category === "retryWait" && !retryReasons.has(kind)) return unclassified;
  return kind;
}

function partLabel(key: string, category: WorkingTimeCategory) {
  if (key === overlap) return "Overlapping tools";
  if (key === unclassified) return "Unclassified";
  if (category === "model") return modelPhases.get(key) ?? "Unclassified";
  if (category === "retryWait") return retryReasons.get(key) ?? "Unclassified";
  const text = key
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replace(/[_-]+/g, " ")
    .toLowerCase();
  return text.charAt(0).toUpperCase() + text.slice(1);
}

export function workingTimeGroups(
  time: SessionWorkingTime,
  total: number,
  includeActive: boolean,
): WorkingTimeGroup[] {
  const breakdown = time.breakdown;
  const recorded = new Map<WorkingTimeCategory, Map<string, WorkingTimeRow>>();
  const add = (part: Part) => {
    if (part.milliseconds <= 0) return;
    const category = Object.hasOwn(categories, part.category) ? part.category : "unattributed";
    const rows = recorded.get(category) ?? new Map<string, WorkingTimeRow>();
    recorded.set(category, rows);
    const key = partKey(part);
    const row = rows.get(key) ?? { key, label: partLabel(key, category), milliseconds: 0 };
    row.milliseconds += part.milliseconds;
    rows.set(key, row);
  };
  let assigned = 0;
  for (const part of breakdown?.completed ?? []) {
    add(part);
    assigned += part.milliseconds;
  }
  const active = breakdown?.active;
  if (includeActive && active && active.startedAt === time.startedAt) {
    const elapsed = Math.max(0, total - time.completedMilliseconds);
    add({ ...active, milliseconds: elapsed });
    assigned += elapsed;
  }
  // An old snapshot has known elapsed time, not a known category. Do not infer one.
  if (assigned > total) {
    recorded.clear();
    assigned = 0;
  }
  add({ category: "unattributed", milliseconds: total - assigned });

  return (Object.keys(categories) as WorkingTimeCategory[]).flatMap((category) => {
    const rows = recorded.get(category);
    if (!rows) return [];
    const order = category === "model" ? [...modelPhases.keys()] : [...rows.keys()];
    const parts = [
      ...order.filter((key) => key !== overlap && key !== unclassified),
      overlap,
      unclassified,
    ].flatMap((key) => rows.get(key) ?? []);
    const note = [
      category === "backgroundWait" ? "Only time the main agent spent waiting." : null,
      category === "other" ? "Preparation, cleanup and other execution work." : null,
      rows.has(overlap) ? "Overlapping calls count once." : null,
    ]
      .filter(Boolean)
      .join(" ");
    return [
      {
        key: category,
        ...categories[category],
        milliseconds: parts.reduce((sum, part) => sum + part.milliseconds, 0),
        parts: parts.some((part) => part.key !== unclassified) ? parts : [],
        note: note || null,
      },
    ];
  });
}

export function formatWorkingTimeRow(milliseconds: number): string {
  return milliseconds < 60_000 ? "<1m" : formatWorkingTime(milliseconds);
}

export function formatWorkingTimeDetail(milliseconds: number): string {
  if (milliseconds < 1_000) return "<1s";
  const compact = formatWorkingTime(milliseconds);
  const seconds = Math.floor(milliseconds / 1_000) % 60;
  return milliseconds >= 60_000 && seconds > 0 ? `${compact} ${seconds}s` : compact;
}
