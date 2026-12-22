import type { ActivityPhase } from "../../sessions/SessionActivity.ts";
import type {
  BackgroundTools,
  SessionSnapshot,
  WorkingTimePart,
} from "../../sessions/SessionSnapshot.ts";
import type { TranscriptPublication } from "../../sessions/transcript/TranscriptSync.ts";

const toolActivity = new Map([
  ["bash", "Running command"],
  ["read", "Reading file"],
  ["write", "Writing file"],
  ["edit", "Editing file"],
  ["browser", "Using browser"],
  ["web_search", "Searching the web"],
  ["web_read", "Reading web page"],
  ["subagent", "Waiting for subagent"],
  ["ask_agent", "Waiting for agent reply"],
]);

export function backgroundWaitLabel(tools: BackgroundTools | null | undefined): string {
  const names = tools?.names.filter((name) => name !== "ask_user") ?? [];
  if (!names.length) return "Waiting for background tools";
  const additionalCount = tools?.additionalCount ?? 0;
  if (!additionalCount && names.every((name) => name === "subagent"))
    return names.length === 1 ? "Waiting for subagent" : `Waiting for ${names.length} subagents`;
  if (!additionalCount && names.every((name) => name === "bash"))
    return names.length === 1 ? "Waiting for command" : `Waiting for ${names.length} commands`;
  if (names.length > 2) return `Waiting for ${names.length + additionalCount} background tools`;
  return `Waiting on ${names.join(", ")}${additionalCount ? "…" : ""}`;
}

// Use the current measured phase, not the last entry (which may be long finished).
export function runActivity(
  publication: Pick<TranscriptPublication, "snapshot" | "drafts"> | null,
): ActivityPhase | null {
  if (!publication) return null;
  const { snapshot } = publication;
  if (
    !snapshot?.unsettledExecutionId ||
    snapshot.stopRequested ||
    snapshot.admissionFenced ||
    snapshot.requiresRecovery ||
    snapshot.pauses?.length
  )
    return null;
  // A direct question or a provider pause can suspend the clock without settling the run.
  const part = snapshot.workingTime?.breakdown?.active;
  if (!part) return snapshot.auxiliaryWait ?? null;
  if (part.startedAt !== snapshot.workingTime.startedAt || part.kind === "ask_user") return null;
  const label = phaseLabel(part, snapshot, publication.drafts);
  return { label, startedAt: part.startedAt };
}

export interface QuietPhase extends ActivityPhase {
  readonly awaitingFirstBlock?: boolean;
}

// Keep the execution live for row clocks even when output is its own feedback.
export function quietPhase(
  activity: ActivityPhase | null,
  snapshot: SessionSnapshot | null | undefined,
): QuietPhase | null {
  const part = snapshot?.workingTime?.breakdown?.active;
  if (snapshot?.pendingResponse?.preparation.some(({ state }) => state === "running")) return null;
  if (part?.category === "model" && part.kind === "toolCallsAndData") return null;
  // Generation can begin with whitespace. Let the transcript yield to the first rendered block.
  if (
    activity &&
    part?.category === "model" &&
    part.kind === "generation" &&
    !snapshot?.isCompacting
  )
    return { ...activity, label: "Waiting for model", awaitingFirstBlock: true };
  return activity;
}

function phaseLabel(
  part: WorkingTimePart,
  snapshot: SessionSnapshot,
  drafts: TranscriptPublication["drafts"],
): string {
  if (snapshot.isCompacting) return "Compacting history";
  if (part.category === "backgroundWait") return backgroundWaitLabel(snapshot.backgroundTools);
  if (part.category === "tools")
    return part.overlap ? "Running tools" : (toolActivity.get(part.kind ?? "") ?? "Running tool");
  if (part.category === "retryWait")
    return part.kind === "retryDelay" ? "Waiting to retry" : "Waiting for provider";
  if (part.category === "model") {
    switch (part.kind) {
      case "waitingForResponse":
        return "Waiting for model";
      case "reasoning":
        return "Reasoning";
      case "generation":
        return "Writing response";
      case "historyCompaction":
        return "Compacting history";
      case "toolCallsAndData":
        return drafts.some(
          (draft) =>
            draft.executionId === snapshot.unsettledExecutionId && draft.state === "drafting",
        )
          ? "Drafting tool call"
          : "Receiving model response";
    }
  }
  return snapshot.pendingResponse ? "Preparing response" : "Working";
}
