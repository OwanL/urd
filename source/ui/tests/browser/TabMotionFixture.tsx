import { render } from "preact";
import { useState } from "preact/hooks";
import { startMotionPreference } from "../../preferences/MotionPreference.ts";
import { ChatTabs } from "../../workspace/tabs/ChatTabs.tsx";
import "../../base.css";

const tab = (id: string) => ({
  id,
  title: `Chat ${id}`,
  pinned: false,
  closeAvailable: true,
  snoozeAvailable: false,
  closing: false,
});

function Fixture() {
  const [tabs, setTabs] = useState([tab("a"), tab("b"), tab("c")]);
  const [active, setActive] = useState("a");
  const [working, setWorking] = useState<string[]>([]);
  const [attached, setAttached] = useState<string | null>(null);
  return (
    <>
      <button
        type="button"
        id="add"
        onClick={() => {
          setTabs((current) => [...current, tab("d")]);
          setActive("d");
        }}
      >
        Add
      </button>
      <button
        type="button"
        id="dock"
        onClick={() => {
          setWorking(["c"]);
          setAttached("c");
          setActive("c");
        }}
      >
        Dock
      </button>
      <button
        type="button"
        id="background"
        onClick={() => {
          setTabs((current) => current.filter(({ id }) => id !== "b"));
          setWorking((current) => [...current, "b"]);
        }}
      >
        Background
      </button>
      <button
        type="button"
        id="return"
        onClick={() => {
          setTabs((current) => [...current, tab("b")]);
          setWorking((current) => current.filter((id) => id !== "b"));
        }}
      >
        Return
      </button>
      <button
        type="button"
        id="swap"
        onClick={() => {
          setWorking(["a", "c"]);
          setAttached("a");
          setActive("a");
        }}
      >
        Swap
      </button>
      <div style={{ display: "flex", width: "900px", height: "40px" }}>
        <ChatTabs
          tabs={tabs}
          activeId={active}
          workingTabs={working.map((id) => ({ id, title: `Chat ${id}` }))}
          workingTabId={attached}
          unread={new Set()}
          emptyFocusTarget={{ current: null }}
          onOpen={setActive}
          canArrange
          onTogglePin={() => false}
          onClose={async () => {}}
          onSnooze={async () => null}
          onReorder={() => false}
        />
      </div>
      <div id="transcript" tabIndex={0} style={{ height: "50px", overflow: "auto" }}>
        <div style={{ height: "500px" }}>Transcript remains unchanged</div>
      </div>
    </>
  );
}

startMotionPreference();
render(<Fixture />, document.body);
