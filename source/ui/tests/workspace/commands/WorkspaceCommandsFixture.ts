import { WorkspaceCommands } from "../../../src/workspace/commands/WorkspaceCommands.ts";
import type {
  WorkspaceCommandAccess,
  WorkspaceCommandState,
} from "../../../src/workspace/commands/WorkspaceCommands.ts";
import { editDraft, newChat, type ChatState } from "../../../src/chat/ChatState.ts";
import {
  decodeWorkspace,
  emptyWorkspace,
  encodeWorkspace,
} from "../../../src/workspace/WorkspaceState.ts";
import type { WorkspaceState } from "../../../src/workspace/WorkspaceState.ts";
import type { LlmSelection } from "../../../src/providers/LlmSelection.ts";
import type { SessionClient } from "../../../src/sessions/SessionClient.ts";
import type {
  ContinuationReceipt,
  ContinuationSubmission,
} from "../../../src/sessions/inputs/Continuation.ts";
import type { SessionSnapshot } from "../../../src/sessions/SessionSnapshot.ts";
import type { CompactionReceipt } from "../../../src/sessions/inputs/Compaction.ts";
import type {
  UserMessageReceipt,
  UserMessageSubmission,
} from "../../../src/sessions/inputs/UserMessageSubmission.ts";

type WorkspaceCommandClient = ConstructorParameters<typeof WorkspaceCommands>[0];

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

export function fixture(): {
  read: () => WorkspaceState;
  reload: () => WorkspaceState;
  durable: () => WorkspaceState;
  access: WorkspaceCommandAccess;
  setWritable: (writable: boolean) => void;
} {
  let state = emptyWorkspace();
  state.tabs = [sessionId];
  state.activeId = sessionId;
  state.lastSelection = selection;
  state.chats[sessionId] = editDraft(newChat(selection), "submitted text");
  let writable = true;
  let persisted = encodeWorkspace(state);
  let durable = state;
  const persist = (next: WorkspaceState) => {
    state = next;
    if (!writable) return false;
    persisted = encodeWorkspace(next);
    durable = next;
    return true;
  };
  return {
    read: () => state,
    reload: () => {
      state = decodeWorkspace(persisted);
      return state;
    },
    durable: () => durable,
    setWritable: (next) => {
      writable = next;
    },
    access: {
      read: () => state,
      save: persist,
      updateChat: (id, update, lastSelection) => {
        const previous = state.chats[id];
        if (!previous) return false;
        return persist({
          ...state,
          lastSelection: lastSelection ?? state.lastSelection,
          chats: { ...state.chats, [id]: update(previous) },
        });
      },
      canPersist: () => true,
    },
  };
}

export function commands(
  access: WorkspaceCommandAccess,
  client: WorkspaceCommandClient,
  onState: (state: WorkspaceCommandState) => void = () => {},
): WorkspaceCommands {
  return new WorkspaceCommands(client, access, onState, () => {});
}

export function continuableSnapshot(overrides: Partial<SessionSnapshot> = {}): SessionSnapshot {
  return snapshot({
    canContinue: true,
    lastSettlement: { executionId: firstExecutionId, outcome: "completed" },
    ...overrides,
  });
}

// Older tabs can still hold a direct Send awaiting a receipt, including a not-sent resend.
export function withPendingSubmission(
  chat: ChatState,
  original: UserMessageSubmission,
  preserveDraft = false,
): ChatState {
  return {
    ...chat,
    pending: {
      original,
      draftVersion: chat.draftVersion,
      draftImagesVersion: chat.draftImagesVersion,
      status: "sending",
      ...(preserveDraft ? { preserveDraft: true } : {}),
    },
  };
}

export function receipt(submission: UserMessageSubmission): UserMessageReceipt {
  return {
    sessionId,
    submission,
    acceptance: "accepted",
    refusalReason: null,
    executionId: firstExecutionId,
  };
}

export function continuationReceipt(submission: ContinuationSubmission): ContinuationReceipt {
  return {
    sessionId,
    operationId: submission.operationId,
    executionId: submission.operationId,
  };
}

export function compactionReceipt(
  operationId: string,
  outcome: CompactionReceipt["outcome"] = "completed",
): CompactionReceipt {
  return { executionId: operationId, outcome };
}

export function emptyClient(
  submitMessage: SessionClient["submitMessage"] = async () => {
    throw new Error("Unexpected Send");
  },
  stopExecution: SessionClient["stopExecution"] = async (_id, executionId, action) => ({
    executionId,
    status: "requested",
    outcome: null,
    action,
    interruptId: action === "interrupt" ? nextExecutionId : null,
  }),
): WorkspaceCommandClient {
  return {
    closeSession: async () => {
      throw new Error("Unexpected close");
    },
    submitMessage,
    getMessageReceipt: async () => null,
    getMessageContent: async () => {
      throw new Error("Unexpected message read");
    },
    editMessage: async () => {
      throw new Error("Unexpected edit");
    },
    getMessageEditReceipt: async () => null,
    enqueuePrompt: async () => {
      throw new Error("Unexpected queue submission");
    },
    getPromptQueueReceipt: async () => null,
    continueSession: async (_id, submission) => continuationReceipt(submission),
    getContinuationReceipt: async () => null,
    startCompaction: async () => {
      throw new Error("Unexpected compaction");
    },
    cancelCompaction: async () => {
      throw new Error("Unexpected cancellation");
    },
    setSubagentProviders: async (_id, connectionIds) => ({ connectionIds }),
    getCompactionOperation: async () => null,
    removePendingInput: async () => true,
    getSnapshot: async () => snapshot(),
    stopExecution,
    interruptStart: async () => {
      throw new Error("Unexpected start interrupt");
    },
    resumePromptQueue: async () => {
      throw new Error("Unexpected queue resume");
    },
    getPromptQueueResumeReceipt: async () => null,
  };
}

export { deferred } from "../../support/Deferred.ts";

export async function withVisibleDocument<T>(action: () => Promise<T>): Promise<T> {
  const previous = Object.getOwnPropertyDescriptor(globalThis, "document");
  Object.defineProperty(globalThis, "document", {
    configurable: true,
    value: { hidden: false },
  });
  try {
    return await action();
  } finally {
    if (previous) Object.defineProperty(globalThis, "document", previous);
    else Reflect.deleteProperty(globalThis, "document");
  }
}
