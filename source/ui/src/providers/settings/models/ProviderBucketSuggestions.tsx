import "./provider-bucket-suggestions.css";
import { providerLabel } from "../../ProviderLabel.ts";
import type { BucketSetup } from "../ProviderSettingsTypes.ts";

export function ProviderBucketSuggestions({
  setup,
  disabled,
  onSkip,
  onConfirm,
  title = "Suggested model buckets",
  confirmLabel = "Use suggested buckets",
  skipLabel = "Skip",
  loadingLabel = "Checking for suggestions…",
}: {
  setup: BucketSetup;
  title?: string;
  confirmLabel?: string;
  skipLabel?: string;
  loadingLabel?: string;
  disabled: boolean;
  onSkip: () => void;
  onConfirm: () => void;
}) {
  if (setup.phase === "finished")
    return (
      <p role="status" class={setup.error ? "provider-settings-error" : ""}>
        {setup.message}
      </p>
    );

  return (
    <section class="provider-settings-group" aria-label={title}>
      <h4>{title}</h4>
      {setup.phase === "loading" ? (
        <p role="status" class="provider-settings-secondary">
          {loadingLabel}
        </p>
      ) : (
        <>
          <p class="provider-settings-secondary" title={setup.proposal.connection.endpoint}>
            {providerLabel(setup.proposal.connection)}
          </p>
          <dl class="provider-settings-bucket-list">
            {setup.proposal.assignments.map(({ bucket, modelId }) => (
              <div key={bucket}>
                <dt>{bucket}</dt>
                <dd>{modelId}</dd>
              </div>
            ))}
          </dl>
        </>
      )}
      <div class="provider-settings-actions">
        {setup.phase !== "loading" && (
          <button
            type="button"
            class="provider-settings-primary"
            disabled={disabled || setup.phase === "saving"}
            onClick={onConfirm}
          >
            {setup.phase === "saving" ? "Saving…" : confirmLabel}
          </button>
        )}
        <button type="button" disabled={setup.phase === "saving"} onClick={onSkip}>
          {skipLabel}
        </button>
      </div>
    </section>
  );
}
