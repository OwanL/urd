import type { ComponentChildren } from "preact";
import { useRef, useState } from "preact/hooks";
import { Composer } from "../../chat/composer/Composer.tsx";

export function FixtureComposer({ browserLauncher }: { browserLauncher?: ComponentChildren }) {
  const input = useRef<HTMLTextAreaElement>(null);
  const [text, setText] = useState("");
  return (
    <Composer
      input={input}
      text={text}
      hasImages={false}
      imagePreviews={null}
      onTextChange={setText}
      models={[]}
      modelKey={null}
      modelLabel="Model"
      onModelChange={() => {}}
      hasProviders={true}
      loadingModels={false}
      refreshingModels={false}
      modelsError={null}
      onSetUpProvider={() => {}}
      reasoningEffort={null}
      reasoningOptions={[]}
      onReasoningChange={() => {}}
      selectionLocked={false}
      configurationPending={false}
      canSend={true}
      canContinue={false}
      continuationAvailable={false}
      working={false}
      stopping={false}
      canStop={false}
      onSend={() => setText("")}
      onContinue={() => {}}
      onStop={() => {}}
      browserLauncher={browserLauncher}
    />
  );
}
