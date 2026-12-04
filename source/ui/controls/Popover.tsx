import type { ComponentChildren, RefObject, TargetedKeyboardEvent } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { placePopover } from "./PopoverGeometry.ts";
import type { PopoverPlacement } from "./PopoverGeometry.ts";
import "./overlays.css";

export interface PopoverProps {
  anchor: RefObject<HTMLElement | null>;
  id?: string;
  class?: string;
  role?: "dialog" | "listbox" | "menu" | "tooltip";
  label?: string;
  placement?: PopoverPlacement;
  initialFocus?: RefObject<HTMLElement | null>;
  // Hover-opened surfaces must not take focus from what the user is doing.
  autoFocus?: boolean;
  onClose: (returnFocus: boolean) => void;
  onPointerEnter?: () => void;
  onPointerLeave?: () => void;
  children: ComponentChildren;
}

// Reveal only within the option list, never by scrolling the surrounding conversation.
export function scrollOptionIntoView(option: HTMLElement | null) {
  const list = option?.closest('[role="listbox"]');
  if (!option || !list) return;
  const row = option.getBoundingClientRect();
  const bounds = list.getBoundingClientRect();
  if (row.top < bounds.top) list.scrollTop -= bounds.top - row.top;
  else if (row.bottom > bounds.bottom) list.scrollTop += row.bottom - bounds.bottom;
}

function menuItems(menu: HTMLElement) {
  return Array.from(
    menu.querySelectorAll<HTMLButtonElement>('button[role="menuitem"]:enabled'),
  ).filter((item) => item.closest('[role="menu"]') === menu);
}

function focusPopover(element: HTMLElement, initialFocus?: RefObject<HTMLElement | null>) {
  const firstItem = element.matches('[role="menu"]') ? menuItems(element)[0] : undefined;
  (initialFocus?.current ?? firstItem ?? element).focus({ preventScroll: true });
}

