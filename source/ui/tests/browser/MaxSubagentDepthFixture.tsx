import { render } from "preact";
import { useCallback, useMemo, useState } from "preact/hooks";
import type { PreferencesState } from "../../preferences/usePreferences.ts";
import { MaxSubagentDepth, useMaxSubagentDepth } from "../../settings/MaxSubagentDepth.tsx";

function Fixture() {
  const [saved, setSaved] = useState(12);
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [commits, setCommits] = useState<number[]>([]);
  const [fail, setFail] = useState(false);
  const save = useCallback(
    async (value: number) => {
      setCommits((current) => [...current, value]);
      setPending(true);
      await new Promise((resolve) => setTimeout(resolve, 80));
      setPending(false);
      if (fail) {
        setError("Save failed.");
        return false;
      }
      setError(null);
      setSaved(value);
      return true;
    },
    [fail],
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
      <output aria-label="Saved value">{saved}</output>
      <output aria-label="Committed values">{commits.join(",")}</output>
    </>
  );
}

render(<Fixture />, document.body);
