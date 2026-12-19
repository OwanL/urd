import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import {
  ModelOptions,
  type ModelOption,
  type ModelPickerOption,
} from "../providers/models/ModelOptions.ts";
import { ModelPicker } from "../providers/models/ModelPicker.tsx";
import { preferredReasoningEffort } from "../providers/models/ReasoningEfforts.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import { describeBucket, modelBuckets, modelKey } from "../preferences/ModelBucketSelection.ts";
import { ModelBucketSetting } from "./ModelBucketSetting.tsx";
import type {
  AuxiliaryModelPurpose,
  ConfiguredModel,
  ModelBucket,
  ModelChoice,
} from "../preferences/PreferencesClient.ts";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import type { ProviderRoute } from "../providers/ProviderConnection.ts";
import { providerLabel } from "../providers/ProviderLabel.ts";

const emptyBucket: readonly ConfiguredModel[] = [];
const purposes: readonly AuxiliaryModelPurpose[] = ["tools", "skills", "instructions", "title"];
const bucketNames: Record<ModelBucket, string> = {
  small: "Small",
  medium: "Medium",
  large: "Large",
};
const purposeNames: Record<AuxiliaryModelPurpose, string> = {
  tools: "Tools",
  skills: "Skills",
  instructions: "Instructions",
  title: "Title",
};

interface CachedModels {
  readonly options: readonly ModelOption[];
  readonly providerLabels: ReadonlyMap<string, string>;
  readonly providerRoutes: ReadonlyMap<string, ProviderRoute>;
  readonly loading: boolean;
  readonly loaded: boolean;
  readonly error: string | null;
}

