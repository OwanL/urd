import type { ModelBucket } from "../preferences/PreferencesClient.ts";
import type { BackgroundTools, SessionContextUsage } from "./SessionSnapshot.ts";
import type { ToolCallLabel } from "./transcript/Messages.ts";
import type { TranscriptMarkdown } from "./transcript/TranscriptProtocol.ts";

export interface SubagentLink {
  readonly id: string;
  readonly parentId: string;
  readonly title: string;
}

export interface LiveSubagent extends SubagentLink {
  readonly modelId: string | null;
  readonly bucket: ModelBucket;
  readonly elapsedMilliseconds: number | null;
  readonly durationIncomplete: boolean;
  readonly ownCost: SubagentCostAmount;
}

export interface SubagentCall extends SubagentLink {
  readonly titlePending: boolean;
  readonly live: boolean;
  readonly modelId: string | null;
  readonly startedAt: string | null;
  readonly elapsedMilliseconds: number | null;
  readonly priorElapsedMilliseconds?: number | null;
  readonly durationIncomplete: boolean;
  readonly cost: SubagentCost;
  readonly bucket?: ModelBucket | null;
  readonly contextUsage?: SessionContextUsage | null;
  readonly contextWindow?: number | null;
  readonly phaseLabel?: string | null;
  readonly waitingForBackgroundTools?: boolean;
  readonly backgroundTools?: BackgroundTools | null;
  readonly activity?: {
    readonly kind: "runningTool" | "lastTool" | "reasoning" | "text";
    readonly text: string;
    readonly markdown?: TranscriptMarkdown | null;
    readonly toolName?: string | null;
    readonly toolLabel?: ToolCallLabel | null;
  } | null;
}

export interface SubagentCost {
  readonly own: SubagentCostAmount;
  readonly descendants: SubagentCostAmount;
  readonly total: SubagentCostAmount;
  readonly hasDescendants: boolean;
}

export interface SubagentCostAmount {
  readonly usd: number | null;
  readonly partial: boolean;
}
