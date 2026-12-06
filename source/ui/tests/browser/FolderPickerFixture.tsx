import "@zag-js/preact";
import { render } from "preact";
import { useRef, useState } from "preact/hooks";
import { WorkingDirectorySetting } from "../../settings/WorkingDirectorySetting.tsx";
import { WorkingDirectoryRow } from "../../chat/working-directory/WorkingDirectoryRow.tsx";
import type { PreferencesState } from "../../preferences/usePreferences.ts";

function Fixture() {
  const button = useRef<HTMLButtonElement>(null);
  const setupButton = useRef<HTMLButtonElement>(null);
  const [directory, setDirectory] = useState<string | null>("C:\\work");
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const [attempts, setAttempts] = useState(0);
  const state = {
    preferences: { workingDirectory: directory },
    loaded: true,
    loading: false,
    pending,
    pendingFor: pending ? "workingDirectory" : null,
    errorFor: () => error,
    clearError: () => setError(null),
    saveWorkingDirectory: async (path: string | null) => {
      setPending(true);
      setAttempts((value) => value + 1);
      await new Promise((resolve) => setTimeout(resolve, 500));
      setPending(false);
      if (attempts === 0) {
        setError("Save failed.");
        return false;
      }
      setDirectory(path);
      return true;
    },
  } as unknown as PreferencesState;
  return (
    <>
      <section aria-label="General">
        <WorkingDirectorySetting state={state} buttonRef={button} />
        <label>
          Compaction{" "}
          <input aria-label="Compaction" type="range" min="0" max="10" defaultValue="5" />
        </label>
      </section>
      <section aria-label="Setup">
        <WorkingDirectorySetting
          state={state}
          buttonRef={setupButton}
          resettable={false}
          chosen={false}
        />
      </section>
      <WorkingDirectoryRow
        label="Chat directory"
        title="Chat working directory"
        directory={directory}
        disabled={false}
        busy={false}
        onSave={async () => true}
        onDraftChange={() => {}}
      />
      <output aria-label="Save attempts">{attempts}</output>
    </>
  );
}

render(<Fixture />, document.body);