export function ModelPreferencesSettings({
  client,
  state,
  view,
  active,
}: {
  client: ProviderClient;
  state: PreferencesState;
  view: "buckets" | "purposes";
  active: boolean;
}) {
  const reader = useMemo(() => new ModelOptions(client), [client]);
  const [catalog, setCatalog] = useState<CachedModels>({
    options: [],
    providerLabels: new Map(),
    providerRoutes: new Map(),
    loading: false,
    loaded: false,
    error: null,
  });
  const readAbort = useRef<AbortController | null>(null);
  const readCachedModels = useCallback(() => {
    readAbort.current?.abort();
    const abort = new AbortController();
    readAbort.current = abort;
    setCatalog((current) => ({ ...current, loading: true, error: null }));
    // A saved bucket member can belong to a disconnected provider that /available omits.
    const savedProviders = view === "buckets" ? client.list(abort.signal).catch(() => null) : null;
    void Promise.all([reader.readCached(abort.signal), savedProviders])
      .then(([result, saved]) => {
        if (readAbort.current !== abort || abort.signal.aborted) return;
        const available = result.providers ?? [];
        setCatalog({
          options: result.options ?? [],
          providerLabels: new Map(
            available.map((provider) => [provider.id, providerLabel(provider)]),
          ),
          providerRoutes: new Map(
            [...(saved ?? []), ...available].map(({ id, route }) => [id, route]),
          ),
          loading: false,
          loaded: result.options !== null,
          error:
            result.error || (view === "buckets" && saved === null)
              ? "Saved model catalogs could not all be read."
              : null,
        });
      })
      .catch(() => {
        if (readAbort.current !== abort || abort.signal.aborted) return;
        setCatalog((current) => ({
          ...current,
          loading: false,
          loaded: true,
          error: "Saved model catalogs could not be read.",
        }));
      });
  }, [client, reader, view]);

  useEffect(() => {
    if (!active) return;
    const unsubscribe =
      view === "buckets"
        ? client.catalogDiscovery.subscribe((_id, state) => {
            if (state?.phase === "succeeded") readCachedModels();
          })
        : undefined;
    readCachedModels();
    return () => {
      unsubscribe?.();
      readAbort.current?.abort();
      readAbort.current = null;
    };
  }, [active, client, readCachedModels, view]);

  const { options: models, providerLabels } = catalog;
  const labelFor = (id: string) => providerLabels.get(id) ?? id;
  const modelByKey = useMemo(
    () => new Map(models.map((option) => [option.key, option] as const)),
    [models],
  );
  const configuredModelLabel = (model: ConfiguredModel | null): string => {
    if (!model) return "Not configured";
    const option = modelByKey.get(modelKey(model));
    if (option) return `${option.providerLabel} · ${option.modelLabel}`;
    const identity = `${labelFor(model.connectionId)} · ${model.modelId}`;
    if (!catalog.loaded && !catalog.error)
      return `${catalog.loading ? "Checking saved catalog" : "Saved model"} · ${identity}`;
    if (catalog.error) return `Catalog unavailable · ${identity}`;
    return `Unavailable · ${identity}`;
  };
  const configuredModel = (
    key: string,
    unavailable: ConfiguredModel | null = null,
  ): ConfiguredModel | null => {
    const option = modelByKey.get(key);
    if (option)
      return { connectionId: option.selection.connection.id, modelId: option.selection.modelId };
    return unavailable && modelKey(unavailable) === key ? unavailable : null;
  };
  const memberReasoningEfforts = (model: ConfiguredModel) => {
    const option = modelByKey.get(modelKey(model));
    if (option) return option.reasoningEfforts;
    const route = catalog.providerRoutes.get(model.connectionId);
    return !route || route === "gitHubCopilot" ? [] : undefined;
  };
  const pickerModels = (saved: ConfiguredModel | null): readonly ModelPickerOption[] => {
    if (!saved || modelByKey.has(modelKey(saved))) return models;
    return [
      ...models,
      {
        key: modelKey(saved),
        connectionId: saved.connectionId,
        modelId: saved.modelId,
        modelLabel: `${saved.modelId} (unavailable)`,
        providerLabel: labelFor(saved.connectionId),
        inputPrice: null,
        outputPrice: null,
        priceSource: null,
        priceCapturedAt: null,
        supportsImages: false,
      },
    ];
  };
  const busy = !state.loaded || state.loading || state.pending;

  return (
    <section
      class="preference-model-settings"
      aria-label={view === "buckets" ? "Model buckets" : "Primary chat prepass models"}
    >
      {view === "purposes" && <h3>Primary chat prepass models</h3>}
      {catalog.error && (
        <div class="general-settings-feedback" aria-live="polite" aria-atomic="true">
          <p role="alert">{catalog.error}</p>
          <button
            type="button"
            aria-label="Retry loading model catalogs"
            disabled={catalog.loading}
            onClick={readCachedModels}
          >
            Retry
          </button>
        </div>
      )}
      {view === "buckets" && (
        <>
          <p class="model-bucket-explanation">Urd picks an available model at random.</p>
          {!state.loaded ? (
            <div class="general-settings-feedback">
              {state.error ? (
                <>
                  <p role="alert">{state.error}</p>
                  <button
                    type="button"
                    disabled={state.loading}
                    onClick={() => void state.refresh()}
                  >
                    Retry preferences
                  </button>
                </>
              ) : (
                <p role="status">Loading preferences…</p>
              )}
            </div>
          ) : (
            <div class="preference-model-group">
              {modelBuckets.map((bucket) => {
                const members = state.preferences?.modelChoices[bucket] ?? emptyBucket;
                const preferenceKey = `modelBucket:${bucket}` as const;
                return (
                  <ModelBucketSetting
                    key={bucket}
                    name={bucketNames[bucket]}
                    models={models}
                    members={members}
                    label={configuredModelLabel}
                    modelForKey={(key) => {
                      const model = configuredModel(key);
                      if (!model) return null;
                      const supported = modelByKey.get(key)?.reasoningEfforts;
                      return {
                        ...model,
                        reasoningEffort: preferredReasoningEffort(supported, null),
                      };
                    }}
                    reasoningEfforts={memberReasoningEfforts}
                    busy={busy}
                    catalogReady={catalog.loaded && !catalog.loading}
                    pending={state.pendingFor === preferenceKey}
                    error={state.errorFor(preferenceKey)}
                    save={(next) => state.saveBucketModels(bucket, members, next)}
                  />
                );
              })}
            </div>
          )}
        </>
      )}
      {view === "purposes" && (
        <div class="preference-model-group">
          {purposes.map((purpose) => (
            <AuxiliaryModelChoice
              key={purpose}
              purpose={purpose}
              state={state}
              loadingModels={catalog.loading}
              catalogLoaded={catalog.loaded}
              catalogError={catalog.error}
              readCachedModels={readCachedModels}
              configuredModel={configuredModel}
              configuredModelLabel={configuredModelLabel}
              pickerModels={pickerModels}
              busy={busy}
            />
          ))}
        </div>
      )}
    </section>
  );
}