function moveMenuFocus(event: TargetedKeyboardEvent<HTMLDivElement>) {
  if (event.defaultPrevented || !["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key))
    return;
  const menu = event.currentTarget;
  if (!(event.target instanceof Element) || event.target.closest('[role="menu"]') !== menu) return;
  const items = menuItems(menu);
  if (!items.length) return;
  event.preventDefault();
  const index = items.findIndex((item) => item === document.activeElement);
  const first = event.key === "Home" || (event.key === "ArrowDown" && index < 0);
  const last = event.key === "End" || (event.key === "ArrowUp" && index < 0);
  const step = event.key === "ArrowDown" ? 1 : -1;
  const next = first ? 0 : last ? items.length - 1 : (index + step + items.length) % items.length;
  items[next]?.focus();
}

// Mount only while open. The browser top layer avoids clipping without a portal or a modal.
export function Popover({
  anchor,
  id,
  class: className,
  role = "dialog",
  label,
  placement = "below",
  initialFocus,
  autoFocus = true,
  onClose,
  onPointerEnter,
  onPointerLeave,
  children,
}: PopoverProps) {
  const surface = useRef<HTMLDivElement>(null);
  const latest = useRef({ onClose, initialFocus, autoFocus });
  latest.current = { onClose, initialFocus, autoFocus };

  useLayoutEffect(() => {
    const element = surface.current;
    const control = anchor.current;
    if (!element || !control) return;
    let frame = 0;
    let closed = false;
    const interactive = role !== "tooltip";
    const position = () => {
      frame = 0;
      const viewport = { width: window.innerWidth, height: window.innerHeight };
      // Measuring at the authored height can temporarily expand the surface and clamp scrollTop.
      const scrollTop = element.scrollTop;
      element.style.maxWidth = `min(var(--popover-max-width, 28rem), ${Math.max(0, viewport.width - 16)}px)`;
      element.style.maxHeight = "";
      const style = getComputedStyle(element);
      const cssMaxHeight = Number.parseFloat(style.maxHeight);
      const heightLimit = Number.isFinite(cssMaxHeight) ? cssMaxHeight : Number.POSITIVE_INFINITY;
      const bounds = element.getBoundingClientRect();
      // Visible overflow is decoration (such as a connector), not surface height.
      const contentHeight =
        style.overflowY === "visible"
          ? bounds.height
          : Math.max(
              bounds.height,
              element.scrollHeight + element.offsetHeight - element.clientHeight,
            );
      const height = Math.min(contentHeight, heightLimit);
      const anchorBounds = control.getBoundingClientRect();
      const placed = placePopover(
        anchorBounds,
        { width: bounds.width, height },
        viewport,
        placement,
      );
      element.style.left = `${placed.left}px`;
      element.style.top = `${placed.top}px`;
      element.style.setProperty(
        "--popover-anchor-x",
        `${("anchorX" in placed ? placed.anchorX : (anchorBounds.left + anchorBounds.right) / 2) - placed.left}px`,
      );
      element.style.maxHeight = `${Math.min(heightLimit, placed.maxHeight)}px`;
      if (scrollTop) element.scrollTop = scrollTop;
      element.dataset.placement = placed.placement;
      element.dataset.diagonalSide = "diagonalSide" in placed ? placed.diagonalSide : "";
      element.style.visibility = "visible";
    };
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(position);
    };
    const onAncestorScroll = (event: Event) => {
      // Only scrolling an ancestor can move the anchor. Leave the menu's own scroll alone.
      if (event.target instanceof Node && event.target.contains(control)) schedule();
    };
    const close = (returnFocus: boolean) => {
      if (closed) return;
      closed = true;
      // Restore synchronously, before a consumer can unmount or replace the anchor.
      if (returnFocus && control.isConnected) control.focus({ preventScroll: true });
      latest.current.onClose(returnFocus);
    };
    const inside = (event: Event) => {
      const path = event.composedPath();
      return path.includes(element) || path.includes(control);
    };
    const outside = (event: Event) => {
      if (!inside(event)) close(false);
    };
    const escape = (event: KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      const nearest = event
        .composedPath()
        .find((node) => node instanceof HTMLElement && node.matches(".popover:popover-open"));
      if (interactive && nearest && nearest !== element) return;
      event.preventDefault();
      // Descriptions dismiss before an enclosing menu gets the same Escape.
      if (!interactive) event.stopPropagation();
      close(interactive && element.contains(document.activeElement));
    };

    element.style.visibility = "hidden";
    element.showPopover();
    position();
    if (interactive) {
      document.dispatchEvent(new Event("urd:popover-open"));
      if (latest.current.autoFocus) focusPopover(element, latest.current.initialFocus);
    }
    const observer = new ResizeObserver(schedule);
    observer.observe(control);
    observer.observe(element);
    document.addEventListener("pointerdown", outside, true);
    document.addEventListener("focusin", outside, true);
    document.addEventListener("keydown", escape, !interactive);
    window.addEventListener("resize", schedule);
    window.addEventListener("scroll", onAncestorScroll, true);
    return () => {
      cancelAnimationFrame(frame);
      observer.disconnect();
      document.removeEventListener("pointerdown", outside, true);
      document.removeEventListener("focusin", outside, true);
      document.removeEventListener("keydown", escape, !interactive);
      window.removeEventListener("resize", schedule);
      window.removeEventListener("scroll", onAncestorScroll, true);
      if (element.matches(":popover-open")) element.hidePopover();
    };
  }, [anchor, placement, role]);

  // A hover-opened surface takes focus once it is deliberately activated.
  useLayoutEffect(() => {
    const element = surface.current;
    if (!autoFocus || role === "tooltip" || !element?.matches(":popover-open")) return;
    if (element.contains(document.activeElement)) return;
    focusPopover(element, latest.current.initialFocus);
  }, [autoFocus, role]);

  return (
    <div
      ref={surface}
      id={id}
      class={`popover${className ? ` ${className}` : ""}`}
      popover="manual"
      role={role}
      aria-label={label}
      tabIndex={role === "tooltip" ? undefined : -1}
      onKeyDown={role === "menu" ? moveMenuFocus : undefined}
      onPointerEnter={onPointerEnter}
      onPointerLeave={onPointerLeave}
    >
      {children}
    </div>
  );
}
