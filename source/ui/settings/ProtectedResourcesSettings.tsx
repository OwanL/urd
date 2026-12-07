import { useCallback, useEffect, useMemo, useRef, useState } from "preact/hooks";
import { Tooltip } from "../controls/Tooltip.tsx";
import { RequestError } from "../http/RequestError.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import type {
  ProtectedResourceCategory,
  SelectableResource,
  SelectableResources,
} from "../preferences/PreferencesClient.ts";

const noItems: readonly string[] = [];
const noResources: readonly SelectableResource[] = [];
const categories: readonly ProtectedResourceCategory[] = ["tools", "skills", "instructions"];
const categoryNames: Record<ProtectedResourceCategory, string> = {
  tools: "Tools",
  skills: "Skills",
  instructions: "Instructions",
};

export function ProtectedResourcesSettings({
  state,
  active,
}: {
  state: PreferencesState;
  active: boolean;
}) {
  const [expanded, setExpanded] = useState(false);
  const [resources, setResources] = useState<SelectableResources | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const readAbort = useRef<AbortController | null>(null);

  const { getSelectableResources } = state;
  const readResources = useCallback(() => {
    readAbort.current?.abort();
    const abort = new AbortController();
    readAbort.current = abort;
    setLoading(true);
    setError(null);
    void getSelectableResources(abort.signal)
      .then((result) => {
        if (readAbort.current !== abort || abort.signal.aborted) return;
        setResources(result);
      })
      .catch((cause: unknown) => {
        if (readAbort.current !== abort || abort.signal.aborted) return;
        setError(resourceError(cause));
      })
      .finally(() => {
        if (readAbort.current === abort && !abort.signal.aborted) setLoading(false);
      });
  }, [getSelectableResources]);

  useEffect(() => {
    if (!active || !expanded) return;
    readResources();
    return () => {
      readAbort.current?.abort();
      readAbort.current = null;
    };
  }, [active, expanded, readResources, state.preferences?.workingDirectory]);

  const waitingForCatalog = resources === null && error === null;
  const preferencesError = state.loaded ? null : state.error;
  return (
    <details
      class="settings-disclosure"
      onToggle={(event) => setExpanded(event.currentTarget.open)}
    >
      <summary>Protected resources</summary>
      {active && expanded && (
        <div class="settings-disclosure-body">
          <p class="general-settings-description">Checked resources bypass prepass filtering.</p>
          <div class="general-settings-feedback" aria-live="polite">
            {(waitingForCatalog || loading || (!state.loaded && !preferencesError)) && (
              <p role="status">Loading protected resources…</p>
            )}
            {preferencesError && (
              <>
                <p role="alert">{preferencesError}</p>
                <button type="button" disabled={state.loading} onClick={() => void state.refresh()}>
                  Retry preferences
                </button>
              </>
            )}
            {error && (
              <>
                <p role="alert">{error}</p>
                <button type="button" disabled={loading} onClick={readResources}>
                  Retry
                </button>
              </>
            )}
          </div>
          {state.loaded &&
            !waitingForCatalog &&
            categories.map((category) => (
              <ProtectedCategory
                key={category}
                category={category}
                state={state}
                resources={resources?.[category] ?? noResources}
                catalogLoaded={resources !== null}
              />
            ))}
        </div>
      )}
    </details>
  );
}

function ProtectedCategory({
  category,
  state,
  resources,
  catalogLoaded,
}: {
  category: ProtectedResourceCategory;
  state: PreferencesState;
  resources: readonly SelectableResource[];
  catalogLoaded: boolean;
}) {
  const savedItems = state.preferences?.protectedResources[category];
  const saved = useMemo(
    () => savedItems ?? (category === "tools" ? resources.map((resource) => resource.id) : noItems),
    [savedItems, category, resources],
  );
  const [draft, setDraft] = useState<readonly string[]>(saved);
  const preferenceKey = `protectedResources:${category}` as const;

  useEffect(() => setDraft(saved), [saved]);

  const names = new Map(resources.map((resource) => [resource.id, resource.name]));
  const entries: SelectableResource[] = [
    ...resources,
    ...draft
      .filter((id) => !names.has(id))
      .map((id) => ({
        id,
        name: catalogLoaded ? "Unavailable saved item" : "Saved item",
      })),
  ];
  const saveItems = async (id: string, protect: boolean) => {
    state.clearError();
    const next = protect ? [...draft, id] : draft.filter((item) => item !== id);
    setDraft(next);
    if (!(await state.saveProtectedItems(category, next))) setDraft(saved);
  };

  if (!entries.length && !catalogLoaded) return null;
  return (
    <fieldset class="preference-protected-category">
      <legend>{categoryNames[category]}</legend>
      {entries.length === 0 && catalogLoaded && <p>No selectable {category}.</p>}
      <div class="preference-protected-list">
        {entries.map((resource) => {
          const name =
            category === "instructions" && resource.name === resource.id
              ? resource.name.split(/[\\/]/).pop() || resource.name
              : resource.name;
          const showId = resource.id !== name;
          return (
            <label class="preference-protected-item" key={resource.id}>
              <Tooltip content={resource.id} disabled={!showId} dismissOnClick={false}>
                <input
                  type="checkbox"
                  aria-label={`Protect ${name}`}
                  checked={draft.includes(resource.id)}
                  disabled={state.pending}
                  onChange={(event) => void saveItems(resource.id, event.currentTarget.checked)}
                />
              </Tooltip>
              <span>{name}</span>
              {showId && <code title={resource.id}>{resource.id}</code>}
            </label>
          );
        })}
      </div>
      {state.pendingFor === preferenceKey && (
        <p class="preference-setting-feedback" role="status">
          Saving…
        </p>
      )}
      {state.loaded && state.errorFor(preferenceKey) && (
        <p class="preference-setting-feedback preference-setting-error" role="alert">
          {state.errorFor(preferenceKey)}
        </p>
      )}
    </fieldset>
  );
}

function resourceError(cause: unknown): string {
  if (cause instanceof RequestError) {
    const body = cause.responseBody as { error?: unknown } | null;
    if (typeof body?.error === "string" && body.error.trim()) return body.error;
    return `Selectable resources could not be loaded (HTTP ${cause.status}).`;
  }
  return "Selectable resources could not be loaded.";
}