function AuxiliaryModelChoice({
  purpose,
  state,
  loadingModels,
  catalogLoaded,
  catalogError,
  readCachedModels,
  configuredModel,
  configuredModelLabel,
  pickerModels,
  busy,
}: {
  purpose: AuxiliaryModelPurpose;
  state: PreferencesState;
  loadingModels: boolean;
  catalogLoaded: boolean;
  catalogError: string | null;
  readCachedModels(): void;
  configuredModel(key: string, unavailable?: ConfiguredModel | null): ConfiguredModel | null;
  configuredModelLabel(model: ConfiguredModel | null): string;
  pickerModels(model: ConfiguredModel | null): readonly ModelPickerOption[];
  busy: boolean;
}) {
  const saved = state.preferences?.modelChoices[purpose] ?? null;
  // Only keep an unsaved selection. An empty specific choice opens the picker.
  const [draft, setDraft] = useState<ModelChoice | null>(null);
  const expectedChoice = useRef<ModelChoice | null>(null);
  const choice = draft ?? saved;
  const specific = choice?.bucket === null;
  const preferenceKey = `modelChoice:${purpose}` as const;
  const conflict = state.conflictFor(preferenceKey);

  useEffect(() => {
    if (!conflict) return;
    expectedChoice.current = null;
    setDraft(null);
  }, [conflict]);

  const draftModel =
    specific && choice.connectionId && choice.modelId
      ? { connectionId: choice.connectionId, modelId: choice.modelId }
      : null;
  const pickerLabel = `${purposeNames[purpose]} specific model · ${configuredModelLabel(draftModel)}`;
  const selectedBucket = choice?.bucket;
  const bucketModels = selectedBucket ? state.preferences?.modelChoices[selectedBucket] : undefined;

  const save = async (next: ModelChoice) => {
    const expected = expectedChoice.current ?? saved;
    if (!expected) return;
    expectedChoice.current = expected;
    setDraft(next);
    const savedChoice = await state.saveModelChoice(purpose, next, expected);
    if (savedChoice) {
      expectedChoice.current = null;
      setDraft(null);
    }
  };

  const chooseBucket = (value: string) => {
    if (value === "specific") {
      expectedChoice.current ??= saved;
      state.clearError();
      setDraft({ bucket: null, connectionId: null, modelId: null });
    } else if (modelBuckets.includes(value as ModelBucket)) {
      void save({ bucket: value as ModelBucket, connectionId: null, modelId: null });
    }
  };

  const chooseModel = (key: string) => {
    const model = configuredModel(key, draftModel);
    if (model) void save({ bucket: null, ...model });
  };

  return (
    <div class="preference-model-row preference-purpose-row" key={purpose}>
      <label class="preference-model-name" htmlFor={`auxiliary-model-${purpose}`}>
        {purposeNames[purpose]}
      </label>
      <select
        id={`auxiliary-model-${purpose}`}
        value={specific ? "specific" : (selectedBucket ?? "specific")}
        disabled={busy}
        onChange={(event) => chooseBucket(event.currentTarget.value)}
      >
        {modelBuckets.map((bucket) => (
          <option key={bucket} value={bucket}>
            {bucketNames[bucket]}
          </option>
        ))}
        <option value="specific">Specific model</option>
      </select>
      {specific && (
        <ModelPicker
          models={pickerModels(draftModel)}
          modelKey={draftModel ? modelKey(draftModel) : null}
          modelLabel={pickerLabel}
          onModelChange={chooseModel}
          loadingModels={loadingModels}
          refreshingModels={loadingModels}
          modelsError={catalogError}
          onRetryModels={readCachedModels}
          disabled={busy || !catalogLoaded || loadingModels}
        />
      )}
      {!specific && selectedBucket && (
        <span class="preference-model-resolution">
          {bucketModels?.length ? describeBucket(bucketModels) : "No models configured"}
        </span>
      )}
      <SettingFeedback
        pending={state.pendingFor === preferenceKey}
        error={state.errorFor(preferenceKey)}
        loaded={state.loaded}
      />
    </div>
  );
}

function SettingFeedback({
  pending,
  error,
  loaded,
}: {
  pending: boolean;
  error: string | null;
  loaded: boolean;
}) {
  if (!loaded || (!pending && !error)) return null;
  return (
    <span class="preference-setting-feedback" aria-live="polite" aria-atomic="true">
      {pending && <span role="status">Saving…</span>}
      {!pending && error && <span role="alert">{error}</span>}
    </span>
  );
}
