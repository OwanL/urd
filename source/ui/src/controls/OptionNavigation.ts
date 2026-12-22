type OptionNavigationKey = "ArrowDown" | "ArrowUp" | "Home" | "End";

export function isOptionNavigationKey(key: string): key is OptionNavigationKey {
  return key === "ArrowDown" || key === "ArrowUp" || key === "Home" || key === "End";
}

export function nextOptionIndex(key: OptionNavigationKey, index: number, count: number): number {
  if (count === 0) return -1;
  if (key === "Home") return 0;
  if (key === "End") return count - 1;
  if (index < 0) return key === "ArrowDown" ? 0 : count - 1;
  const step = key === "ArrowDown" ? 1 : -1;
  return (index + step + count) % count;
}
