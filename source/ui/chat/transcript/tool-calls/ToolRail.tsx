// Coordinates are relative to the 26px tool row, including its -6px inset.
const first = "M17 12.65 C10.55 12.65 7.5 15.85 7.5 22.9 V26";
const last = "M7.5 0 V2.4 C7.5 9.45 10.55 12.65 17 12.65";

export function ToolRail({ previous, next }: { previous: boolean; next: boolean }) {
  return (
    <svg class="tool-rail" width="20" height="26" fill="none" aria-hidden="true">
      <path d={!previous ? first : next ? "M7.5 0 V26" : last} />
    </svg>
  );
}
