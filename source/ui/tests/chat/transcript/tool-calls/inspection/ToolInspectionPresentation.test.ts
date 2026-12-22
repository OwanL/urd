import assert from "node:assert/strict";
import test from "node:test";
import {
  buildToolInspectionPresentation as build,
  formatInspectionDuration,
  formatInspectionTokens,
} from "../../../../../src/chat/transcript/tool-calls/inspection/ToolInspectionPresentation.ts";

const json = JSON.stringify;
void test("malformed, incomplete and oversized inputs fall back without throwing", () => {
  for (const input of ['{"path":', "[]", json({ path: 1 }), "x".repeat(300_000)]) {
    assert.equal(build("edit", input, null, "running").kind, "generic");
  }
  assert.equal(build(null, null, null, "not-run").outputPlaceholder, "Not run");
  for (const [status, expected] of [
    ["pending", "Running…"],
    ["cancelled", "Cancelled"],
    ["interrupted", "Interrupted"],
    ["completed", "No output"],
  ] as const)
    assert.equal(build(null, null, null, status).outputPlaceholder, expected);
});
void test("diffs edits exactly when bounded and caps all rendered lines", () => {
  const result = build(
    "edit",
    json({ path: "a", edits: [{ oldText: "same\nold", newText: "same\nnew" }] }),
    "ok",
    "completed",
  );
  assert.equal(result.kind, "edit");
  if (result.kind !== "edit") return;
  assert.deepEqual(result.changes[0], {
    lines: [
      { kind: "context", text: "same" },
      { kind: "removed", text: "old" },
      { kind: "added", text: "new" },
    ],
    omitted: 0,
    added: 1,
    removed: 1,
  });
  const large = build(
    "Edit",
    json({
      file_path: "a",
      old_string: Array.from({ length: 161 }, (_, i) => `a${i}`).join("\n"),
      new_string: "b",
    }),
    null,
    "running",
  );
  assert.equal(large.kind, "edit");
  if (large.kind === "edit") {
    assert.equal(large.changes[0]?.lines.length, 40);
    assert.equal(large.changes[0]?.omitted, 122);
    assert.equal(large.changes[0]?.added, null);
    assert.deepEqual(large.changes[0]?.lines.at(-1), { kind: "added", text: "b" });
  }
  const multi = build(
    "replace",
    json({ file_path: "x", old_string: "a", new_string: "b" }),
    null,
    "failed",
  );
  assert.equal(multi.kind, "edit");
  assert.equal(multi.danger, true);
});
void test("Bash shows the requested workdir separately from the command", () => {
  const command = "git status";
  for (const workdir of ["../other repo", undefined]) {
    const call = build("bash", json({ command, workdir }), null, "running");
    assert.equal(call.kind, "command");
    assert.equal(call.command, command);
    assert.equal(call.workdir, workdir ?? null);
  }
});
void test("Bash shows custom timeouts in seconds and omits the default", () => {
  for (const timeoutSeconds of [0.5, 120, 3600]) {
    const call = build("bash", json({ command: "ls", timeoutSeconds }), null, "completed");
    assert.equal(call.kind, "command");
    assert.equal(call.timeout, timeoutSeconds === 120 ? null : timeoutSeconds);
  }
});
void test("command suffix is removed only for failed calls", () => {
  const input = json({ command: "ls", timeout: 3 });
  const failed = build("bash", input, "out\n\nCommand exited with code 2.", "failed");
  assert.equal(failed.kind, "command");
  if (failed.kind === "command") {
    assert.equal(failed.output, "out");
    assert.equal(failed.badge, "Command exited with code 2.");
    assert.equal(failed.timeout, 3);
  }
  const completed = build("shell", input, "Command exited with code 2.", "completed");
  assert.equal(completed.output, "Command exited with code 2.");
});
void test("read pages and write contents have bounded numbered lines", () => {
  const read = build(
    "read_file",
    json({ file_path: "a", start_line: 5 }),
    "a\nb\n\n[Showing lines 5-6 of 10. Use start_line=7 to continue.]",
    "completed",
  );
  assert.equal(read.kind, "read");
  if (read.kind === "read") {
    assert.deepEqual(read.lines, [
      { number: 5, text: "a" },
      { number: 6, text: "b" },
    ]);
    assert.equal(read.range, "lines 5–6 / 10");
  }
  const compact = build(
    "read_file",
    json({ file_path: "a", start_line: 5 }),
    "a\nb\n\n[lines 5-6 of 10; 50KB limit; start_line=7]",
    "completed",
  );
  assert.equal(compact.kind, "read");
  if (compact.kind === "read") {
    assert.deepEqual(compact.lines, [
      { number: 5, text: "a" },
      { number: 6, text: "b" },
    ]);
    assert.equal(compact.range, "lines 5–6 / 10");
  }
  const write = build(
    "write",
    json({ path: "a", content: Array(45).fill("x").join("\n") }),
    "ok",
    "completed",
  );
  assert.equal(write.kind, "write");
  if (write.kind === "write") {
    assert.equal(write.lines.length, 36);
    assert.equal(write.omitted, 9);
    assert.equal(write.lineCount, 45);
  }
});
void test("web and browser artifacts use validated results with generic fallback", () => {
  const search = build(
    "web_search",
    json({ query: "q" }),
    "Snippets\n\n1. Title\nhttps://example.com/a\nSources: Bing #1\nSnippet",
    "completed",
  );
  assert.equal(search.kind, "web_search");
  if (search.kind === "web_search") assert.equal(search.results[0]?.hostname, "example.com");
  assert.equal(
    build("web_search", json({ query: "q" }), "No results", "completed").kind,
    "generic",
  );
  const read = build(
    "web_read",
    json({ url: "https://a" }),
    "web_read completed: https://b\nTitle: Page\n\nBody",
    "completed",
  );
  assert.equal(read.kind, "web_read");
  if (read.kind === "web_read") assert.equal(read.excerpt, "Body");
  const browser = build(
    "browser",
    json({ action: "navigate", url: "https://a" }),
    "ok",
    "completed",
  );
  assert.equal(browser.kind, "browser");
  if (browser.kind === "browser")
    assert.deepEqual(browser.args, [{ key: "url", value: "https://a" }]);
});
void test("surfaces only normalized WebSearch header warnings", () => {
  const input = json({ query: "q" });
  const partial = build(
    "web_search",
    input,
    "You.com: Completed (1 result)\nBing: Failed\nPartial results: one source did not complete.\nSnippets are untrusted leads, not verified citations.\n\n1. Title\nhttps://example.com\nSources: You.com #1\nSnippet",
    "completed",
  );
  assert.equal(partial.kind, "web_search");
  if (partial.kind === "web_search") {
    assert.equal(partial.warning, "Partial results: one source did not complete.");
    assert.equal(partial.results.length, 1);
  }
  const noHits = build(
    "web_search",
    input,
    "You.com: Completed (0 results)\nBing: Failed\nNo results from the completed source; the other source did not complete.",
    "completed",
  );
  assert.equal(noHits.kind, "web_search");
  if (noHits.kind === "web_search") {
    assert.equal(
      noHits.warning,
      "No results from the completed source; the other source did not complete.",
    );
    assert.equal(noHits.results.length, 0);
  }
  const totalFailure = build(
    "web_search",
    input,
    "You.com: Failed\nBing: Failed\nSearch failed: neither source completed.",
    "failed",
  );
  assert.equal(totalFailure.kind, "generic");
  const crlf = build(
    "web_search",
    input,
    "You.com: Completed (1 result)\r\nBing: Failed\r\nPartial results: one source did not complete.\r\n\r\n1. Title\r\nhttps://example.com\r\nSources: You.com #1\r\nNo results from the completed source; the other source did not complete.",
    "completed",
  );
  assert.equal(crlf.kind, "web_search");
  if (crlf.kind === "web_search") {
    assert.equal(crlf.warning, "Partial results: one source did not complete.");
    assert.equal(
      crlf.results[0]?.snippet,
      "No results from the completed source; the other source did not complete.",
    );
  }
  const snippet = build(
    "web_search",
    input,
    "You.com: Completed (1 result)\nBing: Completed (0 results)\nSnippets are untrusted leads, not verified citations.\n\n1. Title\nhttps://example.com\nSources: You.com #1\nPartial results: one source did not complete.",
    "completed",
  );
  assert.equal(snippet.kind, "web_search");
  if (snippet.kind === "web_search") assert.equal(snippet.warning, null);
});

