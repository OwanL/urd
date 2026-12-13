import { render } from "preact";
import { BrowserViewer } from "../../chat/browser/BrowserViewer.tsx";
import { BrowserPageStream } from "../../chat/browser/BrowserPageStream.ts";
import type {
  BrowserPageCommand,
  BrowserPageControlReply,
} from "../../chat/browser/BrowserPage.ts";
import type { BrowserPageStreamHandlers } from "../../chat/browser/BrowserPageStream.ts";
import "../../base.css";
import "../../chat/browser/browser-viewer.css";

const commands: Array<{ pageId: string; command: BrowserPageCommand }> = [];
Object.assign(window, { browserAudioCommands: commands });

window.fetch = async (input) => {
  if (String(input).endsWith("/browser"))
    return Response.json({
      pages: [
        {
          id: "first",
          ownerId: "owner",
          title: "First page",
          url: "https://first.example",
          active: true,
        },
        {
          id: "second",
          ownerId: "owner",
          title: "Second page",
          url: "https://second.example",
          active: false,
        },
      ],
    });
  return new Response(null, { status: 404 });
};

BrowserPageStream.prototype.send = function (command) {
  commands.push({ pageId: (this as unknown as { pageId: string }).pageId, command });
  return true;
};
BrowserPageStream.prototype.close = () => {};
BrowserPageStream.prototype.open = function () {
  const handlers = (this as unknown as { handlers: BrowserPageStreamHandlers }).handlers;
  const stream = {
    control: (reply: BrowserPageControlReply) => handlers.control(reply),
    close: () => handlers.stateChange("closed", "Connection lost."),
    reopen: () => handlers.stateChange("open", null),
  };
  Object.assign(window, { browserAudioStream: stream });
  handlers.stateChange("open", null);
};

function Fixture() {
  return (
    <div class="chat-view" style={{ display: "flex", width: "100%", height: "100%" }}>
      <BrowserViewer
        sessionId="audio-session"
        active
        refresh={0}
        browserRefresh={0}
        onReturnToQuestion={undefined}
      >
        {(launcher) => <div style={{ flex: 1 }}>{launcher}</div>}
      </BrowserViewer>
    </div>
  );
}

render(<Fixture />, document.body);
