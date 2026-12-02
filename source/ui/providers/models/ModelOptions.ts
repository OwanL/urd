import type { ProviderClient } from "../ProviderClient.ts";
import type { ProviderConnection } from "../ProviderConnection.ts";
import { providerLabel } from "../ProviderLabel.ts";
import type { LlmSelection } from "../LlmSelection.ts";
import type { ProviderModelCatalog } from "../ProviderModels.ts";
import type { ModelSettings } from "../ModelSettings.ts";
import {
  advertisedReasoningEfforts,
  copilotReasoningEfforts,
  preferredReasoningEffort,
  type ReasoningEffort,
} from "./ReasoningEfforts.ts";

export interface ModelPickerOption {
  key: string;
  connectionId: string;
  modelId: string;
  modelLabel: string;
  providerLabel: string;
  inputPrice: number | null;
  outputPrice: number | null;
  cachePrice?: number | null;
  priceSource: string | null;
  priceCapturedAt: string | null;
  supportsImages: boolean | null;
  releaseDate?: string | null;
}

export interface ModelOption extends ModelPickerOption {
  selection: LlmSelection;
  // Undefined leaves the full picker available; an empty list means no supported effort.
  reasoningEfforts?: readonly ReasoningEffort[];
}

export function selectModelOption(option: ModelOption, effort?: string | null): LlmSelection {
  return {
    ...option.selection,
    reasoningEffort: preferredReasoningEffort(option.reasoningEfforts, effort),
  };
}

export interface ModelCatalogRead {
  options: ModelOption[] | null;
  providers: readonly ProviderConnection[] | null;
  successfulProviderIds: readonly string[];
  referenceCapturedAt: string | null;
  error: unknown | null;
}

// Reads and maps saved catalogs without making any provider requests.
export class ModelOptions {
  private readonly client: Pick<ProviderClient, "listAvailable" | "getModels" | "getModelSettings">;

  constructor(client: Pick<ProviderClient, "listAvailable" | "getModels" | "getModelSettings">) {
    this.client = client;
  }

  async readCached(signal: AbortSignal): Promise<ModelCatalogRead> {
    let providers: readonly ProviderConnection[] | null = null;
    try {
      providers = await this.client.listAvailable(signal);
      if (signal.aborted) return canceledRead;
      let firstError: unknown | null = null;
      const results = await Promise.all(
        providers.map(async (provider) => {
          try {
            const [catalog, settings] = await Promise.all([
              this.client.getModels(provider.id, signal),
              this.client.getModelSettings(provider.id, signal),
            ]);
            return { provider, catalog, options: mapModels(provider, catalog, settings) };
          } catch (error) {
            firstError ??= error;
            return null;
          }
        }),
      );
      if (signal.aborted) return canceledRead;
      const successful = results.filter((result) => result !== null);
      const stamp = successful[0]?.catalog.referenceCapturedAt ?? null;
      return {
        options: successful.flatMap(({ options }) => options),
        providers,
        successfulProviderIds: successful.map(({ provider }) => provider.id),
        // A mixed read may have missed a publication even if some catalogs saw it.
        referenceCapturedAt: successful.every(
          ({ catalog }) => catalog.referenceCapturedAt === stamp,
        )
          ? stamp
          : null,
        error: firstError,
      };
    } catch (error) {
      if (signal.aborted) return canceledRead;
      return {
        options: null,
        providers,
        successfulProviderIds: [],
        referenceCapturedAt: null,
        error,
      };
    }
  }
}

const canceledRead: ModelCatalogRead = {
  options: null,
  providers: null,
  successfulProviderIds: [],
  referenceCapturedAt: null,
  error: null,
};

function mapModels(
  connection: ProviderConnection,
  catalog: ProviderModelCatalog,
  settings: readonly ModelSettings[],
): ModelOption[] {
  const settingsByModel = new Map(
    settings
      .filter((setting) => setting.connectionId === connection.id)
      .map((setting) => [setting.modelId, setting] as const),
  );
  const label = providerLabel(connection);
  const copilot = connection.route === "gitHubCopilot";
  const options: ModelOption[] = [];
  for (const model of catalog.models) {
    const modelApi = copilot ? model.api : null;
    if (copilot && modelApi == null) continue;
    const reasoningEfforts = copilot
      ? copilotReasoningEfforts(modelApi, model.reasoningEfforts, model.supportsAdaptiveThinking)
      : connection.route === "chatGpt" && model.reasoningEfforts != null
        ? advertisedReasoningEfforts(model.reasoningEfforts)
        : undefined;
    const modelSettings = settingsByModel.get(model.id);
    const supportsImages = modelSettings?.supportsImages ?? model.supportsImages ?? null;
    options.push({
      key: `${connection.id}/${model.id}`,
      connectionId: connection.id,
      modelId: model.id,
      modelLabel: model.name,
      providerLabel: label,
      inputPrice: model.price?.inputPerMillion ?? null,
      outputPrice: model.price?.outputPerMillion ?? null,
      cachePrice: model.price?.cachedInputPerMillion ?? null,
      priceSource: model.price?.source ?? null,
      priceCapturedAt: model.price?.capturedAt ?? null,
      supportsImages,
      releaseDate: model.releaseDate ?? null,
      selection: {
        connection,
        modelId: model.id,
        family:
          modelSettings && modelSettings.familyExplicit !== false
            ? modelSettings.family
            : (model.family ?? "other"),
        supportsImages: supportsImages ?? true,
        contextWindow: modelSettings?.contextWindow ?? model.contextWindow ?? null,
        reasoningEffort: preferredReasoningEffort(reasoningEfforts, null),
        ...(modelApi == null ? {} : { modelApi }),
      },
      ...(reasoningEfforts ? { reasoningEfforts } : {}),
    });
  }
  return options;
}
