import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../../src/sessions/transcript/TranscriptProtocol.ts";

const prompt = "Please read file.txt";
const promptSource = { start: 0, end: prompt.length };

export const promptRow: TranscriptRow = {
  entryOrder: 0,
  entry: {
    entry: { executionId: "execution", entryId: "seed", kind: "user", historyRevision: 1 },
    createdAt: null,
    text: null,
    tool: null,
  },
  child: null,
  fold: null,
  managedImages: [],
  toolLabel: null,
};

export const promptBlock: TranscriptBlock = {
  id: "seed",
  contentStamp: "1",
  entryOrder: 0,
  kind: "markdown",
  markdown: {
    id: "seed",
    representationVersion: 1,
    identity: { entryId: "seed", messageId: "seed", entryOrder: 0 },
    order: 0,
    kind: "markdown",
    source: promptSource,
    contentStamp: "1",
    geometry: { textUtf8Bytes: prompt.length, lineBreaks: 0 },
    contexts: [{ kind: "paragraph", sourceStart: 0 }],
    text: [{ context: 1, kind: "text", text: prompt, source: promptSource }],
    values: [],
  },
};

export function transcriptWindow(
  rows: TranscriptRow[],
  blocks: TranscriptBlock[],
  positionVersion: number,
): TranscriptWindow {
  return {
    state: {
      sessionId: "session",
      historyRevision: 1,
      positionVersion,
      entryCount: rows.length,
      totalWeight: rows.length,
    },
    formatterVersion: 2,
    rows,
    blocks,
    hasBefore: false,
    hasAfter: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
  };
}

export function textRowAndBlock(
  index: number,
  text: string,
  rowRevision: number,
): { row: TranscriptRow; block: TranscriptBlock } {
  const id = `row-${index}`;
  const source = { start: 0, end: text.length };
  return {
    row: {
      entryOrder: index,
      entry: {
        entry: { executionId: "run", entryId: id, kind: "text", historyRevision: rowRevision },
        text: null,
        tool: null,
        createdAt: null,
      },
      toolLabel: null,
      child: null,
      fold: null,
      managedImages: [],
    },
    block: {
      id,
      entryOrder: index,
      contentStamp: id,
      kind: "text",
      markdown: {
        id,
        representationVersion: 1,
        identity: { entryId: id, messageId: id, entryOrder: index },
        order: 0,
        kind: "markdown",
        source,
        contentStamp: id,
        geometry: { textUtf8Bytes: text.length, lineBreaks: 0 },
        contexts: [{ kind: "paragraph", sourceStart: 0 }],
        text: [{ context: 1, kind: "text", text, source }],
        values: [],
      },
    },
  };
}

export function textWindow(
  count: number,
  rows: TranscriptRow[],
  blocks: TranscriptBlock[],
): TranscriptWindow {
  return {
    state: {
      sessionId: "fixture",
      historyRevision: count,
      positionVersion: count,
      entryCount: count,
      totalWeight: count * 256,
    },
    formatterVersion: 1,
    rows,
    blocks,
    hasBefore: false,
    hasAfter: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
  };
}
