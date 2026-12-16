import { render } from "preact";
import { ActivityRows } from "../../chat/composer/ActivityRows.tsx";
import type { ActivityNode } from "../../sessions/SessionActivity.ts";
import "../../base.css";
import "../../chat/composer/activity.css";

const node: ActivityNode = {
  sessionId: "parent",
  executionId: "parent-execution",
  phase: null,
  calls: [
    {
      requestId: "parent-request",
      callId: "parent-call",
      name: "subagent",
      label: "Nested child",
      startedAt: new Date().toISOString(),
      isBackground: false,
      stopping: false,
      canCancel: false,
      agent: {
        sessionId: "child",
        executionId: "child-execution",
        phase: null,
        calls: [
          {
            requestId: "child-request",
            callId: "child-call",
            name: "browser",
            startedAt: new Date().toISOString(),
            isBackground: true,
            stopping: false,
            canCancel: false,
            agent: null,
          },
        ],
      },
    },
  ],
};

render(
  <ActivityRows
    node={node}
    now={Date.now()}
    stopStates={new Map()}
    tabKey={undefined}
    canStop={false}
    onFocusCall={() => {}}
    onStop={() => {}}
  />,
  document.body,
);
