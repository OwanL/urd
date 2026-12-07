type TabAccent = (tab: HTMLElement, travel: number) => void;

type PreviewMotion = {
  enabled: () => boolean;
  accent: TabAccent;
  depart: (ghost: HTMLElement) => void;
};

const containers = ".chat-tabs, .working-tab-slot";

/** Decorate committed Workspace updates without intercepting tab actions or owning their layout. */
export function observeTabCommits(root: HTMLElement, { enabled, accent, depart }: PreviewMotion) {
  const tablist = () => root.querySelector<HTMLElement>(".chat-tab-list");
  let list = tablist();
  let before = snapshot(list);
  new MutationObserver((records) => {
    const added = records.flatMap((record) => [...record.addedNodes]);
    const current = list;
    if (!current?.isConnected) {
      list = tablist();
      before = snapshot(list);
      return;
    }
    if (
      !records.some(
        ({ target, type }) =>
          target instanceof HTMLElement &&
          (type === "attributes" ? current.contains(target) : target.matches(containers)),
      ) &&
      !added.some((node) => node instanceof HTMLElement && node.matches(".chat-tab-departure"))
    )
      return;
    const after = snapshot(current);
    if (enabled()) {
      for (const node of added) {
        if (node instanceof HTMLElement && node.matches(".chat-tab-departure")) depart(node);
      }
      for (const [id, { tab, container, left }] of after.positions) {
        if (tab.classList.contains("is-dragging")) continue;
        const old = before.positions.get(id);
        const travel = old?.container === container ? left - old.left : 0;
        const selected = after.active === id && before.active !== id;
        if (travel || selected || !old || old.container !== container) accent(tab, travel);
      }
    }
    before = after;
  }).observe(root, { subtree: true, childList: true, attributeFilter: ["aria-selected"] });
}

function snapshot(list: HTMLElement | null) {
  const positions = new Map(
    [...(list?.querySelectorAll<HTMLElement>(".chat-tab[data-tab-id]") ?? [])].map((tab) => [
      tab.dataset.tabId!,
      { tab, container: tab.parentElement, left: tab.offsetLeft },
    ]),
  );
  const active = list?.querySelector(".chat-tab.is-active")?.getAttribute("data-tab-id");
  return { positions, active };
}
