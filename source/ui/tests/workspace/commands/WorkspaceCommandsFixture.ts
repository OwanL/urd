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
import type { SessionClient } from "../../../src/sessions/SessionClient.ts";
import type {
  ContinuationReceipt,
  ContinuationSubmission,
} from "../../../src/sessions/inputs/Continuation.ts";
import type { CompactionReceipt } from "../../../src/sessions/inputs/Compaction.ts";
import type {
  UserMessageReceipt,
  UserMessageSubmission,
} from "../../../src/sessions/inputs/UserMessageSubmission.ts";
import {
  firstExecutionId,
  nextExecutionId,
  selection,
  sessionId,
  snapshot,
} from "../../support/fixtures/SessionSnapshots.ts";

type WorkspaceCommandClient = ConstructorParameters<typeof WorkspaceCommands>[0];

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
