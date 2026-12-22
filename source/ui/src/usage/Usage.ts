export interface UsageTotals {
  costUsd: number;
  requests: number;
  estimatedRequests: number;
  unknownRequests: number;
  activeRequests: number;
}

export interface UsageBreakdown {
  provider: string;
  model: string;
  purpose: string;
  totals: UsageTotals;
  isOther?: boolean;
}

export interface UsagePoint {
  at: string;
  totals: UsageTotals;
  breakdown: UsageBreakdown[];
}

export interface UsageTokens {
  inputTokens: number | null;
  outputTokens: number | null;
  cachedInputTokens: number | null;
  cacheWrite30mTokens: number | null;
  cacheWrite12hTokens: number | null;
  cacheWrite5mTokens?: number | null;
  cacheWrite1hTokens?: number | null;
  reasoningTokens?: number | null;
  totalTokens?: number | null;
}

export interface UsageRates {
  model: string;
  source: string;
  capturedAt: string;
  input: number;
  output: number;
  cachedInput: number | null;
  cachedOutput?: number | null;
  cacheWrite30m?: number | null;
  cacheWrite12h?: number | null;
  cacheWrite5m?: number | null;
  cacheWrite1h?: number | null;
  longContextThreshold?: number | null;
  longInput?: number | null;
  longOutput?: number | null;
  longCachedInput?: number | null;
  longCacheWrite5m?: number | null;
  longCacheWrite1h?: number | null;
}

export interface UsageRequest {
  id: string;
  sessionId: string | null;
  provider: string;
  model: string;
  purpose: string;
  startedAt: string;
  finishedAt: string | null;
  costUsd: number | null;
  isEstimate: boolean;
  hasMeasuredCacheInput?: boolean | null;
  problem: string | null;
  tokens: UsageTokens | null;
  rates: UsageRates | null;
}

export interface UsageSummary {
  totals: UsageTotals;
  breakdown: UsageBreakdown[];
  history: UsagePoint[];
  recent: UsageRequest[];
  /** False when retained totals cannot cover the selected range, such as a partly overlapping closed session. */
  totalsComplete?: boolean;
}

export interface PromptCacheTotals {
  inputTokens: number;
  cachedInputTokens: number;
  reportedRequests: number;
  totalRequests: number;
}

export interface PromptCacheSummary {
  lastTurn: PromptCacheTotals | null;
  session: PromptCacheTotals;
  warning?: PromptCacheTotals | null;
}

export type UsageRange = "day" | "sevenDays";

export interface SessionUsageQuery {
  sessionId: string;
  detail?: false;
}

export interface GlobalUsageQuery {
  from: string;
  to: string;
  detail?: false;
}

export type UsageQuery = SessionUsageQuery | GlobalUsageQuery;
