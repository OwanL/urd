import type {
  MarkdownElementKind,
  MarkdownSourceMapping,
  MarkdownSourceRange,
  MarkdownTextKind,
  MarkdownValueKind,
} from "../../markdown-rendering/MarkdownRenderModel.ts";
import type { ToolDraft } from "../SessionEvents.ts";
import type { SessionMetricsValue } from "../SessionMetrics.ts";
import type { SessionSnapshot } from "../SessionSnapshot.ts";
import type {
  ToolCallLabel,
  TranscriptEntryDescriptor,
  TranscriptEntryRef,
  TranscriptPositionSummary,
} from "./Messages.ts";

export interface ProjectedTranscriptAnchor {
  readonly kind: "anchor";
  readonly entry: TranscriptEntryRef;
  readonly utf8Offset: number;
  readonly before?: boolean;
}

export type ProjectedTranscriptTarget =
  | { readonly kind: "tail" }
  | ProjectedTranscriptAnchor
  | { readonly kind: "fraction"; readonly fraction: number }
  | { readonly kind: "before" | "after"; readonly cursor: string };

export interface ProjectedTranscriptPosition {
  readonly target: ProjectedTranscriptAnchor | null;
  readonly viewportOffset: number;
  readonly followsLatest: boolean;
}

export interface ProjectedTranscriptMarkdown {
  readonly id: string;
  readonly representationVersion: number;
  readonly identity: { entryId: string; messageId: string; entryOrder: number };
  readonly order: number;
  readonly kind: "markdown";
  readonly source: MarkdownSourceRange;
  readonly contentStamp: string;
  readonly geometry: { textUtf8Bytes: number; lineBreaks: number };
  readonly contexts: readonly ProjectedMarkdownContext[];
  readonly text: readonly ProjectedMarkdownText[];
  readonly values: readonly ProjectedMarkdownValue[];
}

export interface ProjectedMarkdownContext {
  readonly kind: MarkdownElementKind | "html";
  readonly sourceStart: number;
  readonly parent?: number;
  readonly textStart?: number;
  readonly position?: number;
  readonly detail?: number;
  readonly flags?: string;
}

export interface ProjectedMarkdownText {
  readonly context: number;
  readonly kind: MarkdownTextKind;
  readonly text: string;
  readonly source: MarkdownSourceRange;
  readonly mapping?: MarkdownSourceMapping;
  readonly part?: number;
  readonly continued?: boolean;
}

export interface ProjectedMarkdownValue {
  readonly context: number;
  readonly kind: MarkdownValueKind;
  readonly text: string;
  readonly source: MarkdownSourceRange;
  readonly key?: string | null;
}

export interface ProjectedTranscriptBlock {
  readonly id: string;
  readonly entryOrder: number;
  readonly kind:
    | "markdown"
    | "user"
    | "text"
    | "tool"
    | "toolCompletion"
    | "compaction"
    | "workedFor";
  readonly markdown?: ProjectedTranscriptMarkdown | null;
}

export interface ProjectedTranscriptRow {
  readonly entryOrder: number;
  readonly entry: TranscriptEntryDescriptor;
  readonly toolLabel: ToolCallLabel | null;
  readonly child: {
    readonly sessionId: string;
    readonly title: string | null;
    readonly modelId: string | null;
    readonly costUsd: number | null;
    readonly costPartial: boolean;
  } | null;
  readonly fold: {
    readonly firstOrder: number;
    readonly answerOrder: number;
    readonly workingMs: number | null;
  } | null;
  readonly managedImages: readonly {
    readonly key: string;
    readonly byteLength: number;
    readonly width: number | null;
    readonly height: number | null;
  }[];
}

export interface ProjectedTranscriptBlockVersion {
  readonly id: string;
  readonly contentStamp: string;
}

export type ProjectedTranscriptBlockBody = ProjectedTranscriptBlock &
  ProjectedTranscriptBlockVersion;

interface ProjectedWindowMetadata {
  readonly state: TranscriptPositionSummary;
  readonly formatterVersion: number;
  readonly rows: readonly ProjectedTranscriptRow[];
  readonly hasBefore: boolean;
  readonly hasAfter: boolean;
  readonly workVersion?: number | null;
}

