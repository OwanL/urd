import type { ComponentChildren } from "preact";
import type { TranscriptEntryDescriptor } from "../../../sessions/transcript/Messages.ts";
import type { ViewportActivity } from "./ViewportActivity.ts";

export type RenderPrepass = (
  entries: readonly TranscriptEntryDescriptor[],
  viewport: ViewportActivity,
) => ComponentChildren;
