import "./provider-model-catalog.css";
import { useState } from "preact/hooks";
import { Icon } from "../../../controls/Icon.tsx";
import type { ProviderConnection } from "../../ProviderConnection.ts";
import type { ProviderSettingsState } from "../useProviderSettings.ts";
import { ProviderModelFamily } from "./ProviderModelFamily.tsx";
import type { ModelSettings } from "../../ModelSettings.ts";

export function ProviderModelCatalog({
  state,
  connection,
  disabled,
}: {
  state: ProviderSettingsState;
  connection: ProviderConnection;
  disabled: boolean;
}) {
  const [expanded, setExpanded] = useState(false);
  const catalog = state.catalogs[connection.id];
  const records = state.modelSettings[connection.id];
  const drafts = state.modelDrafts[connection.id] ?? [];
  const savedByModel = expanded ? new Map(records?.map((item) => [item.modelId, item])) : null;
  const draftsByModel = expanded ? new Map(drafts.map((item) => [item.modelId, item])) : null;
  return (
    <>
      {state.errors[`models:${connection.id}`] && (
        <p class="provider-settings-error">{state.errors[`models:${connection.id}`]}</p>
      )}
      {state.errors[`modelSettings:${connection.id}`] && (
        <p class="provider-settings-error">{state.errors[`modelSettings:${connection.id}`]}</p>
      )}
      {!catalog && <p class="provider-settings-secondary">Catalog status unknown.</p>}
      {catalog && !catalog.refreshedAt && (
        <p class="provider-settings-secondary">No models discovered yet.</p>
      )}
      {catalog?.refreshedAt && catalog.models.length === 0 && (
        <p class="provider-settings-secondary">No models available.</p>
      )}
      {catalog?.refreshedAt && catalog.models.length > 0 && (
        <details
          class="provider-settings-disclosure"
          onToggle={(event) => setExpanded(event.currentTarget.open)}
        >
          <summary>
            <span>Models</span>
            <span class="provider-settings-secondary">{catalog.models.length} saved</span>
            <Icon name="chevron" />
          </summary>
          {expanded && (
            <ul class="provider-settings-models">
              {catalog.models.map((model) => {
                const saved = savedByModel?.get(model.id);
                const draft = draftsByModel?.get(model.id);
                const imagesProhibited = model.imagesProhibited === true;
                const settings: ModelSettings = draft ??
                  saved ?? {
                    connectionId: connection.id,
                    modelId: model.id,
                    family: model.family ?? "other",
                    // Saving another setting must not turn a provider restriction into a user opt-out.
                    supportsImages: imagesProhibited || model.supportsImages !== false,
                    contextWindow: null,
                    familyExplicit: false,
                  };
                const changed =
                  draft &&
                  (!saved ||
                    draft.family !== saved.family ||
                    draft.familyExplicit !== saved.familyExplicit ||
                    draft.supportsImages !== saved.supportsImages ||
                    draft.contextWindow !== saved.contextWindow);
                const unavailable = disabled || !records;
                return (
                  <li key={model.id}>
                    <span>{model.name}</span>
                    <code>{model.id}</code>
                    <form
                      class="provider-settings-model-controls"
                      onSubmit={(event) => {
                        event.preventDefault();
                        void state.actions.saveModelSettings(settings);
                      }}
                    >
                      <ProviderModelFamily
                        family={
                          settings.familyExplicit === false
                            ? (model.family ?? "other")
                            : settings.family
                        }
                        modelName={model.name}
                        disabled={unavailable}
                        onChange={(family) =>
                          state.actions.editModel(settings, { family, familyExplicit: true })
                        }
                      />
                      <label>
                        <input
                          type="checkbox"
                          aria-label={
                            imagesProhibited
                              ? `${model.name} images unavailable: provider does not allow image input`
                              : `${model.name} images`
                          }
                          checked={!imagesProhibited && settings.supportsImages}
                          disabled={unavailable || imagesProhibited}
                          onChange={(event) =>
                            state.actions.editModel(settings, {
                              supportsImages: event.currentTarget.checked,
                            })
                          }
                        />
                        {imagesProhibited ? "Images unavailable" : "Images"}
                      </label>
                      <label>
                        Context window
                        <input
                          type="number"
                          aria-label={`${model.name} context window override (blank uses catalog default)`}
                          min={1}
                          max={2_147_483_647}
                          step={1}
                          placeholder={
                            model.contextWindow == null ? undefined : String(model.contextWindow)
                          }
                          value={settings.contextWindow ?? ""}
                          disabled={unavailable}
                          onChange={(event) => {
                            const input = event.currentTarget;
                            if (!input.validity.valid) return;
                            const contextWindow = input.value === "" ? null : input.valueAsNumber;
                            if (
                              contextWindow === null ||
                              (Number.isSafeInteger(contextWindow) && contextWindow > 0)
                            )
                              state.actions.editModel(settings, { contextWindow });
                          }}
                        />
                      </label>
                      <button
                        type="submit"
                        aria-label={`Save ${model.name} settings`}
                        disabled={unavailable || !changed}
                      >
                        Save
                      </button>
                    </form>
                  </li>
                );
              })}
            </ul>
          )}
        </details>
      )}
    </>
  );
}
