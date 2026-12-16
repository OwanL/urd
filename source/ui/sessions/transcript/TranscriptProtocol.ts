import type {
  MarkdownElementKind,
  MarkdownSourceMapping,
  MarkdownSourceRange,
  MarkdownTextKind,
  MarkdownValueKind,
} from "../../markdown-rendering/MarkdownRenderModel.ts";
import { isToolDraft, type ToolDraft } from "../ToolDraft.ts";
import type { PrepassSummary } from "./Prepass.ts";
import type { SessionMetricsValue } from "../SessionMetrics.ts";
import type { SessionSnapshot } from "../SessionSnapshot.ts";
import type {
  ToolCallLabel,
  TranscriptEntryDescriptor,
  TranscriptEntryRef,
  TranscriptPositionSummary,
  UserImage,
} from "./Messages.ts";

export interface TranscriptAnchor {
  readonly kind: "anchor";
  readonly entry: TranscriptEntryRef;
  readonly utf8Offset: number;
  readonly before?: boolean;
}

export type TranscriptTarget =
  | { readonly kind: "tail" }
  | TranscriptAnchor
  | { readonly kind: "fraction"; readonly fraction: number }
  | { readonly kind: "before" | "after"; readonly cursor: string };

export interface TranscriptPosition {
  readonly target: TranscriptAnchor | null;
  readonly viewportOffset: number;
  readonly followsLatest: boolean;
}

export interface TranscriptMarkdown {
  readonly id: string;
  readonly representationVersion: number;
  readonly identity: { entryId: string; messageId: string; entryOrder: number };
  readonly order: number;
  readonly kind: "markdown";
  readonly source: MarkdownSourceRange;
  readonly contentStamp: string;
  readonly geometry: { textUtf8Bytes: number; lineBreaks: number };
  readonly contexts: readonly TranscriptMarkdownContext[];
  readonly text: readonly TranscriptMarkdownText[];
  readonly values: readonly TranscriptMarkdownValue[];
}

export interface PendingUserMessagePresentation {
  readonly markdown: readonly TranscriptMarkdown[];
  readonly images: readonly UserImage[];
  readonly truncated: boolean;
}

export interface TranscriptMarkdownContext {
  readonly kind: MarkdownElementKind | "html";
  readonly sourceStart: number;
  readonly parent?: number;
  readonly textStart?: number;
  readonly position?: number;
  readonly detail?: number;
  readonly flags?: string;
}

export interface TranscriptMarkdownText {
  readonly context: number;
  readonly kind: MarkdownTextKind;
  readonly text: string;
  readonly source: MarkdownSourceRange;
  readonly mapping?: MarkdownSourceMapping;
  readonly part?: number;
  readonly continued?: boolean;
}

export interface TranscriptMarkdownValue {
  readonly context: number;
  readonly kind: MarkdownValueKind;
  readonly text: string;
  readonly source: MarkdownSourceRange;
}

export interface TranscriptBlock {
  readonly id: string;
  readonly contentStamp: string;
  readonly entryOrder: number;
  readonly kind:
    | "markdown"
    | "user"
    | "text"
    | "tool"
    | "toolCompletion"
    | "compaction"
    | "workedFor";
  readonly markdown?: TranscriptMarkdown | null;
}

export interface TranscriptRow {
  readonly entryOrder: number;
  readonly prefixWeight?: number;
  readonly weight?: number;
  readonly entry: TranscriptEntryDescriptor;
  readonly toolLabel: ToolCallLabel | null;
  readonly child: {
    readonly sessionId: string;
    readonly title: string | null;
    readonly modelId: string | null;
    readonly costUsd: number | null;
    readonly costPartial: boolean;
  } | null;
  readonly preparationInWork?: readonly string[] | null;
  readonly fold: {
    readonly firstOrder: number;
    readonly answerOrder: number;
    readonly workingMs: number | null;
    readonly preparation?: readonly PrepassSummary[] | null;
  } | null;
  readonly managedImages: readonly {
    readonly key: string;
    readonly byteLength: number;
    readonly width: number | null;
    readonly height: number | null;
  }[];
}

export interface TranscriptBlockVersion {
  readonly id: string;
  readonly contentStamp: string;
}

interface TranscriptWindowMetadata {
  readonly state: TranscriptPositionSummary;
  readonly formatterVersion: number;
  readonly rows: readonly TranscriptRow[];
  readonly hasBefore: boolean;
  readonly hasAfter: boolean;
  readonly workVersion?: number | null;
}

export interface TranscriptReplaceRange {
  readonly start: number;
  readonly deleteCount: number;
}

interface TranscriptWindowPart extends TranscriptWindowMetadata {
  readonly rowRange?: TranscriptReplaceRange;
  readonly blockCount: number;
  readonly blocks: readonly (TranscriptBlock | TranscriptBlockVersion)[];
}

