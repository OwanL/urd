import type { ComponentProps, RefObject } from "preact";
import { useEffect, useId, useRef, useState } from "preact/hooks";
import vsCodeIcon from "../controls/vscode.svg";
import { RequestError } from "../http/RequestError.ts";
import { requestEmpty, requestJson } from "../http/Requests.ts";
import type { CompactionTrigger } from "../preferences/useCompactionTrigger.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import type { ProviderSettingsState } from "../providers/settings/useProviderSettings.ts";
import { CompactionSetting } from "./CompactionSetting.tsx";
import { DefaultSubagentProviders } from "./DefaultSubagentProviders.tsx";
import { MaxSubagentDepth } from "./MaxSubagentDepth.tsx";
import { SourceSettings } from "./SourceSettings.tsx";
import { UiPreferenceSwitch } from "./UiPreferenceSwitch.tsx";
import { WorkingDirectorySetting } from "./WorkingDirectorySetting.tsx";
import { LanHostingSetting } from "./LanHostingSetting.tsx";

function vscodeError(failure: unknown): string {
  const body = failure instanceof RequestError ? failure.responseBody : null;
  return typeof body === "object" &&
    body !== null &&
    "error" in body &&
    typeof body.error === "string"
    ? body.error
    : "Could not request VS Code. Check that it is installed, then retry.";
}

function OpenUrdInVsCodeSetting({ active }: { active: boolean }) {
  const errorId = useId();
  const [available, setAvailable] = useState(false);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const busy = useRef(false);

  useEffect(() => {
    setAvailable(false);
    if (!active || window.top !== window.self || window.location.hostname !== "127.0.0.1") return;
    const controller = new AbortController();
    void requestJson<{ available?: boolean }>(
      new URL("/api/hosting/vscode", window.location.origin),
      "GET",
      undefined,
      controller.signal,
    )
      .then((result) => !controller.signal.aborted && setAvailable(result?.available === true))
      // Capability failures only hide this optional action.
      .catch(() => {});
    return () => controller.abort();
  }, [active]);

  const open = async () => {
    if (busy.current || !available) return;
    busy.current = true;
    setPending(true);
    setError(null);
    try {
      await requestEmpty(new URL("/api/hosting/vscode", window.location.origin), "POST", {});
    } catch (failure) {
      setError(vscodeError(failure));
    } finally {
      busy.current = false;
      setPending(false);
    }
  };

  if (!active || !available) return null;
  return (
    <>
      <button
        type="button"
        class="open-in-vscode"
        disabled={pending}
        aria-busy={pending}
        aria-describedby={error ? errorId : undefined}
        onClick={() => void open()}
      >
        <img src={vsCodeIcon} width={16} height={16} alt="" draggable={false} />
        {pending ? "Sending…" : error ? "Retry" : "Open Urd in VS Code"}
      </button>
      {error && (
        <div class="general-settings-feedback">
          <p id={errorId} role="alert">
            {error}
          </p>
        </div>
      )}
    </>
  );
}

interface GeneralSettingsProps {
  state: PreferencesState;
  providers: ProviderSettingsState;
  active: boolean;
  buttonRef: RefObject<HTMLButtonElement | null>;
  compactionTrigger: CompactionTrigger;
  maxSubagentDepth: ComponentProps<typeof MaxSubagentDepth>;
  profileConfigurationRevision?: number;
}

export function GeneralSettings({
  state,
  providers,
  active,
  buttonRef,
  compactionTrigger,
  maxSubagentDepth,
  profileConfigurationRevision = 0,
}: GeneralSettingsProps) {
  return (
    <section
      class="general-settings general-preferences"
      aria-label="General"
      aria-busy={state.loading || state.pending}
    >
      <OpenUrdInVsCodeSetting active={active} />
      {location.hostname === "127.0.0.1" && <LanHostingSetting />}
      <WorkingDirectorySetting state={state} buttonRef={buttonRef} />
      <CompactionSetting {...compactionTrigger} />
      <MaxSubagentDepth {...maxSubagentDepth} />
      <DefaultSubagentProviders providers={providers} state={state} />
      <SourceSettings active={active} profileConfigurationRevision={profileConfigurationRevision} />
      <UiPreferenceSwitch
        state={state}
        preference="attentionSounds"
        label="Question and completion sounds"
      />
      <UiPreferenceSwitch state={state} preference="alwaysAnimate" label="Always animate" />
    </section>
  );
}
