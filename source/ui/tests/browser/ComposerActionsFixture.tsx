import type { RefObject } from "preact";
import { render } from "preact";
import { Composer } from "../../chat/composer/Composer.tsx";
import {
  applyMotionPreference,
  startMotionPreference,
} from "../../preferences/MotionPreference.ts";
import type { ReasoningEffort } from "../../providers/models/ReasoningEfforts.ts";
import type { BackgroundTools } from "../../sessions/SessionSnapshot.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";
import "../../base.css";
import "../../chat/composer/composer.css";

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
  priceSource: null,
  priceCapturedAt: null,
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
const settings = document.createElement("div");
document.body.append(settings);
function setAlwaysAnimate(enabled: boolean) {
  applyMotionPreference(enabled);
  render(
    <label>
      <input
        type="checkbox"
        checked={enabled}
        onChange={(event) => setAlwaysAnimate(event.currentTarget.checked)}
      />
      Always animate
    </label>,
    settings,
  );
}
setAlwaysAnimate(false);
const input: RefObject<HTMLTextAreaElement | null> = { current: null };
const activityClient = new SessionClient(new URL(location.href));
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
      executionId={state.executionId}
      interruptId={state.interruptId}
      pendingResumeOperationId={state.pendingResumeOperationId}
      activeResumeOperationId={state.activeResumeOperationId}
      resumeCheckpoint={state.resumeCheckpoint}
      activityClient={activityClient}
      activitySessionId={state.activitySessionId}
      working={state.working}
      manualCompaction={state.manualCompaction}
      queueDraft={state.queueDraft}
      stopping={state.stopping}
      starting={state.starting}
      backgroundWork={state.backgroundWork}
      backgroundTools={state.backgroundTools}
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
    render(null, root);
    setAlwaysAnimate(false);
    state = { ...initial };
    calls = [];
    update({});
  },
  calls: () => calls,
};
update({});
