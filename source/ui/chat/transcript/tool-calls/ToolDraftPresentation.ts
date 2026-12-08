import type { ToolDraft } from "../../../sessions/SessionEvents.ts";
import { toolCallKind, type ToolCallKind } from "../../ToolCallIcons.ts";

interface EditPreviewPart {
  kind: "added" | "removed" | "neutral";
  text: string;
}

export type DraftPreview =
  | { style: "code" | "prose"; text: string }
  | { style: "edit"; parts: EditPreviewPart[] };

interface DraftPresentation {
  icon: ToolCallKind;
  title: string;
  detail: string | null;
  preview: DraftPreview | null;
}

// Draft arguments are incomplete and may have a gap between head and tail. Never
// parse them as executable arguments or join the fragments into synthetic JSON.
interface StringField {
  key: string;
  value: string;
  complete: boolean;
}

const simpleEscapes: Record<string, string> = {
  '"': '"',
  "\\": "\\",
  "/": "/",
  b: "\b",
  f: "\f",
  n: "\n",
  r: "\r",
  t: "\t",
};

// Field parsing stops at invalid escapes; display fragments keep them literal.
// Neither mode displays a truncated escape.
function readJsonText(source: string, index: number, strict: boolean, stopAtQuote: boolean) {
  let text = "";
  while (index < source.length) {
    const char = source.charAt(index++);
    if (stopAtQuote && char === '"') return { text, end: index, complete: true };
    if (char !== "\\") {
      if (strict && char < " ") break;
      text += char;
      continue;
    }
    if (index >= source.length) break;
    const escape = source.charAt(index++);
    const simple = simpleEscapes[escape];
    if (simple !== undefined) {
      text += simple;
      continue;
    }
    if (escape === "u") {
      const digits = source.slice(index, index + 4);
      if (digits.length < 4) break;
      if (/^[0-9a-fA-F]{4}$/.test(digits)) {
        text += String.fromCharCode(Number.parseInt(digits, 16));
        index += 4;
        continue;
      }
    }
    if (strict) break;
    text += `\\${escape}`;
  }
  return { text, end: index, complete: false };
}

function strings(source: string): StringField[] {
  const fields: StringField[] = [];
  let index = 0;
  function readString() {
    const result = readJsonText(source, index + 1, true, true);
    index = result.end;
    return result;
  }

  while (index < source.length) {
    if (source[index] !== '"') {
      index++;
      continue;
    }
    const key = readString();
    if (!key.complete) break;
    while (/\s/.test(source[index] ?? "") && index < source.length) index++;
    if (source[index] !== ":") continue;
    index++;
    while (/\s/.test(source[index] ?? "") && index < source.length) index++;
    if (source[index] !== '"') continue;
    const value = readString();
    fields.push({ key: key.text, value: value.text, complete: value.complete });
    if (!value.complete) break;
  }
  return fields;
}

function unescapeText(source: string, stopAtQuote = false) {
  return readJsonText(source, 0, false, stopAtQuote);
}

function editPreview(draft: ToolDraft, fields: StringField[], tail: string) {
  const batched = draft.name === "edit";
  const oldField = batched ? "oldText" : "old_string";
  const newField = batched ? "newText" : "new_string";
  const parts: EditPreviewPart[] = [];
  let added = 0;
  let removed = 0;
  let hasEdit = false;

  function appendEdits(fields: StringField[]) {
    for (const { key, value } of fields) {
      if (key !== oldField && key !== newField) continue;
      hasEdit = true;
      if (!value) continue;
      const lines = value.split("\n");
      if (key === oldField) {
        removed += lines.length;
        parts.push({ kind: "removed", text: lines.map((line) => `− ${line}`).join("\n") });
      } else {
        added += lines.length;
        parts.push({ kind: "added", text: lines.map((line) => `+ ${line}`).join("\n") });
      }
    }
  }

  appendEdits(fields);
  if (tail) {
    // A key inside a JSON string would have escaped closing quotes.
    const pattern = batched ? /"(oldText|newText)"\s*:\s*"/ : /"(old_string|new_string)"\s*:\s*"/;
    const marker = pattern.exec(tail);
    const start = marker?.index ?? -1;
    const prefix = start < 0 ? tail : tail.slice(0, start);
    const { text } = unescapeText(prefix, true);
    const prefixField = marker ? (marker[1] === newField ? oldField : newField) : draft.field;
    parts.push({ kind: "neutral", text: "…" });
    if (text && (prefixField === oldField || prefixField === newField))
      appendEdits([{ key: prefixField, value: text, complete: false }]);
    else if (text) parts.push({ kind: "neutral", text });
    if (start >= 0) appendEdits(strings(tail.slice(start)));
  }
  return { parts, detail: hasEdit ? `−${removed} +${added}` : null };
}

function oneLine(value: string, limit: number): string {
  const text = value.replace(/\s+/g, " ").trim();
  return text.length > limit ? `${text.slice(0, limit - 1)}…` : text;
}

