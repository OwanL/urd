import type { RefObject } from "preact";
import { useState } from "preact/hooks";
import type { ProfileSecretsView } from "./useProfileSecrets.ts";

export function ProfileSecretsStatus({
  view,
  noticeRef,
  setup = false,
  showAvailable = false,
  onRetry,
  onCopied,
}: {
  view: ProfileSecretsView;
  noticeRef: RefObject<HTMLDivElement | null>;
  setup?: boolean;
  showAvailable?: boolean;
  onRetry: () => void;
  onCopied: () => void;
}) {
  if (view.state === "available")
    return showAvailable && view.message ? (
      <p class="provider-settings-secondary" role="status">
        {view.message}
      </p>
    ) : null;
  if (view.state === "unavailable" && "setupCommand" in view && view.setupCommand)
    return (
      <SetupNotice
        key={view.setupCommand}
        command={view.setupCommand}
        noticeRef={noticeRef}
        setup={setup}
        onCopied={onCopied}
      />
    );
  if (view.state === "checking" || view.state === "initializing" || view.state === "retrying")
    return (
      <p class="provider-settings-secondary" role="status">
        {view.state === "retrying"
          ? "Retrying credential storage…"
          : "Checking credential storage…"}
      </p>
    );
  return (
    <div ref={noticeRef} class="provider-settings-warning">
      <p role="status">{failureMessage(view)}</p>
      {view.state !== "remote" && view.state !== "unsupported" && (
        <div>
          <button type="button" onClick={onRetry}>
            Retry
          </button>
        </div>
      )}
    </div>
  );
}

function failureMessage(view: ProfileSecretsView): string {
  if ("message" in view && view.message) return view.message;
  switch (view.state) {
    case "remote":
      return "Manage credential storage on the Urd host.";
    case "unsupported":
      return "This host cannot report credential storage readiness. Update Urd on the host.";
    case "invalidData":
      return "Saved credential data could not be read. Check the profile and its original vault key before retrying.";
    case "keyUnavailable":
      return "The original profile key is unavailable. Unlock the original OS vault and retry.";
    case "error":
      return "Could not check credential storage.";
    default:
      return "Credential storage is unavailable. Unlock the OS vault and retry in Settings.";
  }
}

function SetupNotice({
  command,
  noticeRef,
  setup,
  onCopied,
}: {
  command: string;
  noticeRef: RefObject<HTMLDivElement | null>;
  setup: boolean;
  onCopied: () => void;
}) {
  const [feedback, setFeedback] = useState("Copy");
  const copying = feedback === "Copying…";
  const copy = async () => {
    if (copying) return;
    setFeedback("Copying…");
    try {
      await navigator.clipboard.writeText(command);
    } catch {
      setFeedback("Copy failed");
      return;
    }
    setFeedback("Copied");
    onCopied();
  };
  return (
    <div
      ref={noticeRef}
      class={setup ? "provider-settings-credential-command" : "provider-settings-warning"}
    >
      <p class="provider-settings-secondary">Run on the Urd host. Restarts Urd.</p>
      <div class="provider-settings-command-row">
        <pre tabIndex={0} aria-label="Setup command">
          <code>{command}</code>
        </pre>
        <button
          type="button"
          aria-disabled={copying}
          aria-live="polite"
          onClick={() => void copy()}
        >
          {feedback}
        </button>
      </div>
    </div>
  );
}
