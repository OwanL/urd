import { render } from "preact";
import { ChatTabs } from "../../workspace/tabs/ChatTabs.tsx";
import type { LiveSubagent } from "../../sessions/SubagentCall.ts";
import "../../base.css";

const agents: readonly LiveSubagent[] = [
  {
    id: "child",
    parentId: "parent",
    title: "Child agent",
    modelId: "fixture-model",
    elapsedMilliseconds: 65_000,
    durationIncomplete: false,
    ownCost: { usd: 0.08, partial: true },
  },
  {
    id: "nested",
    parentId: "child",
    title: "Nested agent",
    modelId: "fixture-model",
    elapsedMilliseconds: 12_000,
    durationIncomplete: false,
    ownCost: { usd: 0.02, partial: false },
  },
];

function Fixture() {
  return (
    <>
      <ChatTabs
        tabs={[
          {
            id: "parent",
            title: "Parent chat",
            status: "running",
            closeAvailable: true,
            snoozeAvailable: false,
            closing: false,
          },
        ]}
        activeId="parent"
        unread={new Set()}
        emptyFocusTarget={{ current: null }}
        onOpen={() => {}}
        onClose={async () => {}}
        onSnooze={async () => null}
        onReorder={() => {}}
        modelOptions={[{ modelId: "fixture-model", modelLabel: "Claude Sonnet 4.6" }]}
        loadSubagents={async () => agents}
        onOpenSubagent={(_rootId, path) => {
          const opened = path.at(-1)?.id ?? "";
          document.querySelector("output")!.textContent = opened;
        }}
      />
      <output />
    </>
  );
}

render(<Fixture />, document.body);
