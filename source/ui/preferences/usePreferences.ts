import { createContext } from "preact";
import { useCallback, useEffect, useRef, useState } from "preact/hooks";
import { RequestError } from "../http/RequestError.ts";
import type { SubagentProviderConnectionIds } from "../providers/subagents/SubagentProviderSelection.ts";
import { readLegacyHiddenModels } from "./LegacyHiddenModels.ts";
import { readLegacyUiPreferences } from "./LegacyUiPreferences.ts";
import type {
  AuxiliaryModelPurpose,
  ConfiguredModel,
  ModelBucket,
  ModelChoice,
  ModelFavorite,
  ModelIdentity,
  Preferences,
  PreferencesClient,
  ProtectedResourceCategory,
  SelectableResources,
  UiPreference,
  UiPreferencePatch,
} from "./PreferencesClient.ts";

export type PreferenceKey =
  | "workingDirectory"
  | "compactionTriggerTokenCount"
  | "subagentProviderConnectionIds"
  | "modelFavorites"
  | "hiddenModels"
  | "maxSubagentDepth"
  | "ui"
  | `ui:${UiPreference}`
  | `modelChoice:${AuxiliaryModelPurpose}`
  | `modelBucket:${ModelBucket}`
  | `protectedResources:${ProtectedResourceCategory}`;

export interface PreferencesState {
  preferences: Preferences | null;
  ui: Readonly<Record<UiPreference, boolean>>;
  loaded: boolean;
  loading: boolean;
  pending: boolean;
  pendingFor: PreferenceKey | null;
  error: string | null;
  errorFor(preference: PreferenceKey): string | null;
  refresh(): Promise<void>;
  getSelectableResources(signal?: AbortSignal): Promise<SelectableResources>;
  clearError(): void;
  saveWorkingDirectory(workingDirectory: string | null): Promise<boolean>;
  saveCompactionTriggerTokenCount(value: number | null): Promise<boolean>;
  saveModelChoice(purpose: AuxiliaryModelPurpose, choice: ModelChoice): Promise<boolean>;
  saveBucketModels(bucket: ModelBucket, models: readonly ConfiguredModel[]): Promise<boolean>;
  saveSubagentProviders(connectionIds: SubagentProviderConnectionIds): Promise<boolean>;
  saveModelFavorites(favorites: readonly ModelFavorite[]): Promise<boolean>;
  saveHiddenModels(models: readonly ModelIdentity[], hidden: boolean): Promise<boolean>;
  saveMaxSubagentDepth(value: number): Promise<boolean>;
  saveUiPreference(preference: UiPreference, enabled: boolean): Promise<boolean>;
  saveBlocks(command: "prepare" | "execute"): boolean;
  saveProtectedItems(
    category: ProtectedResourceCategory,
    items: readonly string[],
  ): Promise<boolean>;
}

export const PreferencesContext = createContext<PreferencesState | null>(null);

