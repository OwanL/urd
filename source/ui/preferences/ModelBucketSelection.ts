import type {
  AuxiliaryModelPreferences,
  ConfiguredModel,
  ModelBucket,
} from "./PreferencesClient.ts";
import type { ReasoningEffort } from "../providers/models/ReasoningEfforts.ts";

export function modelKey(model: ConfiguredModel): string {
  return `${model.connectionId}/${model.modelId}`;
}

export function addBucketModel(
  models: readonly ConfiguredModel[],
  model: ConfiguredModel,
): readonly ConfiguredModel[] {
  const key = modelKey(model);
  return models.some((member) => modelKey(member) === key) ? models : [...models, model];
}

export function removeBucketModel(
  models: readonly ConfiguredModel[],
  model: ConfiguredModel,
): readonly ConfiguredModel[] {
  const key = modelKey(model);
  return models.filter((member) => modelKey(member) !== key);
}

// Replaces the effort of the entry matching the pair; an unchanged list returns the input.
export function setBucketModelEffort(
  models: readonly ConfiguredModel[],
  model: ConfiguredModel,
  effort: ReasoningEffort,
): readonly ConfiguredModel[] {
  const key = modelKey(model);
  let changed = false;
  const next = models.map((member) => {
    if (modelKey(member) !== key || member.reasoningEffort === effort) return member;
    changed = true;
    return { ...member, reasoningEffort: effort };
  });
  return changed ? next : models;
}

export function describeBucket(models: readonly ConfiguredModel[]): string {
  return models.length ? `${models.length} ${models.length === 1 ? "model" : "models"}` : "Empty";
}

export const modelBuckets = ["small", "medium", "large"] as const satisfies readonly ModelBucket[];

export function areModelBucketsConfigured(
  choices: Pick<AuxiliaryModelPreferences, ModelBucket> | null | undefined,
): boolean {
  return modelBuckets.every((bucket) => !!choices?.[bucket].length);
}
