export function readVisibleTab(tab: Element | null | undefined) {
  const strip = tab?.parentElement;
  if (!tab?.isConnected || !strip) return null;
  const bounds = tab.getBoundingClientRect();
  const viewport = strip.getBoundingClientRect();
  const left = Math.max(bounds.left, viewport.left);
  const right = Math.min(bounds.right, viewport.right);
  if (right <= left || !bounds.height) return null;
  const clip = left > bounds.left || right < bounds.right ? { left, right } : null;
  return { bounds, clip };
}
