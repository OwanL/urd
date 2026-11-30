import { render } from "preact";
import { useState } from "preact/hooks";
import { StoredUserImage } from "../../chat/user-images/StoredUserImage.tsx";
import { RichMessageBody } from "../../chat/transcript/RichMessageBody.tsx";
import { TranscriptResourceBudget } from "../../chat/TranscriptResourceBudget.ts";
import type { TranscriptDisplay } from "../../chat/transcript/TranscriptDisplay.ts";
import {
  MarkdownClient,
  type MarkdownClientRequest,
} from "../../markdown-rendering/MarkdownClient.ts";
import {
  createMarkdownPiece,
  SyntheticMarkdownPageSource,
} from "../markdown-rendering/MarkdownRenderFixture.ts";

const longReply = location.hash === "#long-reply";
const lineCount = 320;
const entry = {
  executionId: "execution",
  entryId: "prompt",
  kind: "user",
  historyRevision: 1,
} as const;
const from = {
  message: { executionId: "execution", messageId: "prompt", role: "user", historyRevision: 1 },
  segmentIndex: 0,
  utf8Offset: 0,
} as const;
const text = {
  from,
  availableThrough: { ...from, utf8Offset: longReply ? lineCount : 19 },
  isClosed: true,
  finalOutputCommitted: true,
};
let opens = 0;
let disposals = 0;
class FixtureClient extends MarkdownClient {
  constructor() {
    super(new URL(window.location.href));
  }

  override request(): MarkdownClientRequest {
    return {
      imageLoader: null,
      open: async () => {
        const generation = `generation-${++opens}`;
        document.body.dataset.opens = String(opens);
        const source = longReply
          ? new SyntheticMarkdownPageSource(
              Array.from({ length: lineCount }, (_, id) =>
                createMarkdownPiece(id, id + 2, `Line ${id}`),
              ),
              [
                { kind: "document", children: [1, 1], pieces: [0, lineCount] },
                { kind: "code", parent: 0, children: [2, lineCount], pieces: [0, lineCount] },
                ...Array.from({ length: lineCount }, (_, id) => ({
                  kind: "codeLine" as const,
                  parent: 1,
                  position: id,
                  nextSibling: id + 1 < lineCount ? id + 3 : -1,
                  pieces: [id, 1] as const,
                })),
              ],
              { generation, piecePageSize: 80 },
            )
          : new SyntheticMarkdownPageSource(
              [createMarkdownPiece(0, 0, "Example user prompt")],
              [{ kind: "document", pieces: [0, 1] }],
              { generation },
            );
        const dispose = source.dispose.bind(source);
        const readPieces = source.readPieces.bind(source);
        return Object.assign(source, {
          readPieces: async (...args: Parameters<typeof readPieces>) => {
            if (longReply)
              document.body.dataset.forwardReads = String(source.pieceRequests.length + 1);
            return readPieces(...args);
          },
          source: text,
          locateSource: async () => ({ generation, index: longReply ? lineCount - 1 : 0 }),
          sourceCursor: async () => from,
          dispose: async () => {
            dispose();
            document.body.dataset.disposals = String(++disposals);
          },
        });
      },
    };
  }
}

const display: TranscriptDisplay = {
  MessageBody: RichMessageBody,
  formattedBodies: new TranscriptResourceBudget({
    retained: 24,
    concurrent: 4,
    estimatedBytes: 4 * 1024 * 1024,
  }),
  retainedPieces: 100,
  retainedTabs: 0,
  release: () => {},
  client: new FixtureClient(),
};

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
          <RichMessageBody
            display={display}
            root={root}
            streamId="stream"
            sessionId="session"
            entry={entry}
            text={text}
            paused={paused}
          />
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
