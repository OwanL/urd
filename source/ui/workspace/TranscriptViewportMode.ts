import type { ComponentType } from "preact";
import type { TranscriptViewportProps } from "../chat/transcript-viewport/TranscriptViewport.tsx";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";

export interface TranscriptViewportMode {
  readonly Transcript: ComponentType<TranscriptViewportProps>;
  readonly sync: TranscriptSync;
}
