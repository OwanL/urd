import type { ComponentProps, RefObject } from "preact";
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
      {location.hostname === "127.0.0.1" && <LanHostingSetting />}
      <WorkingDirectorySetting state={state} buttonRef={buttonRef} />
      <CompactionSetting {...compactionTrigger} />
      <UiPreferenceSwitch
        state={state}
        preference="attentionSounds"
        label="Question and completion sounds"
      />
      <MaxSubagentDepth {...maxSubagentDepth} />
      <DefaultSubagentProviders providers={providers} state={state} />
      <SourceSettings active={active} profileConfigurationRevision={profileConfigurationRevision} />
      <UiPreferenceSwitch state={state} preference="alwaysAnimate" label="Always animate" />
    </section>
  );
}
