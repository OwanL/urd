import { render } from "preact";
import { useState } from "preact/hooks";
import "../../../src/base.css";
import { ModelPicker, type ModelPickerOption } from "../../../src/providers/models/ModelPicker.tsx";
import { PreferencesClient } from "../../../src/preferences/PreferencesClient.ts";
import { PreferencesContext, usePreferences } from "../../../src/preferences/usePreferences.ts";

const models: ModelPickerOption[] = [
  {
    key: "one/model-a",
    connectionId: "one",
    modelId: "model-a",
    modelLabel: "Model A",
    providerLabel: "Provider One",
    inputPrice: 1,
    outputPrice: 5,
    cachePrice: 0.1,
    supportsImages: true,
  },
  {
    key: "one/claude-haiku-4.5-20261128",
    connectionId: "one",
    modelId: "claude-haiku-4.5-20261128",
    modelLabel: "Claude Haiku 4.5",
    providerLabel: "Provider One",
    inputPrice: 0.8,
    outputPrice: 4,
    supportsImages: true,
  },
  {
    key: "two/model-a",
    connectionId: "two",
    modelId: "model-a",
    modelLabel: "Model A",
    providerLabel: "Provider Two",
    inputPrice: null,
    outputPrice: null,
    supportsImages: false,
  },
  {
    key: "two/model-c",
    connectionId: "two",
    modelId: "model-c",
    modelLabel: "Model C",
    providerLabel: "Provider Two",
    inputPrice: 3,
    outputPrice: 12,
    supportsImages: false,
  },
];

const params = new URLSearchParams(window.location.search);

if (params.has("model-history")) {
  models.push(
    {
      key: "openai/gpt-5.1-luna",
      connectionId: "openai",
      modelId: "gpt-5.1-luna",
      modelLabel: "GPT-5.1 Luna",
      providerLabel: "OpenAI",
      inputPrice: 1,
      outputPrice: 5,
      supportsImages: true,
      releaseDate: "2026-10-01",
    },
    {
      key: "openai/gpt-5.2-luna",
      connectionId: "openai",
      modelId: "gpt-5.2-luna",
      modelLabel: "GPT-5.2 Luna",
      providerLabel: "OpenAI",
      inputPrice: 1,
      outputPrice: 5,
      supportsImages: true,
      releaseDate: "2026-11-01",
    },
  );
}

if (params.has("many-models")) {
  models.push(
    ...Array.from({ length: 16 }, (_, index) => ({
      key: `three/extra-${index}`,
      connectionId: "three",
      modelId: `extra-${index}`,
      modelLabel: `Extra Model ${index + 1}`,
      providerLabel: "Provider Three",
      inputPrice: 1,
      outputPrice: 2,
      supportsImages: false,
    })),
  );
}

document.body.insertAdjacentHTML(
  "afterbegin",
  `<style>
    body { margin: 40px; }
  </style>`,
);

function Fixture() {
  const [modelKey, setModelKey] = useState<string | null>(null);
  const [omitProvider, setOmitProvider] = useState(false);
  const [failed, setFailed] = useState(params.has("catalog-error"));
  const [locked, setLocked] = useState(false);
  const model = models.find(({ key }) => key === modelKey);
  const catalog = params.has("one-model")
    ? models.filter(({ key }) => key === "two/model-c")
    : omitProvider
      ? models.filter(({ connectionId }) => connectionId !== "one")
      : models;
  return (
    <main>
      <ModelPicker
        models={catalog}
        modelKey={modelKey}
        modelLabel={model?.modelLabel ?? "Choose model"}
        onModelChange={setModelKey}
        modelsError={failed ? "Catalog unavailable" : null}
        onRetryModels={failed ? () => setFailed(false) : undefined}
        disabled={locked}
      />
      {params.has("second-picker") && (
        <ModelPicker
          models={models}
          modelKey={null}
          modelLabel="Another model"
          onModelChange={setModelKey}
          disabled={false}
        />
      )}
      <output aria-label="Selected model">{modelKey}</output>
      <button type="button" onClick={() => setOmitProvider(!omitProvider)}>
        Toggle Provider One
      </button>
      <button type="button" onClick={() => setLocked(!locked)}>
        Toggle lock
      </button>
    </main>
  );
}

const client = new PreferencesClient(new URL(window.location.origin));

function App() {
  const preferences = usePreferences(client);
  return (
    <PreferencesContext.Provider value={preferences}>
      <Fixture />
    </PreferencesContext.Provider>
  );
}

render(<App />, document.body);
