import { render } from "preact";
import { useState } from "preact/hooks";
import { StoredUserImage } from "../../chat/user-images/StoredUserImage.tsx";

function Fixture() {
  const [root, setRoot] = useState<HTMLDivElement | null>(null);
  const [paused, setPaused] = useState(false);
  return (
    <>
      <button onClick={() => setPaused(!paused)}>
        {paused ? "Show transcript" : "Hide transcript"}
      </button>
      <div
        hidden={paused}
        ref={setRoot}
        data-scrollport
        style={{ height: "300px", overflow: "auto", overflowAnchor: "none" }}
      >
        <div style={{ height: "950px" }} />
        <div data-prompt>
          Example user prompt
          <StoredUserImage
            sessionId="session"
            image={{ imageId: "image", width: 24, height: 24 }}
            root={root}
            paused={paused}
          />
        </div>
        <div style={{ height: "850px" }} />
      </div>
    </>
  );
}

render(<Fixture />, document.body);
