import type { ComponentType } from "preact";
import type { ProjectedTranscriptProps } from "../chat/projected-transcript/ProjectedTranscript.tsx";
import type { TranscriptSync } from "../sessions/transcript/TranscriptSync.ts";

export interface ProjectedTranscriptMode {
  readonly Transcript: ComponentType<ProjectedTranscriptProps>;
  readonly sync: TranscriptSync;
  readonly simple?: true;
}
