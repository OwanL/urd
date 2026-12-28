import { render } from "preact";
import { useState } from "preact/hooks";
import "../../../src/base.css";
import { ProviderClient } from "../../../src/providers/ProviderClient.ts";
import { ModelPicker } from "../../../src/providers/models/ModelPicker.tsx";
import { useModelOptions } from "../../../src/providers/models/useModelOptions.ts";
import { ProviderSettings } from "../../../src/providers/settings/ProviderSettings.tsx";
import { useProviderSettings } from "../../../src/providers/settings/useProviderSettings.ts";

const client = new ProviderClient(new URL(location.href));
const refreshPreferences = async () => {};
const onboarding = new URLSearchParams(location.search).has("onboarding");

function Fixture() {
  const models = useModelOptions(client);
  const [selected, setSelected] = useState<string | null>(null);
  const selectedModel = models.options.find((option) => option.key === selected);
  const state = useProviderSettings(
    client,
    true,
    models.providersChanged,
    true,
    models.providerReady,
    refreshPreferences,
  );
  return (
    <main>
      <ProviderSettings
        state={state}
        initialScreen={onboarding ? "chooser" : "overview"}
        onboarding={onboarding}
      />
      <ModelPicker
        models={models.options}
        modelKey={selected}
        modelLabel={selectedModel?.modelLabel ?? "Choose model"}
        loadingModels={models.loading}
        refreshingModels={models.refreshing}
        modelsError={models.error}
        onRetryModels={models.canRetry ? () => void models.retry() : undefined}
        onModelChange={setSelected}
        disabled={false}
      />
      <output aria-label="Selected model">{selected}</output>
      <button type="button" onClick={models.providersChanged}>
        Notify metadata change
      </button>
      <button type="button" onClick={() => render(null, document.body)}>
        Unmount settings
      </button>
    </main>
  );
}

render(<Fixture />, document.body);
