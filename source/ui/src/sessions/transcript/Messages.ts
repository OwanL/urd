import type { CompactionReason } from "../inputs/Compaction.ts";
import type { ExecutionOutcome } from "../SessionExecutionResult.ts";
import type { ResponseHeaderInfo, PrepassSummary } from "./Prepass.ts";
import type { TranscriptMarkdown } from "./TranscriptProtocol.ts";

// Identifies one message within a session's history revision.
export interface MessageRef {
  readonly executionId: string;
  readonly messageId: string;
  readonly role: MessageRole;
  readonly historyRevision: number;
}

// Entry order is observed order, not request order or a displayed rank.
export type TranscriptEntryKind = "user" | "text" | "tool" | "toolCompletion" | "compaction";

export interface TranscriptEntryRef {
  readonly executionId: string;
  readonly entryId: string;
  readonly kind: TranscriptEntryKind;
  readonly historyRevision: number;
}

export interface TranscriptEntryDescriptor {
  readonly entry: TranscriptEntryRef;
  readonly createdAt: string | null;
  readonly text: TranscriptTextFacts | null;
  readonly tool: TranscriptToolFacts | null;
  readonly compaction?: TranscriptCompactionFacts;
  // Response-header and preparation facts anchor only to boundary entries.
  readonly response?: ResponseHeaderInfo;
  readonly preparation?: readonly PrepassSummary[];
  // Only on the failed execution's last message, not the last row of each window.
  readonly executionError?: string;
  // Present on user entries that present another agent's question.
  readonly agentQuestion?: { readonly senderTitle: string | null } | null;
  readonly images?: readonly UserImage[] | null;
}

export interface UserImage {
  readonly imageId: string;
  readonly width: number;
  readonly height: number;
}

export interface TranscriptCompactionFacts {
  readonly reason: CompactionReason;
  readonly estimatedContextTokensBefore: number;
  readonly estimatedContextTokensAfter: number;
}

export interface TranscriptTextFacts {
  readonly from: MessageContentCursor;
  readonly availableThrough: MessageContentCursor;
  readonly isClosed: boolean;
  readonly finalOutputCommitted: boolean;
}

export interface TranscriptToolFacts {
  readonly requestId: string;
  readonly callId: string;
  readonly name: string | null;
  readonly started: boolean;
  readonly interrupted: boolean;
  readonly background: boolean;
  readonly batchedWithPrevious: boolean;
  readonly batchedWithNext: boolean;
  readonly outcome: ExecutionOutcome | null;
  readonly isClosed: boolean;
  readonly startedAt: string | null;
  readonly endedAt: string | null;
}

export interface ToolCallTranscript {
  readonly input: string;
  readonly output: string | null;
  // UTF-16 offset of the body in timed tool output; legacy results omit it.
  readonly outputBodyOffset?: number | undefined;
  readonly truncated: boolean;
  readonly inputTruncated?: boolean | undefined;
  readonly outputTruncated?: boolean | undefined;
  readonly outputMarkdown?: readonly TranscriptMarkdown[] | null | undefined;
  readonly askUserMarkdown?: {
    readonly question: readonly TranscriptMarkdown[] | null;
    readonly context: readonly TranscriptMarkdown[] | null;
    readonly choices: readonly (readonly TranscriptMarkdown[] | null)[];
  } | null;
  readonly projectionFinal: boolean;
  readonly inputTokens: number | null;
  readonly outputTokens: number | null;
}

export interface ToolCallLabel {
  readonly icon:
    | "terminal"
    | "read"
    | "write"
    | "edit"
    | "browser"
    | "webRead"
    | "webSearch"
    | "listAgents"
    | "listPending"
    | "cancelPending"
    | "skill"
    | "askUser"
    | "askAgent"
    | "answerAgent"
    | "generic";
  readonly title: string;
  readonly detail: string | null;
  readonly path: string | null;
}

export interface TranscriptPositionSummary {
  readonly sessionId: string;
  readonly historyRevision: number;
  readonly positionVersion: number;
  readonly entryCount: number;
  readonly totalWeight: number;
}

export interface TranscriptPosition {
  readonly executionId: string;
  readonly entryId: string;
  readonly kind: TranscriptEntryKind;
  readonly historyRevision: number;
  readonly rank: number;
  readonly weight: number;
  readonly prefixWeight: number;
}

// Who wrote a displayed message.
export type MessageRole = "user" | "assistant";

// A segment-local UTF-8 byte position, not a JavaScript string index.
export interface MessageContentCursor {
  readonly message: MessageRef;
  readonly segmentIndex: number;
  readonly utf8Offset: number;
}

// One bounded content page; closed output is distinct from settled execution.
export interface MessageContentPage {
  readonly from: MessageContentCursor;
  readonly text: string;
  readonly next: MessageContentCursor;
  readonly availableThrough: MessageContentCursor;
  readonly hasMore: boolean;
  readonly isClosed: boolean;
  readonly finalOutputCommitted: boolean;
}
