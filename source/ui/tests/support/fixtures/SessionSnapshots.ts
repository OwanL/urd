import type { LlmSelection } from "../../../src/providers/LlmSelection.ts";
import type { SessionSnapshot } from "../../../src/sessions/SessionSnapshot.ts";

export const sessionId = "10000000-0000-0000-0000-000000000001";
export const firstExecutionId = "20000000-0000-0000-0000-000000000002";
export const nextExecutionId = "20000000-0000-0000-0000-000000000003";
export const selection: LlmSelection = {
  connection: {
    id: "50000000-0000-0000-0000-000000000005",
    name: "Saved provider",
    route: "custom",
    api: "openAIResponses",
    endpoint: "http://127.0.0.1:1234/v1/",
    authentication: "none",
  },
  modelId: "model-id",
  family: "other",
  supportsImages: false,
  contextWindow: null,
  reasoningEffort: null,
};

export function snapshot(overrides: Partial<SessionSnapshot> = {}): SessionSnapshot {
  return {
    sessionId,
    historyRevision: 7,
    workingDirectory: null,
    canChangeWorkingDirectory: true,
    admissionFenced: false,
    canContinue: false,
    canCompact: true,
    unsettledExecutionId: null,
    stopRequested: false,
    lastSettlement: null,
    latestLlmSelection: selection,
    firstUserPreview: null,
    title: null,
    pruning: null,
    pendingInputs: [],
    ...(overrides.unsettledExecutionId && !overrides.stopRequested
      ? { stopAction: overrides.pauses?.length ? "endPaused" : "interrupt" }
      : {}),
    ...overrides,
  };
}

export function continuableSnapshot(overrides: Partial<SessionSnapshot> = {}): SessionSnapshot {
  return snapshot({
    canContinue: true,
    lastSettlement: { executionId: firstExecutionId, outcome: "completed" },
    ...overrides,
  });
}
