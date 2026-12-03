import type { ComponentType } from "preact";
import type { ProjectedTranscriptProps } from "../chat/projected-transcript/ProjectedTranscript.tsx";
import type { ProjectedTranscriptSync } from "../sessions/transcript/ProjectedTranscriptSync.ts";

export interface ProjectedTranscriptMode {
  readonly Transcript: ComponentType<ProjectedTranscriptProps>;
  readonly sync: ProjectedTranscriptSync;
}
