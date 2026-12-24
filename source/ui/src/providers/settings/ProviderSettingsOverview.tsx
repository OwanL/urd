import "./provider-settings-overview.css";
import { Icon } from "../../controls/Icon.tsx";
import type { ProviderConnection } from "../ProviderConnection.ts";
import { providerLabel } from "../ProviderLabel.ts";
import type { ProviderSettingsState } from "./useProviderSettings.ts";
import { connectionAttention } from "./ProviderSettingsPresentation.ts";

export function ProviderSettingsOverview({
  state,
  complete,
  unknown,
  canEdit,
  canNavigate,
  returnId,
  overviewControl,
  onAddProvider,
  onOpenConnection,
}: {
  state: ProviderSettingsState;
  complete: readonly ProviderConnection[];
  unknown: readonly ProviderConnection[];
  canEdit: boolean;
  canNavigate: boolean;
  returnId: string | null;
  overviewControl: { current: HTMLButtonElement | null };
  onAddProvider: () => void;
  onOpenConnection: (connection: ProviderConnection) => void;
}) {
  return (
    <>
      {(!state.loaded || !!unknown.length) && (
        <p class="provider-settings-secondary">
          {unknown.some((item) => state.errors[`credentials:${item.id}`])
            ? "Could not check some providers. Open Add provider to review."
            : state.reading || state.loaded
              ? "Checking provider setup…"
              : "Saved providers have not been read."}
        </p>
      )}
      {state.loaded && !state.errors.connections && !unknown.length && !complete.length && (
        <p class="provider-settings-secondary">No providers set up.</p>
      )}
      <ul class="provider-settings-connections" aria-label="Provider connections">
        <li>
          <button
            ref={returnId && complete.some(({ id }) => id === returnId) ? null : overviewControl}
            type="button"
            class="provider-settings-connection provider-settings-add"
            disabled={!canEdit}
            onClick={onAddProvider}
          >
            <strong>Add provider</strong>
            <Icon name="plus" />
          </button>
        </li>
        {complete.map((item) => {
          const attention =
            connectionAttention(state, item) ??
            (state.discovery.get(item.id)?.phase === "failed" ? "Could not refresh models" : null);
          return (
            <li key={item.id}>
              <button
                ref={returnId === item.id ? overviewControl : null}
                type="button"
                class="provider-settings-connection"
                disabled={!canNavigate}
                onClick={() => onOpenConnection(item)}
              >
                <strong>{providerLabel(item)}</strong>
                {attention && <span class="provider-settings-secondary">{attention}</span>}
                <Icon name="chevron" />
              </button>
            </li>
          );
        })}
      </ul>
    </>
  );
}
