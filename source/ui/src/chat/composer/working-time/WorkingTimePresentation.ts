import type { SessionWorkingTime, WorkingTimeCategory } from "../../../sessions/SessionSnapshot.ts";
import { formatWorkingTime } from "../../../sessions/SessionWorkingTime.ts";

type Breakdown = NonNullable<SessionWorkingTime["breakdown"]>;
type Part = Breakdown["completed"][number];
type GroupKey = WorkingTimeCategory | "compaction";

interface WorkingTimeRow {
  key: string;
  label: string;
  milliseconds: number;
}

export interface WorkingTimeGroup extends WorkingTimeRow {
  key: GroupKey;
  color: string;
  parts: readonly WorkingTimeRow[];
  note: string | null;
}

// The strip and the text legend use the same fixed order, including during live updates.
const categories = {
  model: { label: "Model", color: "#78b5f2" },
  tools: { label: "Tools", color: "#5dccac" },
  compaction: { label: "History compaction", color: "#f08b9b" },
  backgroundWait: { label: "Background wait", color: "#bc9def" },
  retryWait: { label: "Retry wait", color: "#edbd62" },
  other: { label: "Agent overhead", color: "#a3afbe" },
  unattributed: { label: "Breakdown unavailable", color: "#797979" },
} satisfies Record<GroupKey, { label: string; color: string }>;

const modelPhases = new Map([
  ["waitingForResponse", "Waiting for response"],
  ["reasoning", "Reasoning"],
  ["generation", "Response generation"],
  ["toolCallsAndData", "Tool calls & non-text output"],
]);

const retryReasons = new Map([
  ["retryDelay", "Retry delay"],
  ["probeInFlight", "Checking provider availability"],
  ["recoveryCapacity", "Waiting for recovery capacity"],
]);

const overlap = "overlap";
const missingKind = "missingKind";

function partKey(part: Part) {
  if (part.overlap) return overlap;
  const kind = part.kind;
  if (!kind || part.category === "unattributed") return missingKind;
  if (part.category === "model" && !modelPhases.has(kind)) return missingKind;
  if (part.category === "retryWait" && !retryReasons.has(kind)) return missingKind;
  return kind;
}

function partLabel(key: string, category: GroupKey) {
  if (key === overlap) return "Overlapping tools";
  if (category === "model") return modelPhases.get(key) ?? "Phase not recorded";
  if (category === "retryWait") return retryReasons.get(key) ?? "Reason not recorded";
  if (key === missingKind) return "Detail not recorded";
  if (key === "other" && (category === "tools" || category === "backgroundWait"))
    return "Other tools";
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
  const recorded = new Map<GroupKey, Map<string, WorkingTimeRow>>();
  const add = (part: Part) => {
    if (part.milliseconds <= 0) return;
    const category =
      part.category === "model" && part.kind === "historyCompaction"
        ? "compaction"
        : Object.hasOwn(categories, part.category)
          ? part.category
          : "unattributed";
    const rows = recorded.get(category) ?? new Map<string, WorkingTimeRow>();
    recorded.set(category, rows);
    const key = partKey(part);
    const row = rows.get(key) ?? { key, label: partLabel(key, category), milliseconds: 0 };
    row.milliseconds += part.milliseconds;
    rows.set(key, row);
  };
  let assigned = 0;
  for (const part of breakdown?.completed ?? []) {
    if (part.milliseconds <= 0) continue;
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

  return (Object.keys(categories) as GroupKey[]).flatMap((category) => {
    const rows = recorded.get(category);
    if (!rows) return [];
    const order =
      category === "model"
        ? [...modelPhases.keys()]
        : category === "retryWait"
          ? [...retryReasons.keys()]
          : [...rows.keys()].sort();
    const parts = [
      ...order.filter((key) => key !== overlap && key !== missingKind),
      overlap,
      missingKind,
    ].flatMap((key) => rows.get(key) ?? []);
    const note = [
      category === "backgroundWait" ? "Only time the agent spent waiting." : null,
      category === "compaction" ? "Model time spent summarizing older messages." : null,
      category === "other" ? "Preparation, recording results and cleanup." : null,
      rows.has(overlap) ? "Overlapping calls count once." : null,
    ]
      .filter(Boolean)
      .join(" ");
    return [
      {
        key: category,
        ...categories[category],
        milliseconds: parts.reduce((sum, part) => sum + part.milliseconds, 0),
        parts:
          category === "unattributed" || category === "other" || category === "compaction"
            ? []
            : parts,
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
