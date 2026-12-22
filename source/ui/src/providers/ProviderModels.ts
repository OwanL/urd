import type { LlmApi } from "./ProviderConnection.ts";
import type { ModelFamily } from "./ModelSettings.ts";

// Provider catalog metadata with optional reference pricing and Models.dev enrichment.
export interface ProviderModel {
  readonly id: string;
  readonly name: string;
  readonly contextWindow?: number | null;
  readonly api?: LlmApi | null;
  readonly reasoningEfforts?: readonly string[] | null;
  readonly supportsAdaptiveThinking?: boolean | null;
  readonly price?: ProviderModelPrice | null;
  readonly family?: ModelFamily | null;
  readonly releaseDate?: string | null;
  readonly modelSeries?: string | null;
  readonly canonicalModelId?: string | null;
  readonly supportsImages?: boolean | null;
  readonly imagesProhibited?: boolean;
}

// Reference API rates, not Copilot subscription billing.
export interface ProviderModelPrice {
  readonly inputPerMillion: number | null;
  readonly outputPerMillion: number | null;
  readonly cachedInputPerMillion?: number | null;
  readonly source: string;
  readonly capturedAt: string;
}

// The last successfully fetched catalog; null means it has never been fetched.
export interface ProviderModelCatalog {
  readonly connectionId: string;
  readonly refreshedAt: string | null;
  readonly referenceCapturedAt?: string | null;
  readonly models: readonly ProviderModel[];
}
