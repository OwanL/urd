import { isId, isRecord, isSelection, isSubmission } from "../../chat/ChatState.ts";
import { maxUserImages } from "../../chat/user-images/ImagePaste.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { SubagentProviderConnectionIds } from "../../providers/subagents/SubagentProviderSelection.ts";
import type { SessionPreparation } from "../../sessions/SessionPreparation.ts";
import type { UserMessageSubmission } from "../../sessions/inputs/UserMessageSubmission.ts";

// Browser-local draft, separate from v9 workspace state and from materialized sessions.
export interface NewChatState {
  version: 1;
  text: string;
  textVersion: number;
  imageIds: readonly string[];
  selection: LlmSelection | null;
  workingDirectory: string | null;
  connectionIds?: SubagentProviderConnectionIds;
  preparation: DraftPreparation | null;
  attempt: FirstSendAttempt | null;
}

// The original PUT body never changes, even after a definitive refusal permits edits.
export interface DraftPreparation {
  sessionId: string;
  original: SessionPreparation;
  confirmed: boolean;
}

// Once submitting is persisted, an accepted first Send may exist at the host.
export interface FirstSendAttempt {
  original: UserMessageSubmission;
  textVersion: number;
  settings: SessionPreparation;
  phase: "preparing" | "submitting";
}

export function emptyNewChat(): NewChatState {
  return {
    version: 1,
    text: "",
    textVersion: 0,
    imageIds: [],
    selection: null,
    workingDirectory: null,
    preparation: null,
    attempt: null,
  };
}

export function decodeNewChat(raw: string): NewChatState | null {
  const value: unknown = JSON.parse(raw);
  if (!isRecord(value) || value.version !== 1) return null;
  const preparation = value.preparation;
  const attempt = value.attempt;
  if (
    typeof value.text !== "string" ||
    !isVersion(value.textVersion) ||
    !isImageIds(value.imageIds) ||
    !isSelection(value.selection) ||
    !isDirectory(value.workingDirectory) ||
    (value.connectionIds !== undefined && !isProviders(value.connectionIds)) ||
    (preparation !== null &&
      (!isRecord(preparation) ||
        !isId(preparation.sessionId) ||
        !isPreparation(preparation.original) ||
        typeof preparation.confirmed !== "boolean")) ||
    (attempt !== null &&
      (preparation === null ||
        !isRecord(attempt) ||
        !isVersion(attempt.textVersion) ||
        attempt.textVersion > value.textVersion ||
        !isPreparation(attempt.settings) ||
        !isSubmission(attempt.original) ||
        attempt.original.llmSelection === null ||
        (attempt.original.imageIds != null && !isImageIds(attempt.original.imageIds)) ||
        (attempt.phase !== "preparing" && attempt.phase !== "submitting")))
  )
    throw new TypeError("Invalid saved New chat draft or Send journal.");
  return value as unknown as NewChatState;
}

function isVersion(value: unknown): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}

function isImageIds(value: unknown): value is readonly string[] {
  return (
    Array.isArray(value) &&
    value.length <= maxUserImages &&
    value.every(isId) &&
    new Set(value).size === value.length
  );
}

function isDirectory(value: unknown): value is string | null {
  return value === null || isId(value);
}

function isProviders(value: unknown): value is SubagentProviderConnectionIds {
  return value === null || (Array.isArray(value) && value.every(isId));
}

function isPreparation(value: unknown): value is SessionPreparation {
  return isRecord(value) && isDirectory(value.workingDirectory) && isProviders(value.connectionIds);
}
