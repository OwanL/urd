export interface ToolDraft {
  session: string;
  boot: string;
  version: number;
  executionId: string;
  requestId: string;
  callId: string;
  entryId: string;
  name: string;
  order: number;
  state: "drafting" | "drafted" | "promoted" | "discarded";
  argumentBytes: number;
  field?: string | null;
  head: string;
  tail: string;
}

export function isToolDraft(value: unknown): value is ToolDraft {
  if (typeof value !== "object" || value === null || Array.isArray(value)) return false;
  const draft = value as Record<string, unknown>;
  return (
    ["session", "boot", "executionId", "requestId", "callId", "entryId", "name"].every(
      (key) => typeof draft[key] === "string" && draft[key] !== "",
    ) &&
    ["head", "tail"].every((key) => typeof draft[key] === "string") &&
    (draft.field == null || typeof draft.field === "string") &&
    ["version", "order", "argumentBytes"].every(
      (key) => Number.isSafeInteger(draft[key]) && (draft[key] as number) >= 0,
    ) &&
    ["drafting", "drafted", "promoted", "discarded"].includes(draft.state as string)
  );
}
