import type { SubagentProviderConnectionIds } from "../providers/subagents/SubagentProviderSelection.ts";

// Explicit settings frozen before the first Send; null asks the host for its directory default.
export interface SessionPreparation {
  readonly workingDirectory: string | null;
  readonly connectionIds: SubagentProviderConnectionIds;
}

// A prepared primary session has no tab until a message is accepted.
export interface SessionPreparationReceipt {
  readonly sessionId: string;
  readonly status: "prepared" | "visible";
}