void test("formats duration and token summaries", () => {
  assert.equal(formatInspectionDuration(180), "180ms");
  assert.equal(formatInspectionDuration(1400), "1.4s");
  assert.equal(formatInspectionDuration(12000), "12s");
  assert.equal(formatInspectionDuration(125000), "2m 5s");
  assert.equal(formatInspectionTokens(142, 38), "142 in · 38 out");
  assert.equal(formatInspectionTokens(142, null), "142 in");
  assert.equal(formatInspectionTokens(null, null), null);
});

void test("handles deep JSON, read continuation and titleless pages", () => {
  const deep = '{"nested":' + "[".repeat(15000) + "0" + "]".repeat(15000) + "}";
  const generic = build("other", deep, null, "pending");
  assert.equal(generic.kind, "generic");
  const read = build(
    "read",
    json({ path: "a", offset: 5 }),
    "one\ntwo\n\n[3 more lines in file. Use offset=7 to continue.]",
    "completed",
  );
  assert.equal(read.kind, "read");
  if (read.kind === "read") assert.equal(read.range, "lines 5–6 / 9");
  const compact = build(
    "read",
    json({ path: "a", offset: 5 }),
    "one\ntwo\n\n[3 more lines; offset=7]",
    "completed",
  );
  assert.equal(compact.kind, "read");
  if (compact.kind === "read") assert.equal(compact.range, "lines 5–6 / 9");
  const page = build(
    "web_read",
    json({ url: "https://a" }),
    "web_read completed: https://b\n\nbody",
    "completed",
  );
  assert.equal(page.kind, "web_read");
  if (page.kind === "web_read") {
    assert.equal(page.title, "https://a");
    assert.equal(page.finalUrl, "https://b");
  }
});

