import assert from "node:assert/strict";
import { test } from "node:test";
import {
  followsTable,
  streamingMarkdown,
} from "../../../../src/chat/transcript/markdown/StreamingMarkdown.ts";
import type { TranscriptMarkdown } from "../../../../src/sessions/transcript/TranscriptProtocol.ts";

function paragraph(...pieces: string[]): TranscriptMarkdown {
  let end = 0;
  const text = pieces.map((text) => {
    const start = end;
    end += Buffer.byteLength(text);
    return { text, kind: "text" as const, context: 1, source: { start, end } };
  });
  return {
    id: "id",
    representationVersion: 1,
    identity: { entryId: "entry", messageId: "message", entryOrder: 0 },
    order: 1,
    kind: "markdown",
    source: { start: 0, end },
    contentStamp: "",
    geometry: { textUtf8Bytes: end, lineBreaks: 0 },
    contexts: [{ kind: "paragraph", sourceStart: 0 }],
    text,
    values: [],
  };
}

void test("only the label appears across streaming pieces with exact UTF-8 selection ranges", () => {
  const label = "🦆 guide";
  const raw = `[${label}](https://example.org/docs`;
  for (let n = 1; n <= raw.length; n++) {
    const tail = raw.slice(1, n);
    const block = paragraph("See ", "[", tail.slice(0, 4), tail.slice(4));
    const shown = streamingMarkdown(block, false)!;
    assert.equal(shown.text.map((p) => p.text).join(""), `See ${label.slice(0, n - 1)}`);
    assert.equal(block.text.map((p) => p.text).join(""), `See ${raw.slice(0, n)}`);
  }
  const piece = streamingMarkdown(paragraph(`See ${raw}`), false)!.text;
  assert.deepEqual(
    piece.map((p) => p.source),
    [
      { start: 0, end: 4 },
      { start: 5, end: 15 },
    ],
  );
});

void test("links in parentheses and emphasized links keep their surrounding punctuation", () => {
  for (const prefix of ["See (", "**", "For more: “"]) {
    const block = paragraph(`${prefix}[docs](https://example.org`);
    const shown = streamingMarkdown(block, false)!;
    assert.equal(shown.text.map((p) => p.text).join(""), `${prefix}docs`);
  }
});

function twoLines(first: string, second: string): TranscriptMarkdown {
  const block = paragraph(first, "\n", second);
  const newline = { ...block.text[1]!, kind: "softBreak" as const };
  return { ...block, text: [block.text[0]!, newline, block.text[2]!] };
}

void test("links after a line break retain earlier text and the break", () => {
  const block = twoLines("First", "[docs](https://example.org");
  const projected = streamingMarkdown(block, false)!;
  assert.deepEqual(
    projected.text.map((piece) => piece.text),
    ["First", "\n", "docs"],
  );
});

void test("inline formatting in the label keeps its context and does not expose the URL", () => {
  const block = paragraph("Use ", "[", "bold", "](https://example.org/a");
  const formatted = {
    ...block,
    contexts: [
      ...block.contexts,
      { kind: "strong" as const, parent: 1, textStart: 2, sourceStart: 5 },
    ],
    text: [
      ...block.text.slice(0, 2),
      { ...block.text[2]!, context: 2, source: { start: 7, end: 11 } },
      { ...block.text[3]!, source: { start: 13, end: 36 } },
    ],
  };
  const shown = streamingMarkdown(formatted, false)!;
  assert.equal(shown.text.map((p) => p.text).join(""), "Use bold");
  assert.equal(shown.text.at(-1)!.context, 2);

  const combined = paragraph("Use [the ", "bold", "](https://example.org/a");
  const split = streamingMarkdown(
    {
      ...combined,
      contexts: [
        combined.contexts[0]!,
        { kind: "strong", parent: 1, textStart: 1, sourceStart: 9 },
      ],
      text: combined.text.map((piece, i) => (i === 1 ? { ...piece, context: 2 } : piece)),
    },
    false,
  )!;
  assert.equal(split.text[split.contexts[1]!.textStart!]!.text, "bold");
});

void test("a parenthesized path or optional title doesn't expose the growing destination", () => {
  const destination = 'https://example.org/wiki/Urd_(software)/guide "User guide"';
  for (let length = 0; length <= destination.length; length++) {
    const block = paragraph("See [docs](", destination.slice(0, length));
    assert.equal(
      streamingMarkdown(block, false)!
        .text.map((p) => p.text)
        .join(""),
      "See docs",
    );
  }
});

