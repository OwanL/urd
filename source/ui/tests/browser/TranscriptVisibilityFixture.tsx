import { render } from "preact";
import { useState } from "preact/hooks";
import { RichMessageBody } from "../../chat/transcript/RichMessageBody.tsx";
import type { TranscriptDisplay } from "../../chat/transcript/TranscriptDisplay.ts";
import {
  MarkdownClient,
  type MarkdownClientRequest,
} from "../../markdown-rendering/MarkdownClient.ts";
import {
  createMarkdownPiece,
  SyntheticMarkdownPageSource,
} from "../markdown-rendering/MarkdownRenderFixture.ts";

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
  availableThrough: { ...from, utf8Offset: 19 },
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
        const source = new SyntheticMarkdownPageSource(
          [createMarkdownPiece(0, 0, "Example user prompt")],
          [{ kind: "document", pieces: [0, 1] }],
          { generation },
        );
        const dispose = source.dispose.bind(source);
        return Object.assign(source, {
          source: text,
          locateSource: async () => ({ generation, index: 0 }),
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
  retainedPieces: 100,
  retainedTabs: 0,
  release: () => {},
  client: new FixtureClient(),
};

function Fixture() {
  const [root, setRoot] = useState<HTMLDivElement | null>(null);
  return (
    <div
      ref={setRoot}
      data-scrollport
      style={{ height: "300px", overflow: "auto", overflowAnchor: "none" }}
    >
      <div style={{ height: "500px" }} />
      <div data-prompt>
        <RichMessageBody
          display={display}
          root={root}
          streamId="stream"
          sessionId="session"
          entry={entry}
          text={text}
          paused={false}
        />
      </div>
      <div style={{ height: "500px" }} />
    </div>
  );
}

render(<Fixture />, document.body);
