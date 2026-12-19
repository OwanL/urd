import type { TargetedKeyboardEvent } from "preact";
import type { RefObject } from "preact";
import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { BuildsSettings } from "../build-management/BuildsSettings.tsx";
import type { BuildsState } from "../build-management/useBuilds.ts";
import { McpSettings } from "../mcp/McpSettings.tsx";
import { useMcpSettings } from "../mcp/useMcpSettings.ts";
import { IconButton } from "../controls/IconButton.tsx";
import { Popover } from "../controls/Popover.tsx";
import { useCompactionTrigger } from "../preferences/useCompactionTrigger.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import type { ProviderClient } from "../providers/ProviderClient.ts";
import { ProviderSettings } from "../providers/settings/ProviderSettings.tsx";
import { useProviderSettings } from "../providers/settings/useProviderSettings.ts";
import { GeneralSettings } from "./GeneralSettings.tsx";
import { useMaxSubagentDepth } from "./MaxSubagentDepth.tsx";
import { ModelPreferencesSettings } from "./ModelPreferencesSettings.tsx";
import { ProtectedResourcesSettings } from "./ProtectedResourcesSettings.tsx";
import "./settings.css";

export type SettingsTab = "providers" | "general" | "model-buckets" | "prepass" | "mcp" | "builds";

const tabs: readonly SettingsTab[] = [
  "providers",
  "general",
  "model-buckets",
  "prepass",
  "mcp",
  "builds",
];
const tabLabels: Record<SettingsTab, string> = {
  providers: "Providers",
  general: "General",
  "model-buckets": "Model buckets",
  prepass: "Prepass",
  mcp: "MCP",
  builds: "Builds",
};

interface SettingsProps {
  open: boolean;
  anchor: RefObject<HTMLElement | null>;
  client: ProviderClient;
  preferences: PreferencesState;
  builds: BuildsState;
  tab: SettingsTab;
  onTabChange: (tab: SettingsTab) => void;
  onClose: (returnFocus: boolean) => void;
  onChanged: () => void;
  onProviderReady?: (connectionId: string) => Promise<boolean>;
  profileConfigurationRevision?: number;
}

// Keep this owner mounted; closing the surface stops reads, not accepted commands.
export function Settings({
  open,
  anchor,
  client,
  preferences,
  builds,
  tab,
  onTabChange,
  onClose,
  onChanged,
  onProviderReady,
  profileConfigurationRevision = 0,
}: SettingsProps) {
  const mcp = useMcpSettings(open && tab === "mcp", profileConfigurationRevision);
  const state = useProviderSettings(
    client,
    open,
    onChanged,
    tab === "providers",
    onProviderReady,
    preferences.refresh,
    true,
    profileConfigurationRevision,
  );
  const [search, setSearch] = useState("");
  const compactionTrigger = useCompactionTrigger(preferences);
  const maxSubagentDepth = useMaxSubagentDepth(preferences);
  const searchInput = useRef<HTMLInputElement>(null);
  const workingDirectoryButton = useRef<HTMLButtonElement>(null);
  const tabButtons = useRef<Partial<Record<SettingsTab, HTMLButtonElement | null>>>({});
  const id = useId();
  useLayoutEffect(() => {
    if (open) tabButtons.current[tab]?.scrollIntoView({ block: "nearest", inline: "nearest" });
  }, [open, tab]);
  if (!open) return null;

  const close = (returnFocus: boolean) => {
    setSearch("");
    if (returnFocus) anchor.current?.focus({ preventScroll: true });
    onClose(returnFocus);
  };
  const focusTab = (next: SettingsTab) => {
    onTabChange(next);
    tabButtons.current[next]?.focus();
  };
  const navigateTabs = (event: TargetedKeyboardEvent<HTMLDivElement>) => {
    if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
      event.preventDefault();
      const direction = event.key === "ArrowRight" ? 1 : -1;
      focusTab(tabs[(tabs.indexOf(tab) + direction + tabs.length) % tabs.length] ?? "providers");
    } else if (event.key === "Home" || event.key === "End") {
      event.preventDefault();
      focusTab(event.key === "Home" ? "providers" : (tabs[tabs.length - 1] ?? "providers"));
    }
  };
  return (
    <Popover
      anchor={anchor}
      class="settings-popover"
      label="Settings"
      placement="below"
      initialFocus={{
        get current() {
          const field =
            tab === "providers"
              ? searchInput.current
              : tab === "general"
                ? workingDirectoryButton.current
                : null;
          return field ?? tabButtons.current[tab] ?? null;
        },
      }}
      onClose={close}
    >
      <header class="settings-heading">
        <h2>Settings</h2>
        <IconButton icon="close" label="Close settings" onClick={() => close(true)} />
      </header>
      <div
        class="settings-tabs"
        role="tablist"
        aria-label="Settings categories"
        onKeyDown={navigateTabs}
      >
        {tabs.map((category) => (
          <button
            key={category}
            ref={(button) => {
              tabButtons.current[category] = button;
            }}
            type="button"
            id={`${id}-${category}-tab`}
            role="tab"
            aria-selected={tab === category}
            aria-controls={`${id}-${category}-panel`}
            tabIndex={tab === category ? 0 : -1}
            onClick={() => onTabChange(category)}
          >
            {tabLabels[category]}
          </button>
        ))}
      </div>
      <section
        class="settings-page"
        id={`${id}-builds-panel`}
        role="tabpanel"
        aria-labelledby={`${id}-builds-tab`}
        hidden={tab !== "builds"}
      >
        {tab === "builds" && <BuildsSettings builds={builds} />}
      </section>
      <section
        class="settings-page"
        id={`${id}-mcp-panel`}
        role="tabpanel"
        aria-labelledby={`${id}-mcp-tab`}
        hidden={tab !== "mcp"}
      >
        {tab === "mcp" && <McpSettings state={mcp} />}
      </section>
      <section
        class="settings-page"
        id={`${id}-providers-panel`}
        role="tabpanel"
        aria-labelledby={`${id}-providers-tab`}
        hidden={tab !== "providers"}
      >
        {tab === "providers" && (
          <ProviderSettings
            state={state}
            search={{ value: search, onChange: setSearch, inputRef: searchInput }}
          />
        )}
      </section>
      <section
        class="settings-page"
        id={`${id}-general-panel`}
        role="tabpanel"
        aria-labelledby={`${id}-general-tab`}
        hidden={tab !== "general"}
      >
        <GeneralSettings
          state={preferences}
          providers={state}
          active={tab === "general"}
          buttonRef={workingDirectoryButton}
          compactionTrigger={compactionTrigger}
          maxSubagentDepth={maxSubagentDepth}
          profileConfigurationRevision={profileConfigurationRevision}
        />
      </section>
      <section
        class="settings-page"
        id={`${id}-model-buckets-panel`}
        role="tabpanel"
        aria-labelledby={`${id}-model-buckets-tab`}
        hidden={tab !== "model-buckets"}
      >
        <div class="general-settings">
          <ModelPreferencesSettings
            client={client}
            state={preferences}
            view="buckets"
            active={tab === "model-buckets"}
          />
        </div>
      </section>
      <section
        class="settings-page"
        id={`${id}-prepass-panel`}
        role="tabpanel"
        aria-labelledby={`${id}-prepass-tab`}
        hidden={tab !== "prepass"}
      >
        <div class="general-settings">
          <ModelPreferencesSettings
            client={client}
            state={preferences}
            view="purposes"
            active={tab === "prepass"}
          />
          <ProtectedResourcesSettings state={preferences} active={tab === "prepass"} />
        </div>
      </section>
    </Popover>
  );
}