interface ProjectedWindowPart extends ProjectedWindowMetadata {
  readonly blockCount: number;
  readonly blocks: readonly (ProjectedTranscriptBlockBody | ProjectedTranscriptBlockVersion)[];
}

export interface ProjectedTranscriptWindow extends ProjectedWindowMetadata {
  readonly blocks: readonly ProjectedTranscriptBlock[];
  readonly supportValues: ReadonlyMap<string, string>;
  readonly openWork?: ReadonlySet<string>;
  readonly anchor: ProjectedTranscriptAnchor | null;
  readonly beforeCursor: string | null;
  readonly afterCursor: string | null;
}

export interface ProjectedTranscriptCursor {
  readonly epoch: string;
  readonly historyRevision: number;
  readonly sequence: number;
}

export interface ProjectedTranscriptWatch {
  readonly version: 3;
  readonly session: string;
  readonly requestId: string;
  readonly target: ProjectedTranscriptTarget;
  readonly viewportHeight: number;
  readonly viewportWidth: number;
  readonly foldGeneration?: number;
  readonly openWork?: readonly string[];
  readonly resume?: ProjectedTranscriptCursor;
  readonly knownBlocks?: readonly ProjectedTranscriptBlockVersion[];
  readonly retainedBoards?: readonly {
    readonly session: string;
    readonly historyRevision: number;
    readonly ordinals: readonly number[];
  }[];
  readonly retryExact?: true;
  readonly timing?: true;
}

export interface SimpleTranscriptWatch extends Omit<
  ProjectedTranscriptWatch,
  "version" | "resume" | "knownBlocks" | "retryExact" | "timing"
> {
  readonly version: 4;
  readonly command: number;
  readonly retainedBlocks?: {
    readonly historyRevision: number;
    readonly formatterVersion: number;
    readonly blocks: readonly ProjectedTranscriptBlockVersion[];
  };
  readonly retry?: true;
}

export interface SimpleTranscriptClear {
  readonly version: 4;
  readonly command: number;
}

export type ProjectedTranscriptEventName =
  | "transcriptSnapshot"
  | "transcriptDelta"
  | "transcriptHeartbeat"
  | "transcriptProjection"
  | "transcriptInvalidate"
  | "transcriptReset";

export interface ProjectedTranscriptRebuild {
  readonly error: string | null;
  readonly retryable: boolean;
}

export interface ProjectedTranscriptSupportManifest {
  readonly id: string;
  readonly byteLength: number;
}

export interface ProjectedTranscriptFrame extends ProjectedTranscriptCursor {
  readonly session: string;
  readonly requestId: string;
  readonly formatterVersion: number;
  readonly target?: ProjectedTranscriptTarget;
  readonly anchor?: ProjectedTranscriptAnchor | null;
  readonly beforeCursor?: string | null;
  readonly afterCursor?: string | null;
  readonly partIndex?: number;
  readonly partCount?: number;
  readonly window?: ProjectedWindowPart | null;
  readonly support?: ProjectedTranscriptSupportManifest;
  readonly baseSequence?: number;
  readonly watermark?: string;
  readonly rowStamp?: string;
  readonly replaceRange?: { readonly start: number; readonly deleteCount: number };
  readonly snapshot?: SessionSnapshot | null;
  readonly snapshotVersion?: number;
  readonly questionsVersion?: number;
  readonly drafts?: readonly ToolDraft[] | null;
  readonly metrics?: SessionMetricsValue | null;
  readonly placedInputIds?: readonly string[];
  readonly reason?: string | null;
  readonly projection?: ProjectedTranscriptRebuild;
  readonly invalidatedSessions?: readonly string[];
}

export function isProjectedTranscriptEvent(name: string): name is ProjectedTranscriptEventName {
  return (
    name === "transcriptSnapshot" ||
    name === "transcriptDelta" ||
    name === "transcriptHeartbeat" ||
    name === "transcriptProjection" ||
    name === "transcriptInvalidate" ||
    name === "transcriptReset"
  );
}

export function isProjectedTranscriptFrame(
  data: Record<string, unknown>,
): data is Record<string, unknown> & ProjectedTranscriptFrame {
  return (
    typeof data.session === "string" &&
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

function isRebuild(value: unknown): value is ProjectedTranscriptRebuild {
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
