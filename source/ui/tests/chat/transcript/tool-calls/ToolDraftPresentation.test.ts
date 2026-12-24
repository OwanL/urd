import assert from "node:assert/strict";
import test from "node:test";
import type { ToolDraft } from "../../../../src/sessions/SessionEvents.ts";
import { presentToolDraft } from "../../../../src/chat/transcript/tool-calls/ToolDraftPresentation.ts";
import { toolCallIcons, toolCallKind } from "../../../../src/chat/ToolCallIcons.ts";

function draft(name: string, head: string, tail = ""): ToolDraft {
  return {
    session: "s",
    boot: "b",
    version: 1,
    executionId: "e",
    requestId: "r",
    callId: "c",
    entryId: "i",
    name,
    order: 0,
    state: "drafting",
    argumentBytes: head.length + tail.length,
    head,
    tail,
  };
}

void test("built-in tool kinds have distinct glyphs and aliases share their glyph", () => {
  const kinds = [
    ["terminal", "bash", "shell"],
    ["file-read", "read", "Read", "read_file"],
    ["file-write", "write", "Write", "write_file"],
    ["edit", "edit", "Edit", "replace"],
    ["browser", "browser"],
    ["web-article", "web_read"],
    ["search", "web_search"],
    ["list", "list_pending_calls"],
    ["cancel", "cancel_pending_calls"],
    ["agent-list", "list_agents"],
    ["subagents", "subagent", "subagent_silent"],
    ["question", "ask_user"],
    ["ask", "ask_agent"],
    ["return", "answer_agent"],
  ] as const;
  for (const [glyph, ...names] of kinds)
    for (const name of names) {
      assert.equal(toolCallIcons[toolCallKind(name, "generic")].name, glyph, name);
      assert.equal(toolCallIcons[presentToolDraft(draft(name, "")).icon].name, glyph, name);
    }
  assert.equal(toolCallIcons[toolCallKind("read", "skill")].name, "book-open");
  assert.equal(toolCallIcons[toolCallKind("mcp_inventory_lookup")].name, "tool");
});

void test("browser drafts keep their glyph but never repeat typed text or private URL segments", () => {
  for (const [argumentText, title, detail] of [
    ['{"action":"navig', "", null],
    ['{"action":"not_an_action"}', "", null],
    ['{"action":"saved_sites"}', "saved sites", null],
    [
      '{"action":"navigate","url":"https://user:secret@example.com:8443/path?token=secret#fragment"',
      "navigate to example.com:8443",
      null,
    ],
    ['{"action":"type","text":"private input', "type", null],
    ['{"action":"fill_form","form":[{"value":"private input"}]}', "fill form", null],
  ] as const) {
    assert.deepEqual(presentToolDraft(draft("browser", argumentText)), {
      icon: "browser",
      title,
      detail,
      preview: null,
    });
  }
});

void test("browser navigation labels only a completed safe host", () => {
  for (const [url, title] of [
    ["https://example.com/path?secret#fragment", "navigate to example.com"],
    ["https://user:secret@example.com:8443/path", "navigate to example.com:8443"],
    ["javascript:alert(1)", "navigate"],
    ["https://example.com/path", "navigate to example.com"],
  ] as const) {
    const result = presentToolDraft(draft("browser", JSON.stringify({ action: "navigate", url })));
    assert.equal(result.title, title);
    assert.equal(result.detail, null);
    assert.doesNotMatch(result.title, /secret|path|fragment|alert/);
  }
  assert.equal(
    presentToolDraft(draft("browser", '{"action":"navigate","url":"https://exa')).title,
    "navigate",
  );
});

void test("a complete skill path gives a read draft the skill glyph", () => {
  const result = presentToolDraft(draft("read", '{"path":"skills/diagnose/SKILL.md"}'));
  assert.equal(result.icon, "skill");
  assert.equal(result.title, "diagnose");
  assert.equal(presentToolDraft(draft("read", '{"path":"skills/diagnose/SKILL.md')).icon, "read");
});

void test("extracts a partial write without completing an escape", () => {
  const result = presentToolDraft(
    draft("write", String.raw`{"path":"C:\\src\\file.ts","content":"first\nsecond\u00`),
  );
  assert.equal(result.icon, "write");
  assert.equal(result.title, "file.ts");
  assert.deepEqual(result.preview, { style: "code", text: "first\nsecond" });
});

void test("reuses presentation for an unchanged event, not a replacement of the same version", () => {
  const event = draft("write", '{"content":"first');
  const presentation = presentToolDraft(event);
  assert.equal(presentToolDraft(event), presentation);
  assert.deepEqual(presentToolDraft({ ...event, head: '{"content":"second' }).preview, {
    style: "code",
    text: "second",
  });
});

void test("formats edit text and counts lines", () => {
  const result = presentToolDraft(
    draft(
      "edit",
      JSON.stringify({
        path: "src/a.ts",
        edits: [
          { oldText: "one\ntwo", newText: "three" },
          { oldText: "x", newText: "y\nz" },
        ],
      }),
    ),
  );
  assert.equal(result.title, "a.ts");
  assert.equal(result.detail, "−3 +3");
  assert.deepEqual(result.preview, {
    style: "edit",
    parts: [
      { kind: "removed", text: "− one\n− two" },
      { kind: "added", text: "+ three" },
      { kind: "removed", text: "− x" },
      { kind: "added", text: "+ y\n+ z" },
    ],
  });
});

