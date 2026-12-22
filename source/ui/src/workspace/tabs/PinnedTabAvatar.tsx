export function PinnedTabAvatar({ id, title }: { id: string; title: string }) {
  const initials =
    title
      .trim()
      .split(/\s+/u, 2)
      .map((word) => [...word][0])
      .join("")
      .toUpperCase() || "?";
  const tint = [...id].reduce((hash, char) => (hash * 31 + char.charCodeAt(0)) >>> 0, 0) % 5;
  return (
    <span class={`tab-pin-avatar tint-${tint}`} aria-hidden="true">
      {initials}
    </span>
  );
}