function bashExcerpt(value: string, incomplete: boolean): string {
  const text = value.replace(/\s+/g, " ").trim();
  if (text.length <= 56 && !incomplete) return text;
  let excerpt = text.slice(0, 55);
  if (/^[\uD800-\uDBFF]$/.test(excerpt.at(-1) ?? "")) excerpt = excerpt.slice(0, -1);
  return `${excerpt.trimEnd()}…`;
}

function webHost(value: string | undefined): string | null {
  if (!value) return null;
  try {
    const url = new URL(value);
    return url.protocol === "http:" || url.protocol === "https:" ? oneLine(url.host, 120) : null;
  } catch {
    return null;
  }
}

const browserActions = new Set([
  "navigate",
  "snapshot",
  "click",
  "type",
  "fill_form",
  "hover",
  "press",
  "select",
  "back",
  "tabs",
  "screenshot",
  "click_at",
  "wait",
  "upload",
  "dialog",
  "evaluate",
  "fill_saved_login",
]);

// An accepted update replaces only its call's event object. Equal versions can
// still carry a promotion, so cache the event identity rather than its version number alone.
const presentations = new WeakMap<ToolDraft, DraftPresentation>();

export function presentToolDraft(draft: ToolDraft): DraftPresentation {
  const cached = presentations.get(draft);
  if (cached) return cached;
  const presentation = parseToolDraft(draft);
  presentations.set(draft, presentation);
  return presentation;
}

function parseToolDraft(draft: ToolDraft): DraftPresentation {
  const head = draft.head.slice(0, 4096);
  const tail = draft.tail.slice(-3072);
  const fields = strings(head);
  const headCommand = fields.find((field) => field.key === "command");
  const commandText = headCommand?.value;
  const commandComplete = headCommand?.complete ?? false;
  const last = fields.at(-1);
  const name = draft.name || "tool";
  const icon = toolCallKind(name);
  const kind = icon === "read" || icon === "write" || icon === "edit" ? icon : null;
  if (tail && kind !== "edit") {
    // The tail starts at an arbitrary byte, possibly inside an escape. Do not
    // join it to the head or interpret it as a continuation of that escape.
    if (last && !last.complete) {
      const suffix = unescapeText(tail, true);
      if (["content", "command", "task", "question"].includes(last.key))
        last.value += `\n…\n${suffix.text}`;
      fields.push(...strings(tail.slice(suffix.end)));
    } else {
      fields.push(...strings(tail));
    }
  }
  const get = (key: string) => fields.find((field) => field.key === key)?.value;
  const path = kind && fields.find(({ key }) => key === (name === kind ? "path" : "file_path"));
  const parts = path ? path.value.replace(/[\\/]+$/, "").split(/[\\/]/) : [];
  const fileName = parts.at(-1) ?? "";
  const parent = parts.at(-2);
  const skill =
    kind === "read" &&
    path &&
    path.complete &&
    fileName.toLowerCase() === "skill.md" &&
    parent &&
    parent !== "." &&
    parent !== ".."
      ? parent
      : null;
  const result: DraftPresentation = {
    icon: skill ? "skill" : icon,
    title: icon === "generic" ? oneLine(name, 120) : "",
    detail: null,
    preview: null,
  };

  if (icon === "browser" || icon === "webRead" || icon === "webSearch") {
    // Browser arguments can include typed text or form values; summarize only the action and host.
    const complete = (key: string) =>
      fields.find((field) => field.key === key && field.complete)?.value;
    if (icon === "webSearch") result.title = oneLine(get("query") ?? "", 120);
    else if (icon === "webRead") result.title = webHost(complete("url")) ?? "";
    else {
      const action = complete("action");
      if (action && browserActions.has(action)) {
        const host = action === "navigate" ? webHost(complete("url")) : null;
        result.title =
          action === "navigate" && host
            ? oneLine(`navigate to ${host}`, 120)
            : action.replaceAll("_", " ");
      }
    }
    return result;
  }

  if (icon === "listAgents" || icon === "listPending" || icon === "cancelPending") {
    result.title = icon === "listAgents" ? "live agents" : "pending calls";
    return result;
  }

  if (kind) {
    result.title = oneLine(skill ?? fileName, 120);
    if (kind === "write") {
      const text = get("content");
      if (text) result.preview = { style: "code", text };
    } else if (kind === "edit") {
      const { parts, detail } = editPreview(draft, fields, tail);
      result.detail = detail;
      if (parts.length) result.preview = { style: "edit", parts };
    }
  } else if (icon === "terminal") {
    const text = get("command");
    if (text && draft.state === "drafting") result.preview = { style: "code", text };
    else if (commandText) result.title = bashExcerpt(commandText, !commandComplete);
  } else if (name === "subagent" || name === "ask_user") {
    const text = get(name === "subagent" ? "task" : "question");
    if (text) result.preview = { style: "prose", text };
  } else {
    const text = unescapeText(head).text + (tail ? `\n…\n${unescapeText(tail).text}` : "");
    if (text) result.preview = { style: "code", text };
  }
  return result;
}
