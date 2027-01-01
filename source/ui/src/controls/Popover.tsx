import type { ComponentChildren, RefObject, TargetedKeyboardEvent } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { isOptionNavigationKey, nextOptionIndex } from "./input/OptionNavigation.ts";
import { placePopover } from "./PopoverGeometry.ts";
import type { PopoverPlacement } from "./PopoverGeometry.ts";
import "./overlays.css";

export interface PopoverProps {
  anchor: RefObject<HTMLElement | null>;
  id?: string;
  focusAnchor?: RefObject<HTMLElement | null>;
  class?: string;
  role?: "dialog" | "listbox" | "menu" | "tooltip";
  label?: string;
  // CSS placement keeps the top layer and input handling but lets the view fill its own bounds.
  placement?: PopoverPlacement | "css";
  // Dynamic cards can keep their attached edge as asynchronously loaded content changes height.
  growFromAnchor?: boolean;
  initialFocus?: RefObject<HTMLElement | null>;
  // Hover-opened surfaces must not take focus from what the user is doing.
  autoFocus?: boolean;
  // Link sequential keyboard navigation to a non-autofocusing trigger.
  followAnchorTabOrder?: boolean;
  closeOnOutsideFocus?: boolean;
  onClose: (returnFocus: boolean) => void;
  onPointerEnter?: () => void;
  onPointerLeave?: () => void;
  children: ComponentChildren;
}

// Reveal only within the option list, never by scrolling the surrounding conversation.
export function scrollOptionIntoView(option: HTMLElement | null) {
  const list = option?.closest('[role="listbox"]');
  if (option && list) list.scrollTop += rowOverflow(list, option);
}

function rowOverflow(list: Element, option: Element, height = list.clientHeight) {
  const row = option.getBoundingClientRect();
  const top = list.getBoundingClientRect().top + list.clientTop;
  if (row.top < top) return Math.floor(row.top - top);
  return Math.max(0, Math.ceil(row.bottom - top - height));
}

// Nested popovers own their focus and key handling, even if they're dialogs rather than menus.
function menuItems(menu: HTMLElement) {
  return Array.from(
    menu.querySelectorAll<HTMLButtonElement>('button[role="menuitem"]:enabled'),
  ).filter((item) => item.closest("[popover]") === menu);
}

function focusPopover(element: HTMLElement, initialFocus?: RefObject<HTMLElement | null>) {
  const firstItem = element.matches('[role="menu"]') ? menuItems(element)[0] : undefined;
  (initialFocus?.current ?? firstItem ?? element).focus({ preventScroll: true });
}

// Don't pull a menu back to a row the user has already scrolled away from.
function visibleMenuFocus(menu: HTMLElement, height?: number) {
  const item = document.activeElement;
  if (!item || item === menu || item.closest("[popover]") !== menu) return;
  if (!rowOverflow(menu, item, height)) return item;
}

function moveMenuFocus(event: TargetedKeyboardEvent<HTMLDivElement>) {
  if (event.defaultPrevented || !isOptionNavigationKey(event.key)) return;
  const menu = event.currentTarget;
  if (!(event.target instanceof Element) || event.target.closest("[popover]") !== menu) return;
  const items = menuItems(menu);
  if (!items.length) return;
  event.preventDefault();
  const index = items.findIndex((item) => item === document.activeElement);
  items[nextOptionIndex(event.key, index, items.length)]?.focus();
}

