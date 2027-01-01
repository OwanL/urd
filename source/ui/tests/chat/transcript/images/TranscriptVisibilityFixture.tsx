import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptImage } from "../../../../src/chat/transcript/images/TranscriptImage.tsx";
import { ViewportActivity } from "../../../../src/chat/transcript/viewport/ViewportActivity.ts";

const viewport = new ViewportActivity();

function Fixture() {
  const [paused, setPaused] = useState(false);
  return (
    <>
      <button
        onClick={() => {
          viewport.setRoot(paused ? viewport.node : null);
          setPaused(!paused);
        }}
      >
        {paused ? "Show transcript" : "Hide transcript"}
      </button>
      <div
        hidden={paused}
        ref={(node) => {
          viewport.attach(node);
          viewport.setRoot(node);
        }}
        data-scrollport
        style={{ height: "300px", overflow: "auto", overflowAnchor: "none" }}
      >
        <div style={{ height: "950px" }} />
        <div data-prompt>
          Example user prompt
          <TranscriptImage
            sessionId="session"
            source={{ kind: "user", imageId: "image", width: 24, height: 24 }}
            viewport={viewport}
          />
        </div>
        <div style={{ height: "850px" }} />
      </div>
    </>
  );
}

render(<Fixture />, document.body);
