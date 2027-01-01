import { render } from "preact";
import { useMemo, useState } from "preact/hooks";
import { TranscriptViewport } from "../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import type { TranscriptWindow } from "../../../../src/sessions/transcript/TranscriptProtocol.ts";

const client = new SessionClient(new URL(window.location.origin));
const target = { kind: "tail" } as const;
const imageKey = "a".repeat(64);

function reply(update: number): TranscriptWindow {
  const historyRevision = update >= 3 ? 1 : 0;
  const closed = update >= 2;
  const entry = { kind: "text", executionId: "run", entryId: "reply", historyRevision } as const;
  const cursor = {
    message: { executionId: "run", messageId: "reply", role: "assistant", historyRevision },
    segmentIndex: 0,
    utf8Offset: 0,
  } as const;
  const source = { start: 0, end: 100 + update };
  const stamp = String(update);
  return {
    state: {
      sessionId: "session",
      historyRevision,
      positionVersion: update,
      entryCount: 1,
      totalWeight: 1,
    },
    formatterVersion: 10,
    hasBefore: false,
    hasAfter: false,
    beforeCursor: null,
    afterCursor: null,
    anchor: null,
    rows: [
      {
        entryOrder: 1,
        entry: {
          entry,
          createdAt: null,
          tool: null,
          text: {
            from: cursor,
            availableThrough: { ...cursor, utf8Offset: source.end },
            isClosed: closed,
            finalOutputCommitted: closed,
          },
        },
        child: null,
        fold: null,
        toolLabel: null,
        managedImages: [{ key: imageKey, byteLength: 68, width: 1, height: 1 }],
      },
    ],
    blocks: [
      {
        id: "reply-block",
        entryOrder: 1,
        kind: "markdown",
        contentStamp: stamp,
        markdown: {
          id: "reply-block",
          identity: { entryId: "reply", messageId: "reply", entryOrder: 1 },
          representationVersion: 9,
          order: 0,
          kind: "markdown",
          contentStamp: stamp,
          source,
          geometry: { textUtf8Bytes: source.end, lineBreaks: 0 },
          contexts: [
            { kind: "paragraph", sourceStart: 0 },
            { kind: "image", parent: 1, sourceStart: 20, textStart: 1 },
            ...(update ? [{ kind: "link", parent: 1, sourceStart: 0 } as const] : []),
          ],
          text: [
            ...(update ? [{ context: 3, kind: "text", text: "Read more", source } as const] : []),
            {
              context: 2,
              kind: "text",
              text: "Inline screenshot",
              source: { start: 20, end: 37 },
            },
            { context: 1, kind: "text", text: `Publication ${update}`, source },
          ],
          values: [
            { context: 2, kind: "imageKey", text: imageKey, source },
            ...(update
              ? [
                  {
                    context: 3,
                    kind: "destination",
                    text: "https://example.test/",
                    source,
                  } as const,
                ]
              : []),
          ],
        },
      },
    ],
  };
}

function Fixture() {
  const [update, setUpdate] = useState(0);
  const window = useMemo(() => reply(update), [update]);
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  return (
    <>
      <button onClick={() => setUpdate(update + 1)}>Next publication</button>
      <div style={{ display: "grid", height: "300px" }}>
        <TranscriptViewport
          active
          client={client}
          sessionId="session"
          window={window}
          target={target}
          position={undefined}
          appliedWindow={applied}
          streamingEpoch="watch"
          validateViewport={() => true}
          onApplied={setApplied}
          onIncomplete={() => {}}
          onPositionChange={() => {}}
          onSeek={() => {}}
        />
      </div>
    </>
  );
}

render(<Fixture />, document.body);
