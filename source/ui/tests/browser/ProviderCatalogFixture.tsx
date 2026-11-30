import { render } from "preact";
import "../../base.css";
import { ProviderClient } from "../../providers/ProviderClient.ts";
import { ModelPicker } from "../../providers/models/ModelPicker.tsx";
import { useModelOptions } from "../../providers/models/useModelOptions.ts";
import { ProviderSettings } from "../../providers/settings/ProviderSettings.tsx";
import { useProviderSettings } from "../../providers/settings/useProviderSettings.ts";

const client = new ProviderClient(new URL(location.href));
const refreshPreferences = async () => {};

function Fixture() {
  const models = useModelOptions(client);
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
      <ProviderSettings state={state} />
      <ModelPicker
        models={models.options}
        modelKey={null}
        modelLabel="Choose model"
        loadingModels={models.loading}
        refreshingModels={models.refreshing}
        modelsError={models.error}
        onRetryModels={models.canRetry ? () => void models.retry() : undefined}
        onModelChange={() => {}}
        disabled={false}
      />
      <button type="button" onClick={models.providersChanged}>
        Notify metadata change
      </button>
    </main>
  );
}

render(<Fixture />, document.body);
