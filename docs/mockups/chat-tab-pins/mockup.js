const sampleTabs = [
  { id: "notes", title: "Project notes", initials: "PN", tint: "#353352", ink: "#d3cdef", pinned: true },
  { id: "sidebar", title: "Sidebar layout", initials: "SL", tint: "#243e36", ink: "#b7d9c8", pinned: true, running: true },
  { id: "recovery", title: "Session recovery", initials: "SR", tint: "#3d3428", ink: "#e2cfb5", pinned: false },
  { id: "release", title: "Release prep", initials: "RP", tint: "#303b4a", ink: "#bfd2ea", pinned: false },
  { id: "transcript", title: "Transcript rendering", initials: "TR", tint: "#45313a", ink: "#e0bdcb", pinned: false },
];

function icon(name, className = "") {
  return `<svg class="icon ${className}" aria-hidden="true"><use href="#${name}"/></svg>`;
}

for (const preview of document.querySelectorAll(".preview")) {
  let tabs = sampleTabs.map((tab) => ({ ...tab }));
  let activeId = "recovery";
  let menuId = null;
  const compact = preview.dataset.style === "compact";
  preview.innerHTML = `
    <div class="top-strip">
      <div class="chat-tabs" role="tablist" aria-label="Chats"></div>
      <button class="new-chat" aria-label="New chat" disabled>${icon("plus")}</button>
    </div>
    <div class="mock-chat" id="chat-${preview.dataset.style}" role="tabpanel"><h3></h3></div>
    <div class="chat-tab-menu" role="menu" hidden></div>
    <div class="tab-order-announcement" aria-live="polite"></div>`;

  const strip = preview.querySelector(".chat-tabs");
  const panel = preview.querySelector(".mock-chat");
  const menu = preview.querySelector(".chat-tab-menu");
  const announcement = preview.querySelector(".tab-order-announcement");
  const tabButton = (id) => strip.querySelector(`[data-id="${id}"]`);

  function renderTabs() {
    strip.innerHTML = tabs.map((tab) => {
      const active = tab.id === activeId;
      const small = compact && tab.pinned;
      const label = [tab.title, tab.pinned && "Pinned", tab.running && "Running"].filter(Boolean).join(", ");
      const name = small
        ? `<span class="pin-avatar" style="--avatar-bg:${tab.tint};--avatar-fg:${tab.ink}" aria-hidden="true">${tab.initials}</span>`
        : `<span class="tab-label">${tab.pinned ? icon("pin", "pin-marker") : ""}<span class="tab-title">${tab.title}</span></span>`;
      return `<div class="chat-tab${active ? " is-active" : ""}${tab.pinned ? " is-pinned" : ""}${small ? " is-compact" : ""}">
        <button type="button" title="${label}" id="${preview.dataset.style}-${tab.id}" data-id="${tab.id}"
          role="tab" aria-label="${label}" aria-selected="${active}" aria-haspopup="menu"
          aria-keyshortcuts="Shift+F10" aria-controls="${panel.id}" tabindex="${active ? 0 : -1}">
          ${name}${tab.running ? '<span class="tab-activity-dot" aria-hidden="true"></span>' : ""}
        </button>
        ${!tab.pinned && !tab.running ? `<span class="preview-close" aria-hidden="true">${icon("close")}</span>` : ""}
      </div>`;
    }).join("");
    panel.setAttribute("aria-labelledby", tabButton(activeId).id);
    panel.querySelector("h3").textContent = tabs.find((tab) => tab.id === activeId).title;
  }

  function placeMenu() {
    if (!menuId) return;
    const offset = tabButton(menuId).getBoundingClientRect().left - preview.getBoundingClientRect().left;
    menu.style.left = `${Math.max(8, Math.min(offset, preview.clientWidth - menu.offsetWidth - 8))}px`;
  }

  function closeMenu(restoreFocus = false) {
    if (!menuId) return;
    const trigger = tabButton(menuId);
    trigger.closest(".chat-tab").classList.remove("is-context-target");
    trigger.removeAttribute("aria-expanded");
    menu.hidden = true;
    menuId = null;
    if (restoreFocus) trigger.focus({ preventScroll: true });
  }

  function openMenu(id, focus) {
    closeMenu();
    const trigger = tabButton(id);
    const tab = tabs.find((item) => item.id === id);
    menuId = id;
    trigger.setAttribute("aria-expanded", "true");
    trigger.closest(".chat-tab").classList.add("is-context-target");
    menu.setAttribute("aria-label", `${tab.title} actions`);
    menu.innerHTML = `
      <button type="button" role="menuitem">${icon(tab.pinned ? "unpin" : "pin")} ${tab.pinned ? "Unpin tab" : "Pin tab"}</button>
      <button type="button" role="menuitem" disabled>${icon("moon")} Snooze…</button>
      <button type="button" role="menuitem" disabled>${icon("close")} Close chat</button>`;
    menu.hidden = false;
    placeMenu();
    if (focus) menu.firstElementChild.focus({ preventScroll: true });
  }

  function revealTab(id) {
    const button = tabButton(id);
    button.focus({ preventScroll: true });
    button.closest(".chat-tab").scrollIntoView({ block: "nearest", inline: "nearest" });
  }

  strip.addEventListener("contextmenu", (event) => {
    const button = event.target.closest("[role=tab]");
    if (!button) return;
    event.preventDefault();
    openMenu(button.dataset.id, true);
  });

  strip.addEventListener("click", (event) => {
    const button = event.target.closest("[role=tab]");
    if (!button) return;
    closeMenu();
    activeId = button.dataset.id;
    renderTabs();
    revealTab(activeId);
  });

  strip.addEventListener("keydown", (event) => {
    const id = event.target.dataset.id;
    if (!id) return;
    if (event.key === "ContextMenu" || (event.shiftKey && event.key === "F10")) {
      event.preventDefault();
      openMenu(id, true);
    } else if (["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) {
      event.preventDefault();
      closeMenu();
      const index = tabs.findIndex((tab) => tab.id === id);
      const step = event.key === "ArrowLeft" ? -1 : 1;
      const next = event.key === "Home" ? 0 : event.key === "End" ? tabs.length - 1 : (index + step + tabs.length) % tabs.length;
      activeId = tabs[next].id;
      renderTabs();
      revealTab(activeId);
    }
  });

  menu.addEventListener("click", (event) => {
    if (!menuId || event.target.closest("button") !== menu.firstElementChild) return;
    const tab = tabs.find((item) => item.id === menuId);
    closeMenu();
    const remaining = tabs.filter((item) => item !== tab);
    const boundary = remaining.filter((item) => item.pinned).length;
    tab.pinned = !tab.pinned;
    tabs = [...remaining.slice(0, boundary), tab, ...remaining.slice(boundary)];
    renderTabs();
    revealTab(tab.id);
    announcement.textContent = `${tab.title} ${tab.pinned ? "pinned" : "unpinned"}.`;
  });

  preview.addEventListener("keydown", (event) => {
    if (event.key !== "Escape" || !menuId) return;
    event.preventDefault();
    closeMenu(true);
  });
  document.addEventListener("pointerdown", (event) => {
    if (!menu.contains(event.target)) closeMenu();
  });
  menu.addEventListener("focusout", (event) => {
    if (event.relatedTarget && !menu.contains(event.relatedTarget)) closeMenu();
  });
  strip.addEventListener("scroll", placeMenu);
  window.addEventListener("resize", placeMenu);

  renderTabs();
  openMenu(preview.dataset.initialMenu, false);
}
