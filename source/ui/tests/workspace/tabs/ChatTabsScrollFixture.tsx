import { render } from "preact";
import { useState } from "preact/hooks";
import { startMotionPreference } from "../../../src/preferences/MotionPreference.ts";
import { ChatTabs } from "../../../src/workspace/tabs/ChatTabs.tsx";
import { moveTab, savedTabMoveAnchor } from "../../../src/workspace/tabs/TabOrder.ts";
import "../../../src/base.css";

const initialTabs = Array.from({ length: 10 }, (_, index) => ({
  id: `chat-${index}`,
  title: `Chat number ${index}`,
  pinned: false,
  closeAvailable: true,
  snoozeAvailable: false,
  closing: false,
}));

function Fixture() {
  const [tabs, setTabs] = useState(initialTabs);
  const [active, setActive] = useState("chat-0");
  const [reorders, setReorders] = useState(0);
  return (
    <>
      <button type="button" onClick={() => setActive("chat-9")}>
        Activate last chat
      </button>
      <div style={{ display: "flex", width: "320px", height: "40px" }}>
        <ChatTabs
          tabs={tabs}
          activeId={active}
          unread={new Set()}
          emptyFocusTarget={{ current: null }}
          onOpen={setActive}
          canArrange
          onTogglePin={() => false}
          onClose={async () => {}}
          onSnooze={async () => null}
          onReorder={(id, anchor) => {
            const beforeId = savedTabMoveAnchor(
              tabs.map(({ id }) => id),
              anchor,
            );
            if (beforeId === undefined) return false;
            setTabs((current) => [...moveTab(current, id, beforeId)]);
            setReorders((current) => current + 1);
            return true;
          }}
        />
      </div>
      <output>{reorders}</output>
    </>
  );
}

startMotionPreference();
render(<Fixture />, document.body);
