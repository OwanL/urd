import { requestJson } from "../http/Requests.ts";
import type { SubagentProviderConnectionIds } from "../providers/subagents/SubagentProviderSelection.ts";
import type { ReasoningEffort } from "../providers/models/ReasoningEfforts.ts";

export type AuxiliaryModelPurpose = "tools" | "skills" | "instructions" | "title";
export type ProtectedResourceCategory = "tools" | "skills" | "instructions";
export type ModelBucket = "small" | "medium" | "large";

export interface ConfiguredModel {
  readonly connectionId: string;
  readonly modelId: string;
  // Preferred effort whenever this entry is resolved.
  readonly reasoningEffort?: ReasoningEffort | null;
}

export interface ModelChoice {
  readonly bucket: ModelBucket | null;
  readonly connectionId: string | null;
  readonly modelId: string | null;
}

export interface ModelIdentity {
  readonly connectionId: string;
  readonly modelId: string;
}

export type ModelFavorite = ModelIdentity;

export interface AuxiliaryModelPreferences {
  readonly tools: ModelChoice;
  readonly skills: ModelChoice;
  readonly instructions: ModelChoice;
  readonly title: ModelChoice;
  readonly small: readonly ConfiguredModel[];
  readonly medium: readonly ConfiguredModel[];
  readonly large: readonly ConfiguredModel[];
}

export interface ProtectedResourcePreferences {
  readonly tools?: readonly string[];
  readonly skills: readonly string[];
  readonly instructions: readonly string[];
}

export interface SelectableResource {
  readonly id: string;
  readonly name: string;
}

export interface SelectableResources {
  readonly tools: readonly SelectableResource[];
  readonly skills: readonly SelectableResource[];
  readonly instructions: readonly SelectableResource[];
}

export interface UiPreferences {
  readonly alwaysAnimate: boolean | null;
  readonly attentionSounds: boolean | null;
}

export type UiPreference = keyof UiPreferences;
export type UiPreferencePatch = Partial<Record<UiPreference, boolean>>;

export type SourceKind = "instructions" | "skills";

export interface SourceIgnoreRules {
  readonly instructions: readonly string[];
  readonly skills: readonly string[];
  readonly instructionIncludes: readonly string[];
  readonly skillIncludes: readonly string[];
  readonly filenames: readonly string[];
}

export interface SourceCategoryPreview {
  readonly paths: readonly string[];
  readonly eligibleCount: number;
  readonly estimatedTokens: number;
  readonly partial: boolean;
}

export interface SourcesPreview {
  readonly workingDirectory: string;
  readonly rules: SourceIgnoreRules;
  readonly instructions: SourceCategoryPreview;
  readonly skills: SourceCategoryPreview;
  readonly filenames: readonly string[];
}

export interface SourceSelection {
  readonly path: string;
  readonly kind: "directory" | SourceKind;
  readonly included: boolean;
}

export interface SavedSourcePathRule {
  readonly path: string;
  readonly kind: SourceKind;
  readonly rule: "include" | "exclude";
}

export interface Preferences {
  readonly workingDirectory: string | null;
  readonly savedWorkingDirectory: string | null;
  readonly compactionTriggerTokenCount: number | null;
  readonly modelChoices: AuxiliaryModelPreferences;
  readonly protectedResources: ProtectedResourcePreferences;
  readonly sourceIgnores?: SourceIgnoreRules;
  readonly subagentProviderConnectionIds: SubagentProviderConnectionIds;
  readonly modelFavorites: readonly ModelFavorite[];
  readonly hiddenModels: readonly ModelIdentity[];
  readonly maxSubagentDepth: number;
  readonly ui: UiPreferences;
}

// Typed access to profile preferences; construction performs no I/O.
export class PreferencesClient {
  private readonly origin: string;

  constructor(origin: URL) {
    this.origin = origin.origin;
  }

  get(signal?: AbortSignal): Promise<Preferences> {
    return requestJson(new URL("/api/preferences", this.origin), "GET", undefined, signal);
  }

  getSelectableResources(signal?: AbortSignal): Promise<SelectableResources> {
    return requestJson(
      new URL("/api/preferences/resources", this.origin),
      "GET",
      undefined,
      signal,
    );
  }

  getSources(signal?: AbortSignal): Promise<SourcesPreview> {
    return requestJson(new URL("/api/preferences/sources", this.origin), "GET", undefined, signal);
  }

  setSourceSelection(selection: SourceSelection): Promise<Preferences> {
    return this.post("source-selection", selection);
  }

  setSourceFilename(filename: string, ignored: boolean): Promise<Preferences> {
    return this.post("source-filename", { filename, ignored });
  }

  removeSourcePathRule(rule: SavedSourcePathRule): Promise<Preferences> {
    return this.post("source-path-rule/remove", rule);
  }

  setWorkingDirectory(
    workingDirectory: string | null,
    expected: string | null,
  ): Promise<Preferences> {
    return this.post("working-directory", { workingDirectory, expected });
  }

  setCompactionTriggerTokenCount(
    compactionTriggerTokenCount: number | null,
    expected: number | null,
  ): Promise<Preferences> {
    return this.post("compaction-trigger", { compactionTriggerTokenCount, expected });
  }

  setModelChoice(
    purpose: AuxiliaryModelPurpose,
    choice: ModelChoice,
    expected: ModelChoice,
  ): Promise<Preferences> {
    return this.post("model-choice", { purpose, choice, expected });
  }

  editBucketModels(
    bucket: ModelBucket,
    expected: readonly ConfiguredModel[],
    models: readonly ConfiguredModel[],
  ): Promise<Preferences> {
    return this.post("model-bucket/edit", { bucket, expected, models });
  }

  setSubagentProviders(connectionIds: SubagentProviderConnectionIds): Promise<Preferences> {
    return this.post("subagent-providers", { connectionIds });
  }

  setModelFavorites(favorites: readonly ModelFavorite[]): Promise<Preferences> {
    return this.post("model-favorites", { favorites });
  }

  setHiddenModels(models: readonly ModelIdentity[], hidden: boolean): Promise<Preferences> {
    return this.post("hidden-models", {
      models: models.map(({ connectionId, modelId }) => ({ connectionId, modelId })),
      hidden,
    });
  }

  setUiPreferences(patch: UiPreferencePatch): Promise<Preferences> {
    return this.post("ui", patch);
  }

  setMaxSubagentDepth(maxSubagentDepth: number, expected: number): Promise<Preferences> {
    return this.post("subagent-depth", { maxSubagentDepth, expected });
  }

  setProtectedItems(
    category: ProtectedResourceCategory,
    items: readonly string[],
  ): Promise<Preferences> {
    return this.post("protected-resources", { category, items });
  }

  private post(path: string, body: unknown): Promise<Preferences> {
    return requestJson(new URL(`/api/preferences/${path}`, this.origin), "POST", body);
  }
}