void test("a destination parsed as an autolink isn't actionable while the title is arriving", () => {
  const block = paragraph("[", "docs](", "https://example.org", ' "title');
  const auto = {
    ...block,
    contexts: [
      block.contexts[0]!,
      { kind: "link" as const, sourceStart: 7, textStart: 2, parent: 1 },
    ],
    text: block.text.map((p, i) =>
      i === 2 ? { ...p, context: 2, mapping: "containing" as const } : p,
    ),
  };
  const shown = streamingMarkdown(auto, false)!;
  assert.equal(shown.text.map((p) => p.text).join(""), "docs");
  assert.deepEqual(shown.contexts, block.contexts);
});

void test("literal syntax and parsed inline contexts remain the parser's responsibility", () => {
  for (const raw of [
    "array[i",
    "![alt](url",
    "[label][ref",
    "[ref]: url",
    "[not] text",
    "[broken](two words",
    "[x](javascript:alert(1))",
    "\\[literal",
    "[x](url)",
  ]) {
    const block = paragraph(raw);
    assert.equal(streamingMarkdown(block, false), block);
  }
  for (const kind of ["code", "inlineCode", "link", "image"] as const) {
    const block = { ...paragraph("[x](url"), contexts: [{ kind, sourceStart: 0 }] };
    assert.equal(streamingMarkdown(block, false), block);
  }
});

void test("a streaming separator doesn't add a temporary line below a plain table header", () => {
  const separator = "| :--- | ---: | :---:";
  for (let length = 1; length <= separator.length; length++) {
    const block = twoLines("| Café | Count | Price |", separator.slice(0, length));
    const shown = streamingMarkdown(block, false)!;
    assert.deepEqual(shown.text, [block.text[0]]);
    assert.equal(shown.contexts, block.contexts);
    assert.equal(block.text.length, 3);
  }
});

void test("literal pipe lines stay visible without a matching header and separator", () => {
  for (const header of ["a | b", "| a |", "| a |   |", "| a \\| b |", "| a | b"]) {
    const block = twoLines(header, "| ---");
    assert.equal(streamingMarkdown(block, false), block);
  }
  for (const next of ["||", "| -2", "| text", "| --- | word", "| -- | -- | -", "| -- :"]) {
    const block = twoLines("| a | b |", next);
    assert.equal(streamingMarkdown(block, false), block);
  }
});

void test("only a standalone pipe immediately following a table is deferred", () => {
  const pipe = paragraph("|");
  assert.equal(streamingMarkdown(pipe, true), null);
  assert.equal(streamingMarkdown(pipe, false), pipe);
  for (const raw of ["||", "| text", "text |", "text"]) {
    const block = paragraph(raw);
    assert.equal(streamingMarkdown(block, true), block);
  }
});

void test("the table must end one newline earlier in the same entry", () => {
  const table = { ...paragraph("abcd"), contexts: [{ kind: "table" as const, sourceStart: 0 }] };
  const previous = {
    id: "a",
    kind: "markdown" as const,
    entryOrder: 1,
    contentStamp: "",
    markdown: table,
  };
  const pipe = {
    ...previous,
    id: "b",
    markdown: { ...paragraph("|"), source: { start: 5, end: 6 } },
  };
  assert.equal(followsTable(previous, pipe), true);
  assert.equal(followsTable({ ...previous, entryOrder: 0 }, pipe), false);
  assert.equal(followsTable({ ...previous, markdown: paragraph("abcd") }, pipe), false);
  assert.equal(
    followsTable(previous, {
      ...pipe,
      markdown: { ...pipe.markdown, source: { start: 6, end: 7 } },
    }),
    false,
  );
});

void test("a streaming bold phrase keeps its weight and byte ranges through the first closing star", () => {
  const block = paragraph("🦆 Keep ", "**", "your files safe");
  const closing = {
    ...block,
    source: { start: 0, end: 28 },
    contexts: [
      ...block.contexts,
      { kind: "emphasis" as const, parent: 1, sourceStart: 11, textStart: 2 },
    ],
    text: [
      block.text[0]!,
      { ...block.text[1]!, text: "*", source: { start: 10, end: 11 } },
      { ...block.text[2]!, context: 2 },
    ],
  };
  for (const phase of [block, closing]) {
    const shown = streamingMarkdown(phase, false)!;
    assert.deepEqual(shown.contexts, [
      ...block.contexts,
      { kind: "strong", parent: 1, sourceStart: 10, textStart: 1 },
    ]);
    assert.deepEqual(shown.text, [block.text[0], { ...block.text[2], context: 2 }]);
  }
});

