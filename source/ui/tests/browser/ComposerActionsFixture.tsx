import type { RefObject } from "preact";
import { render } from "preact";
import { Composer } from "../../chat/composer/Composer.tsx";
import "../../base.css";
import "../../chat/composer/composer.css";

interface State {
  text: string;
  canSend: boolean;
  canContinue: boolean;
  continuationAvailable: boolean;
  canStop: boolean;
  executionId: string | null;
  working: boolean;
  stopping: boolean;
  starting: boolean;
  backgroundWork: boolean;
}

const initial: State = {
  text: "",
  canSend: true,
  canContinue: false,
  continuationAvailable: false,
  canStop: true,
  executionId: "execution-a",
  working: false,
  stopping: false,
  starting: false,
  backgroundWork: false,
};

const root = document.createElement("main");
document.body.append(root);
const input: RefObject<HTMLTextAreaElement | null> = { current: null };
let state = { ...initial };
let calls: string[] = [];

function update(changes: Partial<State>) {
  state = { ...state, ...changes };
  render(
    <Composer
      input={input}
      text={state.text}
      hasImages={false}
      imagePreviews={null}
      onTextChange={(text) => update({ text })}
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
      canSend={state.canSend}
      canContinue={state.canContinue}
      continuationAvailable={state.continuationAvailable}
      canStop={state.canStop}
      executionId={state.executionId}
      working={state.working}
      stopping={state.stopping}
      starting={state.starting}
      backgroundWork={state.backgroundWork}
      onSend={() => calls.push("send")}
      onContinue={() => calls.push("continue")}
      onStop={() => calls.push("stop")}
    />,
    root,
  );
}

declare global {
  interface Window {
    composerFixture: {
      update: (changes: Partial<State>) => void;
      reset: () => void;
      calls: () => string[];
      rememberedButton?: Element | null;
    };
  }
}

window.composerFixture = {
  update,
  reset: () => {
    state = { ...initial };
    calls = [];
    update({});
  },
  calls: () => calls,
};
update({});
