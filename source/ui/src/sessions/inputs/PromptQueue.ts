import type { UserMessageSubmission } from "./UserMessageSubmission.ts";

export interface PromptQueue {
  readonly sessionId: string;
  readonly entries: readonly { readonly submission: UserMessageSubmission }[];
  readonly held: boolean;
}

// A successful receipt confirms durable acceptance, not delivery to the model.
export interface PromptQueueReceipt {
  readonly sessionId: string;
  readonly submission: UserMessageSubmission;
  readonly status: "queued" | "dispatched" | "removed";
}