export interface TranscriptWindow extends TranscriptWindowMetadata {
  readonly blocks: readonly TranscriptBlock[];
  readonly openWork?: ReadonlySet<string>;
  readonly anchor: TranscriptAnchor | null;
  readonly beforeCursor: string | null;
  readonly afterCursor: string | null;
}

export interface TranscriptCursor {
  readonly epoch: string;
  readonly historyRevision: number;
  readonly sequence: number;
}

export const maximumViewportBlocks = 192;
export const maximumReusedBlocks = 96;

export interface TranscriptCoverageRequest {
  readonly maximumBlocks: number;
  readonly beforeBlocks: number;
}

export interface TranscriptWatch {
  readonly version: 4;
  readonly command: number;
  readonly session: string;
  readonly root?: string;
  readonly requestId: string;
  readonly target: TranscriptTarget;
  readonly viewportHeight: number;
  readonly viewportWidth: number;
  readonly coverage?: TranscriptCoverageRequest;
  readonly rowSplices?: true;
  readonly foldGeneration?: number;
  readonly openWork?: readonly string[];
  readonly retainedBoards?: readonly {
    readonly session: string;
    readonly root?: string;
    readonly historyRevision: number;
    readonly ordinals: readonly number[];
  }[];
  readonly retainedBlocks?: {
    readonly historyRevision: number;
    readonly formatterVersion: number;
    readonly blocks: readonly TranscriptBlockVersion[];
  };
  readonly retry?: true;
}

export interface TranscriptClear {
  readonly version: 4;
  readonly command: number;
}

export type TranscriptEventName =
  | "transcriptSnapshot"
  | "transcriptDelta"
  | "transcriptHeartbeat"
  | "transcriptProjection"
  | "transcriptInvalidate"
  | "transcriptReset";

export interface TranscriptRebuild {
  readonly error: string | null;
  readonly retryable: boolean;
}

export interface TranscriptFrame extends TranscriptCursor {
  readonly session: string;
  readonly requestId: string;
  readonly formatterVersion: number;
  readonly target?: TranscriptTarget;
  readonly anchor?: TranscriptAnchor | null;
  readonly beforeCursor?: string | null;
  readonly afterCursor?: string | null;
  readonly partIndex?: number;
  readonly partCount?: number;
  readonly window?: TranscriptWindowPart | null;
  readonly baseSequence?: number;
  readonly watermark?: string;
  readonly rowStamp?: string;
  readonly replaceRange?: TranscriptReplaceRange;
  readonly snapshot?: SessionSnapshot | null;
  readonly snapshotVersion?: number;
  readonly questionsVersion?: number;
  readonly drafts?: readonly ToolDraft[] | null;
  readonly metrics?: SessionMetricsValue | null;
  readonly placedInputIds?: readonly string[];
  readonly reason?: string | null;
  readonly projection?: TranscriptRebuild;
  readonly invalidatedSessions?: readonly string[];
}

export function isTranscriptEvent(name: string): name is TranscriptEventName {
  return (
    name === "transcriptSnapshot" ||
    name === "transcriptDelta" ||
    name === "transcriptHeartbeat" ||
    name === "transcriptProjection" ||
    name === "transcriptInvalidate" ||
    name === "transcriptReset"
  );
}

export function isTranscriptFrame(
  data: Record<string, unknown>,
): data is Record<string, unknown> & TranscriptFrame {
  return (
    typeof data.session === "string" &&
    (data.drafts === undefined ||
      data.drafts === null ||
      (Array.isArray(data.drafts) &&
        data.drafts.every((draft) => isToolDraft(draft) && draft.session === data.session))) &&
    typeof data.requestId === "string" &&
    typeof data.epoch === "string" &&
    isCounter(data.sequence) &&
    isCounter(data.historyRevision) &&
    isCounter(data.formatterVersion) &&
    (data.projection === undefined || isRebuild(data.projection)) &&
    (data.invalidatedSessions === undefined ||
      (Array.isArray(data.invalidatedSessions) &&
        data.invalidatedSessions.length <= 2 &&
        data.invalidatedSessions.every((id) => typeof id === "string" && id.length === 36))) &&
    (data.placedInputIds === undefined ||
      (Array.isArray(data.placedInputIds) &&
        data.placedInputIds.length <= 32 &&
        data.placedInputIds.every((id) => typeof id === "string" && id.length === 36)))
  );
}

function isRebuild(value: unknown): value is TranscriptRebuild {
  return (
    typeof value === "object" &&
    value !== null &&
    "error" in value &&
    (value.error === null || typeof value.error === "string") &&
    "retryable" in value &&
    typeof value.retryable === "boolean"
  );
}

export function isCounter(value: unknown): value is number {
  return typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
}
