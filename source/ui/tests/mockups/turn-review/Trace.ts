export const ENTRY_COUNT = 4096;
export const FAILED_INDEX = 3717;
const diagnosticLines = 50_000;

export type TraceEntry = {
  kind: "read" | "search" | "command" | "note";
  title: string;
  failed: boolean;
  lineCount: number;
};

export const phases = [
  {
    start: 0,
    count: 768,
    title: "Locate the restore path",
    detail: "Saved message, paragraph offset and history cursor.",
  },
  {
    start: 768,
    count: 1024,
    title: "Reopen from memory",
    detail: "Warm tabs held their position across viewport sizes.",
  },
  {
    start: 1792,
    count: 1280,
    title: "Reopen from disk",
    detail: "Cold tabs landed on the right paragraph at first paint.",
  },
  {
    start: 3072,
    count: 1024,
    title: "Replay older history",
    detail: "One replay moved the cold tab to the latest reply.",
  },
] as const;

type Step = readonly [TraceEntry["kind"], string];
const steps: readonly (readonly Step[])[] = [
  [
    ["read", "TranscriptNavigationStorage.ts"],
    ["search", "Find scroll-anchor writes"],
    ["read", "useTranscriptNavigation.ts"],
    ["command", "Record a saved paragraph"],
  ],
  [
    ["command", "Reopen cached tab"],
    ["read", "Read saved message offset"],
    ["command", "Compare viewport before and after reopen"],
    ["note", "Warm anchor remained visible"],
  ],
  [
    ["command", "Evict transcript from memory"],
    ["command", "Cold start from saved cursor"],
    ["read", "Inspect first visible message"],
    ["note", "First paint matched the saved paragraph"],
  ],
  [
    ["command", "Merge older history page"],
    ["search", "Locate saved anchor in replay"],
    ["command", "Compare settled viewport"],
    ["read", "Inspect restore callback order"],
  ],
];
const closingSteps: readonly Step[] = [
  ["read", "Read the failed replay’s final assertion"],
  ["search", "Locate the callback that scrolls to latest"],
  ["command", "Compare the warm and cold event orders"],
  ["note", "Only the cold path moved after older messages arrived"],
];

export function entryAt(index: number): TraceEntry {
  if (!Number.isInteger(index) || index < 0 || index >= ENTRY_COUNT)
    throw new RangeError("Unknown work entry");
  if (index === FAILED_INDEX)
    return {
      title: "Cold reopen: anchor lost after history load",
      kind: "command",
      failed: true,
      lineCount: diagnosticLines,
    };
  const phase = phases.findIndex((p) => index < p.start + p.count);
  const group = steps[phase]!;
  const local = index - phases[phase]!.start;
  const closing = closingSteps[index - (ENTRY_COUNT - closingSteps.length)];
  const [kind, label] = closing ?? group[local % group.length]!;
  const title = closing ? label : `${label} · run ${1 + Math.floor(local / group.length)}`;
  return { title, kind, failed: false, lineCount: kind === "note" ? 1 : 3 + (index % 7) };
}

export function outputLine(index: number, line: number): string {
  const entry = entryAt(index);
  if (!Number.isInteger(line) || line < 0 || line >= entry.lineCount)
    throw new RangeError("Unknown output line");
  if (!entry.failed) {
    if (line === 0) return entry.title;
    if (line === entry.lineCount - 1) return "Completed · exit 0";
    return `sample=${line}  saved=msg_2a91  paragraph=6  offset=184`;
  }
  if (line === 0) return "replay cold-reopen --anchor msg_2a91 --trace history";
  if (line === 1) return "First paint: restored saved paragraph at offset 184";
  if (line === diagnosticLines - 2)
    return "Restore callback selected the latest reply after history loaded";
  if (line === diagnosticLines - 1)
    return "FAIL  expected saved message msg_2a91; actual msg_4095 (latest reply)";
  return `replay=${line - 1}  batch=${Math.ceil((line - 1) / 250)}  anchor=msg_2a91  offset=184`;
}
