export type IconName =
  | "send"
  | "more"
  | "stop"
  | "pause"
  | "plus"
  | "close"
  | "chevron"
  | "menu"
  | "arrow-left"
  | "chats"
  | "moon"
  | "pin"
  | "settings"
  | "refresh"
  | "check"
  | "copy"
  | "qr-code"
  | "search"
  | "arrow-down"
  | "terminal"
  | "file-read"
  | "browser"
  | "volume"
  | "volume-low"
  | "volume-muted"
  | "volume-pending"
  | "volume-error"
  | "key"
  | "minimize"
  | "maximize"
  | "restore"
  | "web-article"
  | "agent-list"
  | "question"
  | "book-open"
  | "file-write"
  | "edit"
  | "list"
  | "cancel"
  | "tool"
  | "background"
  | "subagents"
  | "layers"
  | "return"
  | "ask"
  | "warning";

const speaker = "M3 9h5l5-4v14l-5-4H3Z";
const paths: Record<IconName, string> = {
  send: "m22 2-7 20-4-9-9-4 20-7ZM22 2 11 13",
  more: "M5 12h.01M12 12h.01M19 12h.01",
  stop: "M6 6h12v12H6Z",
  pause: "M9 5v14m6-14v14",
  plus: "M12 5v14M5 12h14",
  close: "m6 6 12 12M6 18 18 6",
  chevron: "m6 9 6 6 6-6",
  menu: "M3 8h18M3 16h12",
  "arrow-left": "M20 12H4m7-7-7 7 7 7",
  chats:
    "M9 3.75h9a3 3 0 0 1 3 3v4.5a3 3 0 0 1-3 3h-1.65l-3 2.55v-2.55H9a3 3 0 0 1-3-3v-4.5a3 3 0 0 1 3-3Z" +
    "M6 8.25h-.75a3 3 0 0 0-3 3v4.5a3 3 0 0 0 3 3h1.5l3 2.25V18.3",
  pin: "M16 3 21 8l-3 1-3 3 1 4-2 2-4-4-6 6 6-6-4-4 2-2 4 1 3-3 1-3Z",
  moon: "M20.9 13A9 9 0 0 1 11 3.1 9 9 0 1 0 20.9 13Z",
  settings:
    "M9.5 3 9 5 7.5 6 5.5 5.5 3 10.5 4.5 12 3 13.5 5.5 18.5 7.5 18 9 19 9.5 21h5l.5-2 1.5-1 2 .5 2.5-5-1.5-1.5 1.5-1.5-2.5-5-2 .5-1.5-1-.5-2ZM15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z",
  refresh: "M20 7v5h-5M4 17v-5h5M6.1 6.1A8 8 0 0 1 20 12M4 12a8 8 0 0 0 13.9 5.9",
  check: "m5 12 4 4L19 6",
  copy: "M10 8h9a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2h-9a2 2 0 0 1-2-2v-9a2 2 0 0 1 2-2ZM15 5a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2",
  "qr-code": "M3 3h6v6H3ZM15 3h6v6h-6ZM3 15h6v6H3ZM14 14h3v3h-3ZM21 14v3M14 21h3M21 21h.01",
  search: "M19 10a9 9 0 1 1-18 0 9 9 0 0 1 18 0Zm-2.5 6.5L22 22",
  "arrow-down": "M12 4v16m-7-7 7 7 7-7",
  terminal: "m4 17 6-6-6-6M12 19h8",
  browser:
    "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20ZM2 12h20" +
    "M12 2c2.9 2.9 4.3 6.2 4.3 10s-1.4 7.1-4.3 10c-2.9-2.9-4.3-6.2-4.3-10S9.1 4.9 12 2Z",
  key: "M14 3a6 6 0 0 0-5.7 7.9L3 16.2V21h4.8l1.9-1.9v-2.8h2.8l1.6-1.6A6 6 0 0 0 14 3ZM15.5 8.5h.01",
  volume: speaker + "M16 9a5 5 0 0 1 0 6m2.5-9a9 9 0 0 1 0 12",
  "volume-low": speaker + "M16 9a5 5 0 0 1 0 6",
  "volume-muted": speaker + "M17 9.5l5 5m0-5-5 5",
  "volume-pending": speaker + "M16 12h.01M19 12h.01M22 12h.01",
  "volume-error": speaker + "M19 7v6m0 4h.01",
  minimize: "M5 16h14",
  maximize: "M5 5h14v14H5Z",
  restore: "M4 8h12v12H4ZM8 8V4h12v12h-4",
  "web-article": "M3 4h18v16H3ZM7 8h10M7 12h4v4H7ZM15 12h2m-2 4h2",
  "agent-list": "M11 8a3 3 0 1 1-6 0 3 3 0 1 1 6 0ZM3 19a5 5 0 0 1 10 0M16 7h5m-5 5h5m-5 5h5",
  question:
    "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0ZM9 9a3 3 0 1 1 4.5 2.6c-1 .6-1.5 1.4-1.5 2.4m0 3h.01",
  "file-read": "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8ZM14 2v6h6M8 13h8M8 17h6",
  "book-open": "M12 6Q8 3 2 4v15q6-1 10 2 4-3 10-2V4q-6-1-10 2Zm0 0v15",
  "file-write":
    "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8ZM14 2v6h6M12 18v-6M9 15h6",
  edit: "M12 20h9M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4Z",
  list: "M8 6h13M8 12h13M8 18h13M3 6h.01M3 12h.01M3 18h.01",
  cancel: "M6 6h12v12H6ZM9 9l6 6m0-6-6 6",
  tool: "M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.8-3.8a6 6 0 0 1-7.9 7.9l-6.9 6.9a2.1 2.1 0 0 1-3-3l6.9-6.9a6 6 0 0 1 7.9-7.9Z",
  // Tabler Icons: Subtask (MIT; see public/THIRD-PARTY-NOTICES.txt).
  background:
    "M6 9h6M4 5h4M6 5v11a1 1 0 0 0 1 1h5" +
    "M12 8a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2a1 1 0 0 1-1 1h-6a1 1 0 0 1-1-1Z" +
    "M12 16a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2a1 1 0 0 1-1 1h-6a1 1 0 0 1-1-1Z",
  subagents:
    "M5.625 7.5a3.375 3.375 0 1 1 6.75 0 3.375 3.375 0 1 1-6.75 0Z" +
    "M3.375 19.5c.375-3.375 2.25-5.25 5.625-5.25S14.25 16.125 14.625 19.5" +
    "M14.625 8.25a2.625 2.625 0 1 1 5.25 0 2.625 2.625 0 1 1-5.25 0Z" +
    "M16.125 14.25c2.625.15 4.125 1.65 4.5 4.5",
  layers: "m12 4 9 5-9 5-9-5 9-5ZM21 14l-9 5-9-5",
  return: "M9 10 4 15l5 5M20 4v7a4 4 0 0 1-4 4H4",
  ask: "M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2Z",
  warning:
    "M10.3 4.9 2.5 18a2 2 0 0 0 1.7 3h15.6a2 2 0 0 0 1.7-3L13.7 4.9a2 2 0 0 0-3.4 0ZM12 9v4m0 4h.01",
};

export function Icon({ name }: { name: IconName }) {
  return (
    <svg
      class="icon"
      width="24"
      height="24"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      stroke-width="2"
      stroke-linecap="round"
      stroke-linejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={paths[name]} />
    </svg>
  );
}
