import { render } from "preact";
import { useState } from "preact/hooks";
import { ChatTabs } from "../../workspace/tabs/ChatTabs.tsx";
import type { LiveSubagent } from "../../sessions/SubagentCall.ts";
import "../../base.css";

const agents: readonly LiveSubagent[] = [
  {
    id: "child",
    parentId: "parent",
    title: "Child agent",
    modelId: "luna",
    bucket: "small",
    elapsedMilliseconds: 65_000,
    durationIncomplete: false,
    ownCost: { usd: 0.08, partial: true },
  },
  {
    id: "nested",
    parentId: "child",
    title: "Nested agent with a long title that should never wrap onto a second line",
    modelId: "terra",
    bucket: "medium",
    elapsedMilliseconds: 12_000,
    durationIncomplete: false,
    ownCost: { usd: 0.02, partial: false },
  },
  {
    id: "high",
    parentId: "parent",
    title: "High bucket agent",
    modelId: "sol",
    bucket: "large",
    elapsedMilliseconds: 42_000,
    durationIncomplete: true,
    ownCost: { usd: 0.24, partial: true },
  },
];

const modelOptions = [
  { modelId: "luna", modelLabel: "GPT-6-Luna" },
  { modelId: "terra", modelLabel: "GPT-6.1 Terra" },
  { modelId: "sol", modelLabel: "GPT-6.1 Sol" },
] as const;

function Fixture() {
  const [pinned, setPinned] = useState(false);
  return (
    <>
      <ChatTabs
        tabs={[
          {
            id: "parent",
            title: "Parent chat",
            pinned,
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
        canArrange
        onTogglePin={() => {
          setPinned((current) => !current);
          return true;
        }}
        onClose={async () => {}}
        onSnooze={async () => null}
        onReorder={() => false}
        modelOptions={modelOptions}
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
