import "@zag-js/preact";
import { render } from "preact";
import { useRef } from "preact/hooks";
import { WorkingDirectorySetting } from "../../src/settings/WorkingDirectorySetting.tsx";
import { WorkingDirectoryRow } from "../../src/chat/working-directory/WorkingDirectoryRow.tsx";
import type { PreferencesState } from "../../src/preferences/usePreferences.ts";

function Fixture() {
  const button = useRef<HTMLButtonElement>(null);
  const directory = "C:\\work";
  const state = {
    preferences: { workingDirectory: directory, savedWorkingDirectory: directory },
    loaded: true,
    loading: false,
    loadError: null,
    pending: false,
    pendingFor: null,
    errorFor: () => null,
    conflictFor: () => false,
    refresh: async () => {},
    clearError: () => {},
    saveWorkingDirectory: async () => true,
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
      <WorkingDirectoryRow
        label="Chat directory"
        title="Chat working directory"
        directory={directory}
        disabled={false}
        busy={false}
        onSave={async () => true}
        onDraftChange={() => {}}
      />
    </>
  );
}

render(<Fixture />, document.body);
