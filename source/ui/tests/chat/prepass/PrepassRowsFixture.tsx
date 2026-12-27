import { render } from "preact";
import { PrepassRows, type ResponseStatusContext } from "../../../src/chat/prepass/PrepassRows.tsx";
import type { PrepassSummary } from "../../../src/sessions/transcript/Prepass.ts";
import { deferred } from "../../support/Deferred.ts";

const detail = deferred<void>();
let detailReads = 0;
const context: ResponseStatusContext = {
  client: {
    getPrepassDetails: async () => {
      detailReads++;
      await detail.promise;
      throw new Error("Fixture detail unavailable");
    },
  } as unknown as ResponseStatusContext["client"],
  sessionId: "test",
  modelNames: new Map(),
  visible: true,
};
const root = document.createElement("main");
document.body.append(root);

function show(state: string, length: number, key: string) {
  const rows: PrepassSummary[] = ["tools", "skills", "instructions", "title"].map((category) => ({
    boundaryId: "test",
    category,
    state,
    candidateCount: null,
    resultCount: null,
  }));
  render(
    <div key={key}>
      {Array.from({ length }, (_, i) => (
        <p key={i}>Earlier transcript row {i}</p>
      ))}
      <PrepassRows preparation={rows} context={context} historyRevision={1} />
      <p id="following">Following transcript row</p>
    </div>,
    root,
  );
}

Object.assign(window, {
  showPrepass: show,
  prepassDetailReads: () => detailReads,
  finishPrepassDetails: detail.resolve,
});
