import { FakeAudioContext } from "./FakeAudioContext.ts";
import { render } from "preact";
import { BrowserViewer } from "../../../src/chat/browser/BrowserViewer.tsx";
import { BrowserPageStream } from "../../../src/chat/browser/BrowserPageStream.ts";
import type {
  BrowserAudioPacket,
  BrowserPageCommand,
  BrowserPageControlReply,
} from "../../../src/chat/browser/BrowserPage.ts";
import type { BrowserPageStreamHandlers } from "../../../src/chat/browser/BrowserPageStream.ts";
import "../../../src/base.css";
import "../../../src/chat/browser/browser-viewer.css";

const commands: Array<{ pageId: string; command: BrowserPageCommand }> = [];
const connected = new WeakSet<BrowserPageStream>();
Object.assign(window, {
  AudioContext: FakeAudioContext,
  RTCPeerConnection: undefined,
  browserAudioContexts: FakeAudioContext.created,
  browserAudioCommands: commands,
});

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
  if (!connected.has(this)) return false;
  commands.push({ pageId: (this as unknown as { pageId: string }).pageId, command });
  return true;
};
BrowserPageStream.prototype.close = function () {
  connected.delete(this);
};
BrowserPageStream.prototype.open = function () {
  const handlers = (this as unknown as { handlers: BrowserPageStreamHandlers }).handlers;
  const open = () => {
    connected.add(this);
    handlers.stateChange("open", null);
  };
  const stream = {
    control: (reply: BrowserPageControlReply) => handlers.control(reply),
    audio: (packet: BrowserAudioPacket) => handlers.audio(packet),
    close: () => {
      connected.delete(this);
      handlers.stateChange("closed", "Connection lost.");
    },
    reopen: open,
  };
  Object.assign(window, { browserAudioStream: stream });
  open();
};

function Fixture() {
  return (
    <div class="chat-view" style={{ display: "flex", width: "100%", height: "100%" }}>
      <BrowserViewer
        sessionId="audio-session"
        active
        visible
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
