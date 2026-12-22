import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptImage } from "../../../../src/chat/transcript/images/TranscriptImage.tsx";
import { ViewportActivity } from "../../../../src/chat/transcript/viewport/ViewportActivity.ts";

const viewport = new ViewportActivity();
const attachRoot = (root: HTMLDivElement | null) => viewport.setRoot(root);
const entry = {
  executionId: "execution",
  entryId: "entry",
  kind: "text",
  historyRevision: 7,
} as const;

function Fixture() {
  const [first, setFirst] = useState(true);
  return (
    <>
      <button onClick={() => setFirst(!first)}>{first ? "Unmount" : "Remount"} first image</button>
      <div ref={attachRoot} id="viewport" style={{ height: "300px", overflow: "auto" }}>
        <div style={{ height: "800px" }}>
          <div style={{ height: "200px" }} />
          {first && (
            <TranscriptImage
              sessionId="session"
              viewport={viewport}
              alt="Managed"
              source={{ kind: "managed", key: "a".repeat(64), entry, width: 40, height: 20 }}
            />
          )}
        </div>
        <div style={{ height: "800px" }}>
          <TranscriptImage
            sessionId="session"
            viewport={viewport}
            alt="Pasted"
            source={{ kind: "user", imageId: "pasted", width: 40, height: 20 }}
          />
        </div>
        <TranscriptImage
          sessionId="session"
          viewport={viewport}
          alt="Oversized legacy"
          source={{ kind: "user", imageId: "legacy", width: 3000, height: 2200 }}
        />
      </div>
    </>
  );
}

const cases = {
  retry: ["recover", "offline"],
  validation: ["rotated", "unrotated", "broken", "wrong-media", "missing", "linked"],
  release: ["unavailable", "following"],
  swap: ["first", "second"],
} as const;

function ResilienceFixture({ scenario }: { scenario: keyof typeof cases }) {
  const oversized = scenario === "release" || scenario === "swap";
  return (
    <div ref={attachRoot} id="viewport" style={{ height: "500px", overflow: "auto" }}>
      {cases[scenario].map((name) => {
        const managed = name === "rotated" || name === "unrotated" || name === "linked";
        const image = (
          <TranscriptImage
            key={name}
            sessionId="session"
            viewport={viewport}
            alt={name}
            canOpen={managed && name !== "linked"}
            source={
              managed
                ? {
                    kind: "managed",
                    key: "b".repeat(64),
                    entry: { ...entry, entryId: name },
                    width: 40,
                    height: 20,
                  }
                : {
                    kind: "user",
                    imageId: name,
                    width: oversized ? 3000 : 40,
                    height: oversized ? 2200 : 20,
                  }
            }
          />
        );
        return name === "linked" ? (
          <a key={name} href="#destination">
            {image}
          </a>
        ) : (
          image
        );
      })}
    </div>
  );
}

const scenario = new URLSearchParams(location.search).get("case") as keyof typeof cases | null;
render(scenario ? <ResilienceFixture scenario={scenario} /> : <Fixture />, document.body);
