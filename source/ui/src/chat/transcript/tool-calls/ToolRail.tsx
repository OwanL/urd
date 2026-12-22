// The idle bracket and the waiting line share the exact same closed turn.
// Coordinates are relative to the 26px tool row, including its -6px inset.
export function lowerTurn(open: number) {
  const y = 12.65 + 28.35 * open;
  const x = 17 + open;
  return `V${y - 10.25 - 0.25 * open} C7.5 ${y - 3.2 - 0.3 * open} ${10.55 + 0.45 * open} ${y} ${x} ${y} H${x + 24.5 * open ** 1.55}`;
}

const first = "M17 12.65 C10.55 12.65 7.5 15.85 7.5 22.9 V26";
const last = `M7.5 0 ${lowerTurn(0)}`;

export function ToolRail({ previous, next }: { previous: boolean; next: boolean }) {
  return (
    <svg class="tool-rail" width="20" height="26" fill="none" aria-hidden="true">
      <path d={!previous ? first : next ? "M7.5 0 V26" : last} />
    </svg>
  );
}
