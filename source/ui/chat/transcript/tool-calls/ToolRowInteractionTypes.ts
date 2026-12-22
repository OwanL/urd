import type { IconName } from "../../../controls/Icon.tsx";
import type { TranscriptMarkdown } from "../../../sessions/transcript/TranscriptProtocol.ts";
import type { ToolRowStatus } from "./ToolRowPresentation.ts";

export interface InspectionSource {
  readonly requestId: string;
  readonly callId: string;
  readonly returned: boolean;
  readonly resultStamp: string;
  readonly label: string;
  readonly iconName: IconName;
  readonly toolName: string | null;
  readonly target: string | null;
  readonly status: ToolRowStatus;
  readonly elapsedMs: number | null;
  readonly fallbackText?: string | undefined;
  readonly fallbackMarkdown?: TranscriptMarkdown | null | undefined;
}

export interface InspectionTarget extends InspectionSource {
  readonly id: number;
  readonly anchor: HTMLElement;
  readonly historyRevision: number;
  readonly pinned: boolean;
  readonly focusOpen: boolean;
}