// Mount only while open. The browser top layer avoids clipping without a portal or a modal.
export function Popover({
  anchor,
  focusAnchor,
  id,
  class: className,
  role = "dialog",
  label,
  placement = "below",
  growFromAnchor = false,
  initialFocus,
  autoFocus = true,
  followAnchorTabOrder = false,
  closeOnOutsideFocus = true,
  onClose,
  onPointerEnter,
  onPointerLeave,
  children,
}: PopoverProps) {
  const surface = useRef<HTMLDivElement>(null);
  const refreshAnchor = useRef<(() => void) | null>(null);
  const latest = useRef({ onClose, initialFocus, autoFocus });
  latest.current = { onClose, initialFocus, autoFocus };

  useLayoutEffect(() => {
    const element = surface.current;
    if (!element || !anchor.current) return;
    let frame = 0;
    let closed = false;
    let observedAnchor: HTMLElement | null = null;
    let previousHeight: number | undefined;
    const interactive = role !== "tooltip";
    const parent = placement === "diagonal" ? anchor.current.closest(".popover") : null;
    const position = () => {
      cancelAnimationFrame(frame);
      frame = 0;
      const control = anchor.current;
      if (!control) return;
      if (observedAnchor !== control) {
        if (observedAnchor) observer.unobserve(observedAnchor);
        observer.observe(control);
        observedAnchor = control;
      }
      if (placement === "css") {
        // CSS has already resized the menu. Reveal only focus visible before the resize.
        const focused = role === "menu" && visibleMenuFocus(element, previousHeight);
        previousHeight = element.clientHeight;
        if (focused) element.scrollTop += rowOverflow(element, focused);
        element.style.visibility = "visible";
        return;
      }
      const viewport = { width: window.innerWidth, height: window.innerHeight };
      // Measuring at the authored height can temporarily expand the surface and clamp scrollTop.
      const scrollTop = element.scrollTop;
      const focused = role === "menu" && visibleMenuFocus(element);
      element.style.maxWidth = `min(var(--popover-max-width, 28rem), ${Math.max(0, viewport.width - 16)}px)`;
      element.style.maxHeight = "";
      const style = getComputedStyle(element);
      const cssMaxHeight = Number.parseFloat(style.maxHeight);
      const heightLimit = Number.isFinite(cssMaxHeight) ? cssMaxHeight : Number.POSITIVE_INFINITY;
      const bounds = element.getBoundingClientRect();
      // A hover bridge can extend beyond the surface without adding to its height.
      const contentHeight =
        style.overflowY === "visible"
          ? bounds.height
          : Math.max(
              bounds.height,
              element.scrollHeight + element.offsetHeight - element.clientHeight,
            );
      const height = Math.min(contentHeight, heightLimit);
      // Follow the row vertically, but clear the entire list, including its scrollbar.
      const row = control.getBoundingClientRect();
      const list = parent?.getBoundingClientRect();
      const placed = placePopover(
        list
          ? { top: row.top, bottom: row.bottom, left: list.left - 6, right: list.right + 6 }
          : row,
        { width: bounds.width, height },
        viewport,
        placement,
      );
      element.style.setProperty("--popover-left", `${placed.left}px`);
      // Use the attached bottom edge above an anchor so content grows upward
      // before any ResizeObserver callback has run.
      const useBottomEdge = growFromAnchor && placed.placement === "above";
      element.style.top = useBottomEdge ? "" : `${placed.top}px`;
      element.style.bottom = useBottomEdge
        ? `${viewport.height - placed.top - Math.min(height, placed.maxHeight)}px`
        : "";
      element.style.maxHeight = `${Math.min(heightLimit, placed.maxHeight)}px`;
      if (scrollTop) element.scrollTop = scrollTop;
      element.dataset.placement = placed.placement;
      element.dataset.diagonalSide = placed.diagonalSide ?? "";
      element.style.visibility = "visible";
      if (focused) element.scrollTop += rowOverflow(element, focused);
    };
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(position);
    };
    const onAncestorScroll = (event: Event) => {
      // Only scrolling an ancestor can move the anchor. Leave the menu's own scroll alone.
      if (event.target instanceof Node && event.target.contains(anchor.current)) schedule();
    };
    const close = (returnFocus: boolean) => {
      if (closed) return;
      closed = true;
      // Restore synchronously, before a consumer can unmount or replace the anchor.
      const control = focusAnchor?.current ?? anchor.current;
      if (returnFocus && control?.isConnected) control.focus({ preventScroll: true });
      latest.current.onClose(returnFocus);
    };
    const inside = (event: Event) => {
      const path = event.composedPath();
      return path.includes(element) || (anchor.current !== null && path.includes(anchor.current));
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

    const observer = new ResizeObserver(schedule);
    refreshAnchor.current = () => {
      if (anchor.current !== observedAnchor) position();
    };
    element.style.visibility = "hidden";
    element.showPopover(
      followAnchorTabOrder ? { source: focusAnchor?.current ?? anchor.current } : undefined,
    );
    position();
    if (interactive) {
      document.dispatchEvent(new Event("urd:popover-open"));
      if (latest.current.autoFocus) focusPopover(element, latest.current.initialFocus);
    }
    observer.observe(element);
    if (parent) observer.observe(parent);
    document.addEventListener("pointerdown", outside, true);
    if (closeOnOutsideFocus) document.addEventListener("focusin", outside, true);
    document.addEventListener("keydown", escape, !interactive);
    window.addEventListener("resize", schedule);
    window.addEventListener("scroll", onAncestorScroll, true);
    return () => {
      refreshAnchor.current = null;
      cancelAnimationFrame(frame);
      observer.disconnect();
      document.removeEventListener("pointerdown", outside, true);
      document.removeEventListener("focusin", outside, true);
      document.removeEventListener("keydown", escape, !interactive);
      window.removeEventListener("resize", schedule);
      window.removeEventListener("scroll", onAncestorScroll, true);
      if (element.matches(":popover-open")) element.hidePopover();
    };
  }, [
    anchor,
    focusAnchor,
    closeOnOutsideFocus,
    followAnchorTabOrder,
    growFromAnchor,
    placement,
    role,
  ]);

  // Some consumers replace the control while leaving the surface open and focused.
  useLayoutEffect(() => refreshAnchor.current?.());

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
