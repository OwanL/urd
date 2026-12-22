import "@zag-js/preact";
import { render } from "preact";
import { useEffect, useRef, useState } from "preact/hooks";
import { WorkingDirectorySetting } from "../../src/settings/WorkingDirectorySetting.tsx";
import { WorkingDirectoryRow } from "../../src/chat/working-directory/WorkingDirectoryRow.tsx";
import type { PreferencesState } from "../../src/preferences/usePreferences.ts";

function Fixture() {
  const button = useRef<HTMLButtonElement>(null);
  const [directory, setDirectory] = useState<string | null>("C:\\work");
  const [error, setError] = useState<string | null>(null);
  const [conflict, setConflict] = useState(false);
  const [pending, setPending] = useState(false);
  const [attempts, setAttempts] = useState(0);
  const [saves, setSaves] = useState<{ path: string | null; expected: string | null }[]>([]);
  useEffect(() => {
    const refresh = () => setDirectory("C:\\peer");
    window.addEventListener("refresh-directory", refresh);
    return () => window.removeEventListener("refresh-directory", refresh);
  }, []);
  const state = {
    preferences: { workingDirectory: directory, savedWorkingDirectory: directory },
    loaded: true,
    loading: false,
    loadError: null,
    pending,
    pendingFor: pending ? "workingDirectory" : null,
    errorFor: () => error,
    conflictFor: () => conflict,
    refresh: async () => {},
    clearError: () => {
      setError(null);
      setConflict(false);
    },
    saveWorkingDirectory: async (path: string | null, expected: string | null) => {
      setPending(true);
      setAttempts((value) => value + 1);
      setSaves((value) => [...value, { path, expected }]);
      if (expected !== directory) {
        setPending(false);
        setError("Working directory changed elsewhere. Review it and try again.");
        setConflict(true);
        return false;
      }
      if (attempts === 0)
        await new Promise<void>((resolve) =>
          window.addEventListener("finish-save", () => resolve(), { once: true }),
        );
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
      <output aria-label="Save expectations">{JSON.stringify(saves)}</output>
    </>
  );
}

render(<Fixture />, document.body);
