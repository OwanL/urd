import type { IconName } from "../../../controls/Icon.tsx";
import type { ToolCallTranscript } from "../../../sessions/transcript/Messages.ts";
import type { ToolRowStatus } from "./ToolRowPresentation.ts";

export interface InspectionSource {
  readonly focusAnchor?: HTMLElement;
  readonly requestId: string;
  readonly callId: string;
  readonly returned: boolean;
  readonly payloadFinished: boolean;
  readonly resultStamp: string;
  readonly label: string;
  readonly iconName: IconName;
  readonly toolName: string | null;
  readonly target: string | null;
  readonly status: ToolRowStatus;
  readonly elapsedMs: number | null;
}

export interface InspectionTarget extends InspectionSource {
  readonly id: number;
  readonly anchor: HTMLElement;
  readonly historyRevision: number;
  readonly touchOpen: boolean;
  readonly focusOpen: boolean;
}

export interface PreviewIdentity {
  readonly id: number;
  readonly requestId: string;
  readonly callId: string;
  readonly historyRevision: number;
  readonly payloadFinished: boolean;
  readonly returned: boolean;
}

export type Preview =
  | (PreviewIdentity & { readonly state: "loading" })
  | (PreviewIdentity & { readonly state: "ready"; readonly transcript: ToolCallTranscript })
  | (PreviewIdentity & { readonly state: "missing" })
  | (PreviewIdentity & { readonly state: "error" });