// Reads on mount and on refresh. A save invalidates earlier reads, and reads wait
// out a pending save so its response stays authoritative.
export function usePreferences(client: PreferencesClient): PreferencesState {
  const [preferences, setPreferences] = useState<Preferences | null>(null);
  const [loading, setLoading] = useState(false);
  const [pendingFor, setPendingFor] = useState<PreferenceKey | null>(null);
  const [failure, setFailure] = useState<{
    preference: PreferenceKey | null;
    message: string;
  } | null>(null);
  const version = useRef(0);
  const saving = useRef<PreferenceKey | null>(null);
  const refreshAfterSave = useRef(false);
  const sync = useRef<BroadcastChannel | null>(null);
  const legacyHiddenModelsAttempted = useRef(false);
  const legacyUiAttempted = useRef(false);
  const [pendingUi, setPendingUi] = useState<UiPreferencePatch | null>(null);
  const saveBlocks = useCallback(
    (command: "prepare" | "execute") => preferenceSaveBlocks(saving.current, command),
    [],
  );

  const refresh = useCallback(async () => {
    if (saving.current) {
      refreshAfterSave.current = true;
      return;
    }
    const current = ++version.current;
    setLoading(true);
    try {
      const result = await client.get();
      if (current !== version.current) return;
      setPreferences(result);
      setFailure((currentFailure) => (currentFailure?.preference ? currentFailure : null));
    } catch (cause) {
      if (current === version.current)
        setFailure({
          preference: null,
          message: failureMessage(cause, "Preferences could not be loaded."),
        });
    } finally {
      if (current === version.current) setLoading(false);
    }
  }, [client]);

  useEffect(() => {
    void refresh();
    if (typeof BroadcastChannel === "undefined") return;
    const channel = new BroadcastChannel("urd.preferences");
    sync.current = channel;
    channel.onmessage = (event) => {
      if (event.data === "hidden-models-changed" || event.data === "ui-preferences-changed")
        void refresh();
    };
    return () => {
      sync.current = null;
      channel.close();
    };
  }, [refresh]);

  const save = useCallback(
    async (
      preference: PreferenceKey,
      request: () => Promise<Preferences>,
      fallback: string,
      optimisticUi?: UiPreferencePatch,
    ) => {
      if (saving.current) return false;
      const focused = document.activeElement instanceof HTMLElement ? document.activeElement : null;
      saving.current = preference;
      version.current++;
      setPendingFor(preference);
      if (optimisticUi) setPendingUi(optimisticUi);
      setLoading(false);
      setFailure(null);
      try {
        setPreferences(await request());
        return true;
      } catch (cause) {
        setFailure({ preference, message: failureMessage(cause, fallback) });
        return false;
      } finally {
        saving.current = null;
        setPendingFor(null);
        if (optimisticUi) setPendingUi(null);
        if (refreshAfterSave.current) {
          refreshAfterSave.current = false;
          void refresh();
        }
        requestAnimationFrame(() => {
          if (
            focused?.isConnected &&
            !saving.current &&
            document.activeElement === document.body &&
            focused.getClientRects().length > 0 &&
            getComputedStyle(focused).visibility === "visible"
          )
            focused.focus({ preventScroll: true });
        });
      }
    },
    [refresh],
  );

  const saveWorkingDirectory = useCallback(
    (workingDirectory: string | null) =>
      save(
        "workingDirectory",
        () => client.setWorkingDirectory(workingDirectory),
        "Working directory could not be saved.",
      ),
    [client, save],
  );
  const saveCompactionTriggerTokenCount = useCallback(
    (value: number | null) =>
      save(
        "compactionTriggerTokenCount",
        () => client.setCompactionTriggerTokenCount(value),
        "Compaction trigger could not be saved.",
      ),
    [client, save],
  );
  const saveModelChoice = useCallback(
    (purpose: AuxiliaryModelPurpose, choice: ModelChoice) =>
      save(
        `modelChoice:${purpose}`,
        () => client.setModelChoice(purpose, choice),
        `${purpose[0]!.toUpperCase()}${purpose.slice(1)} model could not be saved.`,
      ),
    [client, save],
  );
  const saveBucketModels = useCallback(
    (bucket: ModelBucket, models: readonly ConfiguredModel[]) =>
      save(
        `modelBucket:${bucket}`,
        () => client.setBucketModels(bucket, models),
        `${bucket[0]!.toUpperCase()}${bucket.slice(1)} bucket could not be saved.`,
      ),
    [client, save],
  );
  const saveSubagentProviders = useCallback(
    (connectionIds: SubagentProviderConnectionIds) =>
      save(
        "subagentProviderConnectionIds",
        () => client.setSubagentProviders(connectionIds),
        "Default subagent providers could not be saved.",
      ),
    [client, save],
  );
  const saveModelFavorites = useCallback(
    (favorites: readonly ModelFavorite[]) =>
      save(
        "modelFavorites",
        () => client.setModelFavorites(favorites),
        "Model favorites could not be saved.",
      ),
    [client, save],
  );
  const saveHiddenModels = useCallback(
    async (models: readonly ModelIdentity[], hidden: boolean) => {
      const saved = await save(
        "hiddenModels",
        () => client.setHiddenModels(models, hidden),
        "Hidden models could not be saved.",
      );
      if (saved) sync.current?.postMessage("hidden-models-changed");
      return saved;
    },
    [client, save],
  );
  const saveUiPreference = useCallback(
    async (preference: UiPreference, enabled: boolean) => {
      const patch = { [preference]: enabled };
      const saved = await save(
        `ui:${preference}`,
        () => client.setUiPreferences(patch),
        "Preference could not be saved.",
        patch,
      );
      if (saved) sync.current?.postMessage("ui-preferences-changed");
      return saved;
    },
    [client, save],
  );
  const loaded = preferences !== null;
  useEffect(() => {
    if (!loaded || pendingFor !== null || saving.current || legacyUiAttempted.current) return;
    legacyUiAttempted.current = true;
    const legacy = readLegacyUiPreferences();
    if (!legacy) return;
    void save(
      "ui",
      () => client.setUiPreferences(legacy.patch, true),
      "Preferences could not be imported.",
    ).then((saved) => {
      if (!saved) return;
      legacy.clear();
      sync.current?.postMessage("ui-preferences-changed");
    });
  }, [client, loaded, pendingFor, save]);
  useEffect(() => {
    if (!loaded || pendingFor !== null || saving.current || legacyHiddenModelsAttempted.current)
      return;
    legacyHiddenModelsAttempted.current = true;
    const legacy = readLegacyHiddenModels();
    if (!legacy) return;
    if (legacy.models.length === 0) {
      legacy.clear();
      return;
    }
    void saveHiddenModels(legacy.models, true).then((saved) => {
      if (saved) legacy.clear();
    });
  }, [loaded, pendingFor, saveHiddenModels]);

  const saveMaxSubagentDepth = useCallback(
    (value: number) =>
      save(
        "maxSubagentDepth",
        () => client.setMaxSubagentDepth(value),
        "Max subagent depth could not be saved.",
      ),
    [client, save],
  );
  const getSelectableResources = useCallback(
    (signal?: AbortSignal) => client.getSelectableResources(signal),
    [client],
  );
  const saveProtectedItems = useCallback(
    (category: ProtectedResourceCategory, items: readonly string[]) =>
      save(
        `protectedResources:${category}`,
        () => client.setProtectedItems(category, items),
        `Protected ${category} could not be saved.`,
      ),
    [client, save],
  );

  return {
    preferences,
    ui: {
      alwaysAnimate: pendingUi?.alwaysAnimate ?? preferences?.ui?.alwaysAnimate ?? false,
      attentionSounds: pendingUi?.attentionSounds ?? preferences?.ui?.attentionSounds ?? true,
    },
    loaded,
    loading,
    pending: pendingFor !== null,
    pendingFor,
    error: failure?.message ?? null,
    errorFor: (preference) =>
      failure && (failure.preference === null || failure.preference === preference)
        ? failure.message
        : null,
    refresh,
    getSelectableResources,
    saveWorkingDirectory,
    saveCompactionTriggerTokenCount,
    saveModelChoice,
    saveBucketModels,
    saveSubagentProviders,
    saveModelFavorites,
    saveHiddenModels,
    saveMaxSubagentDepth,
    saveUiPreference,
    saveBlocks,
    saveProtectedItems,
    clearError: () => {
      if (!saving.current && preferences !== null) setFailure(null);
    },
  };
}

export function preferenceSaveBlocks(
  pending: PreferenceKey | null,
  command: "prepare" | "execute",
): boolean {
  if (command === "prepare")
    return pending === "subagentProviderConnectionIds" || pending === "workingDirectory";
  return (
    pending?.startsWith("modelBucket:") === true || pending?.startsWith("modelChoice:") === true
  );
}

function failureMessage(cause: unknown, fallback: string): string {
  if (!(cause instanceof RequestError)) return fallback;
  const body = cause.responseBody as { error?: unknown } | null;
  if (typeof body?.error === "string" && body.error.trim()) return body.error;
  return `Request failed (HTTP ${cause.status}).`;
}
