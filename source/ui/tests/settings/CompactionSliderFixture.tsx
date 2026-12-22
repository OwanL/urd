import "@zag-js/preact";
import { render } from "preact";
import { useState } from "preact/hooks";
import { CompactionSetting } from "../../src/settings/CompactionSetting.tsx";

function Fixture() {
  const [commits, setCommits] = useState<number[]>([]);
  return (
    <>
      <CompactionSetting
        tokens={commits.at(-1) ?? 150_000}
        disabled={false}
        error={null}
        commit={(tokens) => setCommits((current) => [...current, tokens])}
      />
      <output aria-label="Committed values">{commits.join(",")}</output>
    </>
  );
}

render(<Fixture />, document.body);
