import { render } from "preact";
import { useState } from "preact/hooks";
import type { PreferencesState } from "../../preferences/usePreferences.ts";
import { MaxSubagentDepth } from "../../settings/MaxSubagentDepth.tsx";

function Fixture() {
  const [saved, setSaved] = useState(3);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [commits, setCommits] = useState<number[]>([]);
  const [fail, setFail] = useState(false);
  const state = {
    preferences: { maxSubagentDepth: saved },
    loaded: true,
    pending,
    pendingFor: pending ? "maxSubagentDepth" : null,
    errorFor: () => error,
    clearError: () => setError(null),
    saveMaxSubagentDepth: async (value: number) => {
      setCommits((current) => [...current, value]);
      setPending(true);
      await new Promise((resolve) => setTimeout(resolve, 100));
      setPending(false);
      if (fail) {
        setError("Save failed.");
        return false;
      }
      setSaved(value);
      return true;
    },
  } as unknown as PreferencesState;
  return (
    <>
      <MaxSubagentDepth state={state} />
      <button onClick={() => setSaved(9)}>External change</button>
      <button onClick={() => setFail((current) => !current)}>Toggle failure</button>
      <output aria-label="Committed values">{commits.join(",")}</output>
    </>
  );
}

render(<Fixture />, document.body);
