// Viewer control glyphs the shared Icon set does not carry.
export type BrowserIconName = "key" | "minimize" | "maximize" | "restore";

const paths: Record<BrowserIconName, string> = {
  key: "M14 3a6 6 0 0 0-5.7 7.9L3 16.2V21h4.8l1.9-1.9v-2.8h2.8l1.6-1.6A6 6 0 0 0 14 3ZM15.5 8.5h.01",
  minimize: "M5 16h14",
  maximize: "M5 5h14v14H5Z",
  restore: "M4 8h12v12H4ZM8 8V4h12v12h-4",
};

export function BrowserIcon({ name }: { name: BrowserIconName }) {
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
