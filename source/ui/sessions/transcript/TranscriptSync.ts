import type {
  ChatView,
  ProjectedTranscriptSync,
  TranscriptView,
} from "./ProjectedTranscriptSync.ts";
import type { ProjectedTranscriptWindow } from "./ProjectedTranscriptProtocol.ts";

export interface TranscriptPublication extends Omit<TranscriptView, "support"> {
  readonly rowStamp?: string;
}

export interface TranscriptChatView extends Omit<ChatView, "ready" | "staging"> {
  readonly ready: TranscriptPublication | null;
  readonly staging: TranscriptPublication | null;
}

// Workspace and the renderer share this seam during the v3/v4 pilot.
export interface TranscriptSync extends Pick<
  ProjectedTranscriptSync,
  | "listen"
  | "select"
  | "forget"
  | "seek"
  | "toggleFold"
  | "retry"
  | "refresh"
  | "setPosition"
  | "apply"
  | "receive"
> {
  read(session: string): TranscriptChatView;
  canApply?(session: string, window: ProjectedTranscriptWindow): boolean;
  failLayout?(session: string, window: ProjectedTranscriptWindow): void;
}

export function measureTranscriptViewport() {
  // Use the dimensions that the keyed candidate will occupy, including scrollbar gutter.
  const stack = document.querySelector(".projected-chat-stack");
  const area =
    stack?.querySelector("#chat-view .projected-transcript-area") ??
    stack?.querySelector(".projected-transcript-area");
  const viewport = area?.querySelector(".projected-scrollport");
  return {
    width:
      viewport?.clientWidth ||
      area?.clientWidth ||
      stack?.clientWidth ||
      document.documentElement.clientWidth,
    height:
      viewport?.clientHeight ||
      area?.clientHeight ||
      stack?.clientHeight ||
      document.documentElement.clientHeight,
  };
}
