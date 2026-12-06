import type { ToolCallTranscript } from "../../../sessions/transcript/Messages.ts";

export interface InspectionSource {
  readonly requestId: string;
  readonly callId: string;
  readonly returned: boolean;
  readonly payloadFinished: boolean;
  readonly resultStamp: string;
  readonly label: string;
}

export interface InspectionTarget extends InspectionSource {
  readonly kind: "inspection";
  readonly id: number;
  readonly anchor: HTMLElement;
  readonly historyRevision: number;
  readonly pinned: boolean;
}

export interface MenuTarget {
  readonly kind: "menu";
  readonly id: number;
  readonly anchor: HTMLElement;
  readonly path: string;
}

export type ActiveTarget = InspectionTarget | MenuTarget;
export interface PreviewIdentity {
  readonly id: number;
  readonly requestId: string;
  readonly callId: string;
  readonly historyRevision: number;
  readonly payloadFinished: boolean;
}

export type Preview =
  | (PreviewIdentity & { readonly state: "loading" })
  | (PreviewIdentity & { readonly state: "ready"; readonly transcript: ToolCallTranscript })
  | (PreviewIdentity & { readonly state: "missing" })
  | (PreviewIdentity & { readonly state: "error" });
export type CopyState = "idle" | "copying" | "copied" | "error";
