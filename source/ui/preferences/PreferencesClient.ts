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
    return requestJson(
      new URL("/api/preferences/source-selection", this.origin),
      "POST",
      selection,
    );
  }

  setSourceFilename(filename: string, ignored: boolean): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/source-filename", this.origin), "POST", {
      filename,
      ignored,
    });
  }

  removeSourcePathRule(rule: SavedSourcePathRule): Promise<Preferences> {
    return requestJson(
      new URL("/api/preferences/source-path-rule/remove", this.origin),
      "POST",
      rule,
    );
  }

  setWorkingDirectory(workingDirectory: string | null): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/working-directory", this.origin), "POST", {
      workingDirectory,
    });
  }

  setCompactionTriggerTokenCount(compactionTriggerTokenCount: number | null): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/compaction-trigger", this.origin), "POST", {
      compactionTriggerTokenCount,
    });
  }

  setModelChoice(purpose: AuxiliaryModelPurpose, choice: ModelChoice): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/model-choice", this.origin), "POST", {
      purpose,
      choice,
    });
  }

  setBucketModels(bucket: ModelBucket, models: readonly ConfiguredModel[]): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/model-bucket", this.origin), "POST", {
      bucket,
      models,
    });
  }

  setSubagentProviders(connectionIds: SubagentProviderConnectionIds): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/subagent-providers", this.origin), "POST", {
      connectionIds,
    });
  }

  setModelFavorites(favorites: readonly ModelFavorite[]): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/model-favorites", this.origin), "POST", {
      favorites,
    });
  }

  setHiddenModels(models: readonly ModelIdentity[], hidden: boolean): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/hidden-models", this.origin), "POST", {
      models: models.map(({ connectionId, modelId }) => ({ connectionId, modelId })),
      hidden,
    });
  }

  setUiPreferences(patch: UiPreferencePatch): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/ui", this.origin), "POST", patch);
  }

  setMaxSubagentDepth(maxSubagentDepth: number): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/subagent-depth", this.origin), "POST", {
      maxSubagentDepth,
    });
  }

  setProtectedItems(
    category: ProtectedResourceCategory,
    items: readonly string[],
  ): Promise<Preferences> {
    return requestJson(new URL("/api/preferences/protected-resources", this.origin), "POST", {
      category,
      items,
    });
  }
}
