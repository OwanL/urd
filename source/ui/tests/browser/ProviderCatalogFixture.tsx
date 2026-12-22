import { render } from "preact";
import { useRef, useState } from "preact/hooks";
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
  const [selected, setSelected] = useState<string | null>(null);
  const [search, setSearch] = useState("");
  const [show, setShow] = useState(true);
  const inputRef = useRef<HTMLInputElement>(null);
  const selectedModel = models.options.find((option) => option.key === selected);
  const state = useProviderSettings(
    client,
    show,
    models.providersChanged,
    show,
    models.providerReady,
    refreshPreferences,
  );
  return (
    <main>
      <button type="button" onClick={() => setShow(!show)}>
        Toggle providers
      </button>
      {show && (
        <ProviderSettings state={state} search={{ value: search, onChange: setSearch, inputRef }} />
      )}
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
