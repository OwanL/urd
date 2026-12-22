import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptImage } from "../../../../src/chat/transcript/images/TranscriptImage.tsx";
import { ViewportActivity } from "../../../../src/chat/transcript/viewport/ViewportActivity.ts";
import { StoredUserImage } from "../../../../src/chat/user-images/StoredUserImage.tsx";

const viewport = new ViewportActivity();
const draft = location.search === "?draft";

function Fixture() {
  const [paused, setPaused] = useState(false);
  return (
    <>
      <button
        onClick={() => {
          if (!draft) viewport.setRoot(paused ? viewport.node : null);
          setPaused(!paused);
        }}
      >
        {paused ? "Show transcript" : "Hide transcript"}
      </button>
      <div
        hidden={!draft && paused}
        ref={attach}
        data-scrollport
        style={{ height: "300px", overflow: "auto", overflowAnchor: "none" }}
      >
        <div style={{ height: "950px" }} />
        <div data-prompt>
          Example user prompt
          {draft ? (
            ["a", "b", "c"].map((imageId) => (
              <StoredUserImage
                key={imageId}
                sessionId="session"
                image={{ imageId, width: 24, height: 24 }}
                paused={paused}
              />
            ))
          ) : (
            <TranscriptImage
              sessionId="session"
              source={{ kind: "user", imageId: "image", width: 24, height: 24 }}
              viewport={viewport}
            />
          )}
        </div>
        <div style={{ height: "850px" }} />
      </div>
    </>
  );
}

function attach(node: HTMLDivElement | null) {
  viewport.attach(node);
  if (!draft) viewport.setRoot(node);
}

render(<Fixture />, document.body);
