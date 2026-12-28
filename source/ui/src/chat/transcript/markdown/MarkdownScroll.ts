interface ScrollGroup {
  left: number;
  width: number;
  parts: Set<HTMLElement>;
  codeWidths?: ResizeObserver;
}

// A single fence or table may span several viewport slices. Keep its position
// while any fragment (including a staged replacement) is mounted in this chat.
const transcripts = new WeakMap<Element, Map<string, ScrollGroup>>();

// Tables already have equal columns. In a fence, even a fragment with only
// short lines needs the full scroll range so the user can pan back.
function observeCodeWidths(group: ScrollGroup) {
  return new ResizeObserver((entries) => {
    const width = Math.max(...entries.map((entry) => entry.contentRect.width));
    if (width <= group.width) return;
    group.width = width;
    for (const part of group.parts) part.style.setProperty("--fence-width", `${width}px`);
  });
}

export function markdownScroll(key: string) {
  return (node: HTMLElement | null) => {
    const port = node?.closest(".transcript-scrollport");
    if (!node || !port) return;
    let groups = transcripts.get(port);
    if (!groups) {
      groups = new Map();
      transcripts.set(port, groups);
    }
    const group: ScrollGroup = groups.get(key) ?? { left: 0, width: 0, parts: new Set() };
    groups.set(key, group);
    group.parts.add(node);

    const code = node.matches("pre") ? node.firstElementChild : null;
    if (code) {
      if (group.width) node.style.setProperty("--fence-width", `${group.width}px`);
      group.codeWidths ??= observeCodeWidths(group);
      group.codeWidths.observe(code);
    }

    const scroll = () => {
      const left = node.scrollLeft;
      if (left === group.left || node.closest("[inert]")) return;
      group.left = left;
      for (const part of group.parts) if (part !== node) part.scrollLeft = left;
    };
    if (group.left) node.scrollLeft = group.left;
    node.addEventListener("scroll", scroll);
    return () => {
      node.removeEventListener("scroll", scroll);
      if (code) {
        group.codeWidths?.unobserve(code);
        node.style.removeProperty("--fence-width");
      }
      group.parts.delete(node);
      if (!group.parts.size) groups.delete(key);
    };
  };
}
