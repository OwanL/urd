import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { sourceOffsetAt, utf8Index } from "../transcript/viewport/SourceGeometry.ts";

interface EditPoint {
  utf8Offset: number;
  y: number;
}

export function editOrigin(row: HTMLElement, click?: MouseEvent) {
  const scroll = row.closest<HTMLElement>("[data-transcript]");
  const port = scroll?.getBoundingClientRect();
  const box = row.getBoundingClientRect();
  const utf8Offset = click && sourceOffsetAt(row, click.clientX, click.clientY);
  return {
    point: click && utf8Offset !== undefined ? { utf8Offset, y: click.clientY } : undefined,
    bubble: row.querySelector(".message-user")?.getBoundingClientRect(),
    scrollTop: scroll?.scrollTop ?? 0,
    // Replace only the visible part of a clipped prompt. Reserving the full
    // height leaves a dead stretch of transcript behind the shorter editor.
    visible:
      port && (box.top < port.top || box.bottom > port.bottom)
        ? Math.min(port.bottom, box.bottom) - Math.max(port.top, box.top)
        : undefined,
  };
}

export function revealEditor(editor: HTMLElement, before: number) {
  const port = editor.closest<HTMLElement>("[data-transcript]");
  if (!port) return;
  const viewport = port.getBoundingClientRect();
  const bounds = editor.getBoundingClientRect();
  const delta = Math.min(bounds.top - viewport.top, Math.max(0, bounds.bottom - viewport.bottom));
  if (delta) port.scrollTop += Math.sign(delta) * Math.ceil(Math.abs(delta));
  if (port.scrollTop !== before) return { port, before, after: port.scrollTop };
}

export function focusEditText(input: HTMLTextAreaElement, point?: EditPoint) {
  const caret = point ? utf8Index(input.value, point.utf8Offset) : input.value.length;
  input.focus({ preventScroll: true });
  input.setSelectionRange(caret, caret);
  if (input.scrollHeight <= input.clientHeight) return;
  if (!point) {
    input.scrollTop = input.scrollHeight;
    return;
  }
  // Measure the prefix at the final wrapping width. Counting newlines alone
  // loses the clicked line as soon as a paragraph wraps in the editor.
  const prefix = document.createElement("textarea");
  prefix.className = "message-editor-measure";
  prefix.style.width = `${input.clientWidth}px`;
  prefix.value = input.value.slice(0, caret);
  input.after(prefix);
  const line = parseFloat(getComputedStyle(input).lineHeight);
  const y = point.y - input.getBoundingClientRect().top;
  input.scrollTop =
    prefix.scrollHeight - Math.max(line, Math.min(input.clientHeight, y + line / 2));
  prefix.remove();
}

// Keep the right edge fixed. Text lays out once at the destination width rather
// than wrapping on every frame as the bubble opens.
export function resizeBubble(
  bubble: HTMLElement,
  from: DOMRect,
  { input, fullyVisible }: { input?: HTMLTextAreaElement; fullyVisible?: boolean },
) {
  if (!from.width || prefersReducedMotion()) return;
  const to = bubble.getBoundingClientRect();
  if (!to.width) return;
  const timing = { duration: 180, easing: "cubic-bezier(0.25, 0.05, 0.2, 1)" };
  const field = input?.getBoundingClientRect();
  const initialTrayHeight =
    bubble.querySelector<HTMLElement>(".draft-image-previews")?.getBoundingClientRect().height ?? 0;
  bubble.animate(
    { width: [`${from.width}px`, `${to.width}px`], overflow: ["clip", "clip"] },
    timing,
  );
  if (input && field) {
    const width = `${field.width}px`;
    input.animate({ minWidth: [width, width] }, timing);
    // Let the bottom edge clear the buttons before fading them in.
    bubble
      .querySelector(".message-editor-actions")
      ?.animate(
        { opacity: to.height > from.height ? [0, 0, 1] : [0, 1] },
        { duration: timing.duration },
      );
  }
  // Collapse attachments too, but never animate the hidden portion of a clipped prompt.
  const growth = input ? to.height - from.height : from.height - to.height;
  if (growth <= 0 || (growth > 80 && !fullyVisible)) return;
  const resize = bubble.animate({ height: [`${from.height}px`, `${to.height}px`] }, timing);
  if (!input || !field) return;
  const lock = input.animate({ minHeight: [`${field.height}px`, `${field.height}px`] }, timing);
  const unlock = () => {
    resize.cancel();
    lock.cancel();
  };
  input.addEventListener("input", unlock, { once: true });
  resize.onfinish = () => input.removeEventListener("input", unlock);
  return () => {
    if (resize.playState !== "running" && resize.playState !== "paused") return;
    const tray = bubble.querySelector<HTMLElement>(".draft-image-previews");
    if (!tray || tray.getBoundingClientRect().height <= initialTrayHeight) return;
    const currentHeight = bubble.getBoundingClientRect().height;
    resize.cancel();
    lock.cancel();
    input.removeEventListener("input", unlock);
    const targetHeight = bubble.getBoundingClientRect().height;
    const trayGrowth = Math.max(0, targetHeight - to.height);
    if (targetHeight <= currentHeight) return;
    if (!trayGrowth) {
      bubble.animate({ height: [`${currentHeight}px`, `${targetHeight}px`] }, timing);
      return;
    }
    // The tray accounts for new image room. A negative action margin absorbs
    // any unfinished opening so the field/buttons keep their original positions.
    const openingGap = Math.max(0, targetHeight - currentHeight - trayGrowth);
    tray.animate(
      [
        {
          marginBlockStart: `${-trayGrowth}px`,
          clipPath: `inset(${trayGrowth}px 0 0 0)`,
          opacity: 0,
        },
        { marginBlockStart: "0px", clipPath: "inset(0 0 0 0)", opacity: 1 },
      ],
      timing,
    );
    if (openingGap > 0)
      bubble
        .querySelector<HTMLElement>(".message-editor-actions")
        ?.animate([{ marginBlockEnd: `${-openingGap}px` }, { marginBlockEnd: "0px" }], timing);
  };
}
