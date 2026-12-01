import type { RefObject } from "preact";
import { render } from "preact";
import { useState } from "preact/hooks";
import { Composer } from "../../chat/composer/Composer.tsx";
import { startMotionPreference } from "../../preferences/MotionPreference.ts";
import "../../chat/composer/composer.css";

const root = document.createElement("main");
document.body.append(root);
document.head.insertAdjacentHTML(
  "beforeend",
  `<style>
    * { box-sizing: border-box; }
    body { margin: 0; font: 14px sans-serif; }
    main { height: 100dvh; width: 100%; display: flex; flex-direction: column; justify-content: flex-end; }
  </style>`,
);

startMotionPreference();

const inputRef: RefObject<HTMLTextAreaElement | null> = { current: null };

function Fixture() {
  const [text, setText] = useState("");
  return (
    <Composer
      input={inputRef}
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
      onRetryModels={() => {}}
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
    />
  );
}

render(<Fixture />, root);
