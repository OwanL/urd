import { createContext } from "preact";
import { useEffect, useMemo, useState } from "preact/hooks";
import { requestErrorDescription } from "../http/ErrorMessages.ts";
import { RequestError } from "../http/RequestError.ts";
import type { SubagentProviderConnectionIds } from "../providers/subagents/SubagentProviderSelection.ts";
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
  | `ui:${UiPreference}`
  | `modelChoice:${AuxiliaryModelPurpose}`
  | `modelBucket:${ModelBucket}`
  | `protectedResources:${ProtectedResourceCategory}`;

export type PreferencesState = ReturnType<typeof usePreferences>;
export const PreferencesContext = createContext<PreferencesState | null>(null);

export function usePreferences(client: PreferencesClient) {
  const [, render] = useState(0);
  const store = useMemo(() => createPreferenceStore(client, () => render((n) => n + 1)), [client]);
  useEffect(() => store.mount(), [store]);
  return store.snapshot();
}

export function createPreferenceStore(client: PreferencesClient, notify: () => void) {
  let preferences: Preferences | null = null;
  let readError: string | null = null;
  let saveError: { preference: PreferenceKey; message: string } | null = null;
  let pending: { key: PreferenceKey; ui?: UiPreferencePatch } | null = null;
  let read: AbortController | null = null;
  let refreshAfterSave = false;
  let disposed = false;
  let channel: BroadcastChannel | null = null;

  async function refresh() {
    if (disposed) return;
    if (pending) {
      if (!refreshAfterSave) {
        refreshAfterSave = true;
        notify();
      }
      return;
    }
    read?.abort();
    const current = new AbortController();
    read = current;
    notify();
    try {
      // Focus, visibility and opening Settings can request a refresh in one turn.
      await Promise.resolve();
      if (read !== current) return;
      const result = await client.get(
        AbortSignal.any([current.signal, AbortSignal.timeout(10_000)]),
      );
      if (read !== current) return;
      preferences = result;
      readError = null;
    } catch (cause) {
      if (read === current) readError = failureMessage(cause, "Preferences could not be loaded.");
    } finally {
      if (read === current) {
        read = null;
        notify();
      }
    }
  }

  function mount() {
    disposed = false;
    if (typeof BroadcastChannel !== "undefined") {
      channel = new BroadcastChannel("urd.preferences");
      channel.onmessage = () => void refresh();
    }
    const resume = () => {
      if (!document.hidden) void refresh();
    };
    window.addEventListener("focus", resume);
    document.addEventListener("visibilitychange", resume);
    void refresh();
    return () => {
      disposed = true;
      window.removeEventListener("focus", resume);
      document.removeEventListener("visibilitychange", resume);
      channel?.close();
      channel = null;
      read?.abort();
      read = null;
    };
  }

  async function save(
    key: PreferenceKey,
    request: () => Promise<Preferences>,
    ui?: UiPreferencePatch,
  ) {
    if (disposed || pending) return false;
    const focused = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    pending = ui ? { key, ui } : { key };
    // A failed write cannot replace an interrupted read of a peer's changes.
    refreshAfterSave = read !== null;
    read?.abort();
    read = null;
    saveError = null;
    notify();
    try {
      preferences = await request();
      readError = null;
      channel?.postMessage(
        key === "hiddenModels" ? "hidden-models-changed" : "ui-preferences-changed",
      );
      return true;
    } catch (cause) {
      if (key.startsWith("modelBucket:") && cause instanceof RequestError && cause.status === 409) {
        saveError = {
          preference: key,
          message: "Bucket changed elsewhere. Review it and try again.",
        };
        refreshAfterSave = true;
      } else {
        saveError = {
          preference: key,
          message: failureMessage(cause, "Preference could not be saved."),
        };
      }
      return false;
    } finally {
      pending = null;
      if (refreshAfterSave) {
        refreshAfterSave = false;
        void refresh();
      } else if (!disposed) notify();
      if (focused && !disposed)
        requestAnimationFrame(() => {
          if (
            focused.isConnected &&
            !pending &&
            document.activeElement === document.body &&
            focused.getClientRects().length > 0 &&
            getComputedStyle(focused).visibility === "visible"
          )
            focused.focus({ preventScroll: true });
        });
    }
  }

  const actions = {
    refresh,
    clearError() {
      if (!pending && preferences && saveError) {
        saveError = null;
        notify();
      }
    },
    saveBlocks: (command: "prepare" | "execute") =>
      preferenceSaveBlocks(pending?.key ?? null, command),
    getSelectableResources: (signal?: AbortSignal) => client.getSelectableResources(signal),
    saveWorkingDirectory: (path: string | null) =>
      save("workingDirectory", () => client.setWorkingDirectory(path)),
    saveCompactionTriggerTokenCount: (value: number | null) =>
      save("compactionTriggerTokenCount", () => client.setCompactionTriggerTokenCount(value)),
    saveModelChoice: (purpose: AuxiliaryModelPurpose, choice: ModelChoice) =>
      save(`modelChoice:${purpose}`, () => client.setModelChoice(purpose, choice)),
    saveBucketModels: (
      bucket: ModelBucket,
      expected: readonly ConfiguredModel[],
      models: readonly ConfiguredModel[],
    ) => save(`modelBucket:${bucket}`, () => client.editBucketModels(bucket, expected, models)),
    saveSubagentProviders: (ids: SubagentProviderConnectionIds) =>
      save("subagentProviderConnectionIds", () => client.setSubagentProviders(ids)),
    saveModelFavorites: (favorites: readonly ModelFavorite[]) =>
      save("modelFavorites", () => client.setModelFavorites(favorites)),
    saveHiddenModels: (models: readonly ModelIdentity[], hidden: boolean) =>
      save("hiddenModels", () => client.setHiddenModels(models, hidden)),
    saveMaxSubagentDepth: (value: number) =>
      save("maxSubagentDepth", () => client.setMaxSubagentDepth(value)),
    saveUiPreference(preference: UiPreference, enabled: boolean) {
      const patch = { [preference]: enabled };
      return save(`ui:${preference}`, () => client.setUiPreferences(patch), patch);
    },
    saveProtectedItems: (category: ProtectedResourceCategory, items: readonly string[]) =>
      save(`protectedResources:${category}`, () => client.setProtectedItems(category, items)),
  };

  function snapshot() {
    const error = saveError;
    const loadError = readError;
    const defaults = preferences;
    return {
      ...actions,
      preferences,
      loadError,
      defaultsReady: () =>
        !!defaults && !readError && !read && !refreshAfterSave && defaults === preferences,
      ui: {
        alwaysAnimate: pending?.ui?.alwaysAnimate ?? preferences?.ui?.alwaysAnimate ?? false,
        attentionSounds: pending?.ui?.attentionSounds ?? preferences?.ui?.attentionSounds ?? true,
      },
      loaded: preferences !== null,
      loading: read !== null,
      pending: pending !== null,
      pendingFor: pending?.key ?? null,
      error: loadError ?? error?.message ?? null,
      errorFor: (key: PreferenceKey) => (error?.preference === key ? error.message : loadError),
    };
  }

  return { mount, snapshot };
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
  return cause instanceof RequestError ? requestErrorDescription(cause) : fallback;
}
