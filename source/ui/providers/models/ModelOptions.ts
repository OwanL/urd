import type { ProviderClient } from "../ProviderClient.ts";
import type { ProviderConnection } from "../ProviderConnection.ts";
import { providerLabel } from "../ProviderLabel.ts";
import type { LlmSelection } from "../LlmSelection.ts";
import type { ProviderModelCatalog } from "../ProviderModels.ts";
import type { ModelSettings } from "../ModelSettings.ts";
import {
  copilotReasoningEfforts,
  preferredReasoningEffort,
  type ReasoningEffort,
} from "./ReasoningEfforts.ts";

export interface ModelOption {
  key: string;
  connectionId: string;
  modelId: string;
  modelLabel: string;
  providerLabel: string;
  inputPrice: number | null;
  outputPrice: number | null;
  priceSource: string | null;
  priceCapturedAt: string | null;
  supportsImages: boolean;
  selection: LlmSelection;
  // Undefined leaves the full picker available; an empty list means no supported effort.
  reasoningEfforts?: readonly ReasoningEffort[];
}

export function selectModelOption(option: ModelOption, effort: string | null): LlmSelection {
  const reasoningEffort = option.reasoningEfforts
    ? preferredReasoningEffort(option.reasoningEfforts, effort)
    : effort;
  return { ...option.selection, reasoningEffort };
}

export interface ModelCatalogRead {
  options: ModelOption[] | null;
  providers: readonly ProviderConnection[] | null;
  successfulProviderIds: readonly string[];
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
            return { provider, catalog: null, options: [] };
          }
        }),
      );
      if (signal.aborted) return canceledRead;
      return {
        options: results.flatMap(({ options }) => options),
        providers,
        successfulProviderIds: results
          .filter(({ catalog }) => catalog !== null)
          .map(({ provider }) => provider.id),
        error: firstError,
      };
    } catch (error) {
      if (signal.aborted) return canceledRead;
      return {
        options: null,
        providers,
        successfulProviderIds: [],
        error,
      };
    }
  }
}

const canceledRead: ModelCatalogRead = {
  options: null,
  providers: null,
  successfulProviderIds: [],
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
      ? copilotReasoningEfforts(modelApi, model.reasoningEfforts)
      : undefined;
    const modelSettings = settingsByModel.get(model.id);
    const supportsImages = modelSettings?.supportsImages ?? true;
    options.push({
      key: `${connection.id}/${model.id}`,
      connectionId: connection.id,
      modelId: model.id,
      modelLabel: model.name,
      providerLabel: label,
      inputPrice: model.price?.inputPerMillion ?? null,
      outputPrice: model.price?.outputPerMillion ?? null,
      priceSource: model.price?.source ?? null,
      priceCapturedAt: model.price?.capturedAt ?? null,
      supportsImages,
      selection: {
        connection,
        modelId: model.id,
        family:
          modelSettings && modelSettings.familyExplicit !== false
            ? modelSettings.family
            : (model.family ?? "other"),
        supportsImages,
        contextWindow: modelSettings?.contextWindow ?? model.contextWindow ?? null,
        reasoningEffort: reasoningEfforts
          ? preferredReasoningEffort(reasoningEfforts, null)
          : "high",
        ...(modelApi == null ? {} : { modelApi }),
      },
      ...(reasoningEfforts ? { reasoningEfforts } : {}),
    });
  }
  return options;
}