void test("exposes a provisional Bash excerpt alongside the streaming preview", () => {
  for (const [name, field, text] of [
    ["bash", "command", "echo hello"],
    ["shell", "command", "pwd"],
    ["subagent", "task", "Investigate this"],
    ["ask_user", "question", "Which one?"],
  ] as const) {
    for (let length = 1; length <= text.length; length++) {
      const result = presentToolDraft(draft(name, `{"${field}":"${text.slice(0, length)}`));
      assert.equal(result.detail, null, `${name} at ${length}`);
      if (name === "bash" || name === "shell")
        assert.equal(result.title, `${text.slice(0, length).trim()}…`, `${name} at ${length}`);
      assert.deepEqual(result.preview, {
        style: name === "bash" || name === "shell" ? "code" : "prose",
        text: text.slice(0, length),
      });
    }
  }
});

void test("drafted terminal commands keep their previews without extending the title", () => {
  const command = "x".repeat(57);
  const complete = presentToolDraft({
    ...draft("bash", JSON.stringify({ command })),
    state: "drafted",
  });
  assert.equal(complete.title, `${"x".repeat(55)}…`);
  assert.deepEqual(complete.preview, { style: "code", text: command });

  const partialEvent = draft("shell", '{"command":"echo start', 'omitted tail"}');
  const partial = presentToolDraft({ ...partialEvent, state: "drafted" });
  assert.equal(partial.title, "echo start…");
  assert.deepEqual(partial.preview, { style: "code", text: "echo start\n…\nomitted tail" });

  const emojiEvent = draft("bash", `{"command":"${"x".repeat(54)}😀z"}`);
  assert.equal(presentToolDraft({ ...emojiEvent, state: "drafted" }).title, `${"x".repeat(54)}…`);
  assert.equal(
    presentToolDraft(draft("bash", '{"command":"echo start', 'omitted tail"}')).title,
    "echo start…",
  );
});

void test("extracts command and prose from incomplete arguments", () => {
  assert.deepEqual(presentToolDraft(draft("bash", '{"command":"echo hello')).preview, {
    style: "code",
    text: "echo hello",
  });
  assert.equal(presentToolDraft(draft("shell", '{"command":"pwd"}')).icon, "terminal");
  assert.deepEqual(presentToolDraft(draft("subagent", '{"task":"Investigate')).preview, {
    style: "prose",
    text: "Investigate",
  });
  assert.deepEqual(presentToolDraft(draft("ask_user", '{"question":"Which one?')).preview, {
    style: "prose",
    text: "Which one?",
  });
});

void test("attributes an edit tail before a newText marker to oldText", () => {
  for (const [key, kind, marker, detail] of [
    ["oldText", "removed", "−", "−4 +1"],
    ["newText", "added", "+", "−2 +3"],
  ]) {
    const result = presentToolDraft(
      draft(
        "edit",
        String.raw`{"path":"src/a.ts","${key}":"first\npart`,
        String.raw`last\nline"},{"newText":"replacement"}]}`,
      ),
    );
    assert.deepEqual(result.preview, {
      style: "edit",
      parts: [
        { kind, text: `${marker} first\n${marker} part` },
        { kind: "neutral", text: "…" },
        { kind: "removed", text: "− last\n− line" },
        { kind: "added", text: "+ replacement" },
      ],
    });
    assert.equal(result.detail, detail);
  }
});

void test("uses the current field for a marker-less edit tail", () => {
  const event = draft("edit", String.raw`{"path":"a","newText":"first`, String.raw`last\nline`);
  const result = presentToolDraft({ ...event, field: "newText" });
  assert.equal(result.detail, "−0 +3");
  assert.deepEqual(result.preview, {
    style: "edit",
    parts: [
      { kind: "added", text: "+ first" },
      { kind: "neutral", text: "…" },
      { kind: "added", text: "+ last\n+ line" },
    ],
  });
});

void test("decodes complete escapes in generic fragments without completing split escapes", () => {
  const result = presentToolDraft(
    draft("other", String.raw`{"value":"hello\nworld\u00`, String.raw`tail\tend`),
  );
  assert.deepEqual(result.preview, { style: "code", text: '{"value":"hello\nworld\n…\ntail\tend' });
});

void test("bounds generic fragments and does not parse a disconnected tail", () => {
  const result = presentToolDraft(
    draft("other", "x".repeat(5000), '{"path":"wrong"}' + "z".repeat(4000)),
  );
  assert.equal(result.title, "other");
  assert.equal(result.preview?.style === "code" && result.preview.text.length, 4096 + 3 + 3072);
  assert.equal(presentToolDraft(draft("read", '{"path":"src/', 'wrong.ts"}')).title, "src");
});

void test("presents file alias drafts with the same icons and previews", () => {
  for (const name of ["Read", "read_file"]) {
    const result = presentToolDraft(draft(name, '{"file_path":"src/app.ts"}'));
    assert.equal(result.icon, "read");
    assert.equal(result.title, "app.ts");
  }
  for (const name of ["Write", "write_file"]) {
    const result = presentToolDraft(draft(name, '{"file_path":"src/app.ts","content":"hello'));
    assert.equal(result.icon, "write");
    assert.deepEqual(result.preview, { style: "code", text: "hello" });
  }
  for (const name of ["Edit", "replace"]) {
    const result = presentToolDraft(
      draft(name, '{"file_path":"src/app.ts","old_string":"old","new_string":"new'),
    );
    assert.equal(result.icon, "edit");
    assert.equal(result.detail, "−1 +1");
    assert.deepEqual(result.preview, {
      style: "edit",
      parts: [
        { kind: "removed", text: "− old" },
        { kind: "added", text: "+ new" },
      ],
    });
    const tail = presentToolDraft({
      ...draft(name, '{"file_path":"a","new_string":"start', "end"),
      field: "new_string",
    });
    assert.deepEqual(tail.preview, {
      style: "edit",
      parts: [
        { kind: "added", text: "+ start" },
        { kind: "neutral", text: "…" },
        { kind: "added", text: "+ end" },
      ],
    });
  }
});