void test("literal, escaped and ambiguous stars aren't mistaken for bold text", () => {
  for (const block of [
    paragraph("Use *"),
    paragraph("Use **"),
    paragraph("2 ", "**", " 3"),
    paragraph("src/", "**", "/index.ts"),
    paragraph("Use ", "**", "*.txt"),
    paragraph("Use ", "*", "word"),
    paragraph("Use \\", "**", "word"),
  ])
    assert.equal(streamingMarkdown(block, false), block);
});

// A final line without an actual line break gets a generated, zero-byte LF.
function fencedCode(lastLine: string, terminated = false): TranscriptMarkdown {
  const block = paragraph("```sh\n", "npm run dev", "\n", lastLine, terminated ? "\n" : "");
  const marker = block.text[3]!;
  return {
    ...block,
    contexts: [
      { kind: "code", sourceStart: 0 },
      { kind: "codeLine", parent: 1, sourceStart: 6 },
      { kind: "codeLine", parent: 1, sourceStart: marker.source.start, textStart: 2, position: 1 },
    ],
    values: [{ context: 1, kind: "fenceInfo", text: "", source: { start: 0, end: 0 } }],
    text: [
      { ...block.text[1]!, context: 2, kind: "code" },
      { ...block.text[2]!, context: 2, kind: "code" },
      { ...marker, context: 3, kind: "code" },
      {
        ...block.text[4]!,
        context: 3,
        kind: "code",
        text: "\n",
        mapping: terminated ? "exact" : "container",
      },
    ],
  };
}

void test("a split closing fence doesn't add a temporary code line", () => {
  for (const ticks of ["`", "``"]) {
    const block = fencedCode(ticks);
    const shown = streamingMarkdown(block, false)!;
    assert.deepEqual(shown.contexts, block.contexts.slice(0, 2));
    assert.deepEqual(shown.text, block.text.slice(0, 2));
    assert.equal(block.text.length, 4);
  }
});

void test("literal code and backticks followed by a real newline stay visible", () => {
  for (const block of [
    fencedCode("`", true),
    fencedCode("``", true),
    fencedCode("`template"),
    fencedCode("const name = `"),
    { ...fencedCode("`"), values: [] },
  ])
    assert.equal(streamingMarkdown(block, false), block);
});

void test("unfinished inline code keeps exact UTF-8 offsets across streamed fragments", () => {
  // The formatter can emit a trailing underscore separately from the identifier.
  for (const marker of ["`", "``"]) {
    const block = paragraph(`🦆 Set ${marker}URD`, "_");
    const shown = streamingMarkdown(block, false)!;
    const start = 9 + marker.length;
    assert.deepEqual(shown.contexts.at(-1), {
      kind: "inlineCode",
      parent: 1,
      sourceStart: 9,
      textStart: 1,
    });
    assert.deepEqual(
      shown.text.map((piece) => [piece.context, piece.text, piece.source]),
      [
        [1, "🦆 Set ", { start: 0, end: 9 }],
        [2, "URD", { start, end: start + 3 }],
        [2, "_", { start: start + 3, end: start + 4 }],
      ],
    );
    assert.equal(block.text[0]!.text, `🦆 Set ${marker}URD`);
  }
});

void test("ambiguous ticks, escapes, links and code fences are not projected as inline code", () => {
  for (const raw of ["Use `", "Use ``", "Use \\`literal", "```bash", "`complete`", "`a\nb"]) {
    const block = paragraph(raw);
    assert.equal(streamingMarkdown(block, false), block);
  }
  const literal = paragraph("`literal");
  const escaped = { ...literal, text: [{ ...literal.text[0]!, mapping: "containing" as const }] };
  assert.equal(streamingMarkdown(escaped, false), escaped);
  const linked = streamingMarkdown(paragraph("See [label `code"), false)!;
  assert.ok(linked.contexts.every((context) => context.kind !== "inlineCode"));
  for (const kind of ["code", "codeLine", "inlineCode", "link"] as const) {
    const block = { ...paragraph("`npm install"), contexts: [{ kind, sourceStart: 0 }] };
    assert.equal(streamingMarkdown(block, false), block);
  }
});
