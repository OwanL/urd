import { useCallback, useEffect, useRef, useState } from "preact/hooks";
import { requestJson } from "../http/Requests.ts";
import { ProfileToolsStatus, useProfileTools } from "../preferences/ProfileToolsLoader.tsx";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import { SetupModal } from "./SetupModal.tsx";
import type { SetupStatus } from "./SetupSteps.ts";

export type SetupState = "checking" | "required" | "complete";

const endpoint = new URL("/api/setup", window.location.href);

// Fresh profiles configure Urd in a modal over the inert workspace.
export function SetupGate({
  providerClient,
  state,
  onStateChange,
  profileConfigurationRevision = 0,
}: {
  providerClient: ProviderClient;
  state: SetupState;
  onStateChange(state: SetupState): void;
  profileConfigurationRevision?: number;
}) {
  const [status, setStatus] = useState<SetupStatus | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const readSequence = useRef(0);
  const previousConfigurationRevision = useRef(profileConfigurationRevision);
  const read = useCallback(async () => {
    const sequence = ++readSequence.current;
    setLoading(true);
    setError(null);
    try {
      const current = await requestJson<SetupStatus>(endpoint, "GET");
      if (sequence !== readSequence.current) return;
      setStatus(current);
      onStateChange(current.required ? "required" : "complete");
    } catch {
      if (sequence === readSequence.current) setError("Setup status could not be loaded.");
    } finally {
      if (sequence === readSequence.current) setLoading(false);
    }
  }, [onStateChange]);
  useEffect(() => {
    void read();
  }, [read]);
  useEffect(() => {
    if (previousConfigurationRevision.current === profileConfigurationRevision) return;
    previousConfigurationRevision.current = profileConfigurationRevision;
    if (state !== "complete") void read();
  }, [profileConfigurationRevision, read, state]);
  const tools = useProfileTools(state === "required");
  if (state === "complete") return null;
  if (status && !tools)
    return (
      <SetupModal title="Setup">
        <div class="setup-content">
          <ProfileToolsStatus label="setup" failed={tools === null} />
        </div>
      </SetupModal>
    );
  if (status && tools)
    return (
      <tools.SetupDialog
        providerClient={providerClient}
        status={status}
        profileConfigurationRevision={profileConfigurationRevision}
        onComplete={() => onStateChange("complete")}
      />
    );
  if (!error) return null;
  return (
    <SetupModal title="Setup">
      <div class="setup-content">
        <p role="alert">{error}</p>
      </div>
      <footer class="setup-actions">
        <button class="setup-primary" type="button" onClick={() => void read()} disabled={loading}>
          Retry
        </button>
      </footer>
    </SetupModal>
  );
}
