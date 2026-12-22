import { render } from "preact";
import { useCallback, useMemo, useState } from "preact/hooks";
import type { PreferencesState } from "../../src/preferences/usePreferences.ts";
import { MaxSubagentDepth, useMaxSubagentDepth } from "../../src/settings/MaxSubagentDepth.tsx";

function Fixture() {
  const [saved, setSaved] = useState(12);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [commits, setCommits] = useState<number[]>([]);
  const [fail, setFail] = useState(false);
  const save = useCallback(
    async (value: number, expected: number) => {
      setCommits((current) => [...current, value]);
      setPending(true);
      await new Promise((resolve) => setTimeout(resolve, 10));
      setPending(false);
      if (fail || expected !== saved) {
        setError(fail ? "Save failed." : "Stale selection.");
        return false;
      }
      setError(null);
      setSaved(value);
      return true;
    },
    [fail, saved],
  );
  const state = useMemo(
    () =>
      ({
        preferences: { maxSubagentDepth: saved },
        loaded: true,
        pending,
        pendingFor: pending ? "maxSubagentDepth" : null,
        errorFor: (key: string) => (key === "maxSubagentDepth" ? error : null),
        clearError: () => setError(null),
        saveMaxSubagentDepth: save,
      }) as unknown as PreferencesState,
    [error, pending, save, saved],
  );
  const slider = useMaxSubagentDepth(state);
  return (
    <>
      <MaxSubagentDepth {...slider} />
      <button onClick={() => setFail((current) => !current)}>Toggle failure</button>
      <button onClick={() => setSaved(3)}>Peer edit</button>
      <output aria-label="Saved value">{saved}</output>
      <output aria-label="Committed values">{commits.join(",")}</output>
    </>
  );
}

render(<Fixture />, document.body);
