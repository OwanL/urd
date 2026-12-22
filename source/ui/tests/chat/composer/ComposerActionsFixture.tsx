import type { RefObject } from "preact";
import { render } from "preact";
import { Composer } from "../../../src/chat/composer/Composer.tsx";
import { startMotionPreference } from "../../../src/preferences/MotionPreference.ts";
import type { ReasoningEffort } from "../../../src/providers/models/ReasoningEfforts.ts";
import type { BackgroundTools } from "../../../src/sessions/SessionSnapshot.ts";
import { SessionClient } from "../../../src/sessions/SessionClient.ts";
import "../../../src/base.css";
import "../../../src/chat/composer/composer.css";

interface State {
  text: string;
  modelKey: string;
  reasoningEffort: ReasoningEffort;
  canSend: boolean;
  canContinue: boolean;
  continuationAvailable: boolean;
  canStop: boolean;
  executionId: string | null;
  interruptId: string | null;
  pendingResumeOperationId: string | null;
  activeResumeOperationId: string | null;
  resumeCheckpoint: boolean;
  activitySessionId: string | null;
  working: boolean;
  manualCompaction: boolean;
  queueDraft: boolean;
  selectionLocked: boolean;
  stopping: boolean;
  starting: boolean;
  backgroundWork: boolean;
  backgroundTools: BackgroundTools | null;
}

const models = ["gpt-6-astra", "A longer model name for narrow composer layouts"].map((name) => ({
  key: name,
  connectionId: "fixture",
  modelId: name,
  modelLabel: name,
  providerLabel: "Fixture",
  inputPrice: null,
  outputPrice: null,
  supportsImages: false,
}));
models.push({
  ...models[0]!,
  key: "other/gpt-6-astra",
  connectionId: "other",
  providerLabel: "Other provider",
});

const initial: State = {
  text: "",
  modelKey: models[0]!.key,
  reasoningEffort: "high",
  canSend: true,
  canContinue: false,
  continuationAvailable: false,
  canStop: true,
  executionId: "execution-a",
  interruptId: null,
  pendingResumeOperationId: null,
  activeResumeOperationId: null,
  resumeCheckpoint: false,
  activitySessionId: "session-a",
  working: false,
  manualCompaction: false,
  queueDraft: false,
  selectionLocked: false,
  stopping: false,
  starting: false,
  backgroundWork: false,
  backgroundTools: null,
};

startMotionPreference();

const root = document.createElement("main");
document.body.append(root);
const input: RefObject<HTMLTextAreaElement | null> = { current: null };
const activityClient = new SessionClient(new URL(location.href));
let state = { ...initial };
const calls: string[] = [];

function update(changes: Partial<State>) {
  state = { ...state, ...changes };
  render(
    <Composer
      input={input}
      text={state.text}
      hasImages={false}
      imagePreviews={null}
      onTextChange={(text) => update({ text })}
      models={models}
      modelKey={state.modelKey}
      modelLabel={
        models.find((model) => model.key === state.modelKey)?.modelLabel ?? state.modelKey
      }
      onModelChange={(modelKey) => update({ modelKey })}
      hasProviders={true}
      loadingModels={false}
      refreshingModels={false}
      modelsError={null}
      onSetUpProvider={() => {}}
      reasoningEffort={state.reasoningEffort}
      reasoningOptions={["none", "low", "medium", "high", "extraHigh"]}
      onReasoningChange={(reasoningEffort) => update({ reasoningEffort })}
      selectionLocked={state.selectionLocked}
      configurationPending={false}
      canSend={state.canSend}
      canContinue={state.canContinue}
      continuationAvailable={state.continuationAvailable}
      canStop={state.canStop}
      run={{ ...state, status: state.stopping ? "stopping" : null }}
      activityClient={activityClient}
      activitySessionId={state.activitySessionId}
      queueDraft={state.queueDraft}
      starting={state.starting}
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
      calls: () => string[];
    };
  }
}

window.composerFixture = {
  update,
  calls: () => calls,
};
update({});
