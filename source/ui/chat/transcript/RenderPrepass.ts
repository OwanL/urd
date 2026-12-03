import type { ComponentChildren } from "preact";
import type { TranscriptEntryDescriptor } from "../../sessions/transcript/Messages.ts";

export type RenderPrepass = (entries: readonly TranscriptEntryDescriptor[]) => ComponentChildren;