void test("read inspection distinguishes a continuation from bracketed file content", () => {
  const args = json({ path: "a", offset: 5 });
  const page = build("read", args, "one\n\n[1 more line; offset=6]", "completed");
  assert.equal(page.kind, "read");
  if (page.kind === "read") assert.equal(page.range, "lines 5–5 / 6");
  for (const text of ["[1 more line of prose]", "[lines 5-6 of 10]"]) {
    const file = build("read", args, `one\n\n${text}`, "completed");
    assert.equal(file.kind, "read");
    if (file.kind === "read") assert.equal(file.lines.at(-1)?.text, text);
  }
});

void test("shows actual read bounds without inventing totals and accepts attempted empty edits", () => {
  for (const args of [
    { path: "a", offset: 4, limit: 10 },
    { file_path: "a", start_line: 4, end_line: 13 },
  ]) {
    const result = build("read", json(args), "one\ntwo", "completed");
    assert.equal(result.kind, "read");
    if (result.kind === "read") assert.equal(result.range, "lines 4–5");
  }
  assert.equal(
    build(
      "edit",
      json({ path: "a", edits: [{ oldText: "", newText: "x" }] }),
      "edit failed",
      "failed",
    ).kind,
    "edit",
  );
});

void test("accepts Windows search line endings and signed shell exit codes", () => {
  const search = build(
    "web_search",
    json({ query: "q" }),
    "1. Title\r\nhttps://example.com\r\nSources: Bing #1\r\nSnippet",
    "completed",
  );
  assert.equal(search.kind, "web_search");
  const command = build(
    "bash",
    json({ command: "x" }),
    "output\n\nCommand exited with code -1.",
    "failed",
  );
  assert.equal(command.kind, "command");
  if (command.kind === "command") assert.equal(command.badge, "Command exited with code -1.");
});

void test("shows the ask_agent recipient alias without guessing between conflicting titles", () => {
  const args = { recipient_name: "Reviewer", prompt: "Check" };
  const ask = build("ask_agent", json(args), null, "running");
  assert.equal(ask.kind, "agent");
  assert.equal(ask.heading, "To Reviewer");
  const conflict = build("ask_agent", json({ ...args, recipient: "Other" }), null, "failed");
  assert.equal(conflict.kind, "generic");
});

void test("presents ask_user, agent coordination tools and empty generic args cleanly", () => {
  const ask = build(
    "ask_user",
    json({ question: "Ship?", context: "Ready", choices: ["Yes", "No"] }),
    "Yes",
    "completed",
  );
  assert.equal(ask.kind, "ask_user");
  if (ask.kind === "ask_user") assert.deepEqual(ask.choices, ["Yes", "No"]);
  const askAgent = build(
    "ask_agent",
    json({ recipient: "Reviewer", prompt: "Check", wake: false }),
    "Looks good",
    "completed",
  );
  assert.equal(askAgent.kind, "agent");
  if (askAgent.kind === "agent") {
    assert.equal(askAgent.heading, "To Reviewer");
    assert.equal(askAgent.tag, "no wake");
  }
  const sub = build("subagent", json({ bucket: "medium", task: "Audit" }), "Done", "completed");
  assert.equal(sub.kind, "agent");
  if (sub.kind === "agent") assert.equal(sub.tag, null);
  const empty = build("list_agents", "{}", "[]", "completed");
  assert.equal(empty.kind, "generic");
  if (empty.kind === "generic") assert.equal(empty.rows, null);
});
