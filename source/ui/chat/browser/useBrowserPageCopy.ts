import { useCallback, useRef, useState } from "preact/hooks";
import { maxBrowserCopyRequestId, type BrowserCopyReply } from "./BrowserPage.ts";
import type { BrowserPageStream } from "./BrowserPageStream.ts";

const replyTimeoutMs = 5000;

interface CopyRequest {
  id: number;
  finish(text: string | null): void;
}

async function writeClipboard(text: Promise<string | null>): Promise<boolean> {
  if (typeof ClipboardItem !== "function" || !navigator.clipboard?.write) return false;
  // Reserve the clipboard write during the key gesture. Rejecting a missing
  // selection leaves the previous clipboard contents alone.
  const content = text.then((value) => {
    if (!value) throw new DOMException("No current selection.", "AbortError");
    return new Blob([value], { type: "text/plain" });
  });
  void content.catch(() => {}); // The browser may reject before consuming the item.
  try {
    await navigator.clipboard.write([new ClipboardItem({ "text/plain": content })]);
    return true;
  } catch {
    return false;
  }
}

export function copyWithGesture(text: string): boolean {
  let populated = false;
  const supplyText = (event: ClipboardEvent) => {
    if (!event.clipboardData) return;
    event.clipboardData.setData("text/plain", text);
    event.preventDefault();
    populated = true;
  };
  // HTTP LAN and restricted embeds may not expose ClipboardItem. Supply the
  // text during the browser's copy event without replacing the active input.
  document.addEventListener("copy", supplyText, { capture: true, once: true });
  try {
    return document.execCommand("copy") && populated;
  } catch {
    return false;
  } finally {
    document.removeEventListener("copy", supplyText, true);
  }
}

export function useBrowserPageCopy() {
  const lastId = useRef(0);
  const pending = useRef<CopyRequest | null>(null);
  const [manualText, setManualText] = useState<string | null>(null);

  const cancelCopy = useCallback(() => {
    const previous = pending.current;
    pending.current = null;
    previous?.finish(null);
  }, []);

  const clearCopy = useCallback(() => {
    cancelCopy();
    setManualText(null);
  }, [cancelCopy]);

  const receiveCopy = useCallback(({ requestId, text }: BrowserCopyReply) => {
    const current = pending.current;
    if (current?.id === requestId) current.finish(text);
  }, []);

  const requestCopy = async (stream: BrowserPageStream, input: HTMLTextAreaElement) => {
    clearCopy();
    const id = (lastId.current % maxBrowserCopyRequestId) + 1;
    lastId.current = id;
    let finish!: CopyRequest["finish"];
    const reply = new Promise<string | null>((resolve) => {
      const timeout = setTimeout(() => resolve(null), replyTimeoutMs);
      finish = (text) => {
        clearTimeout(timeout);
        resolve(text);
      };
    });
    const current = { id, finish };
    pending.current = current;
    const write = writeClipboard(reply.then((text) => (pending.current === current ? text : null)));
    if (!stream.send({ type: "copy", requestId: id })) finish(null);

    const text = await reply;
    if (pending.current !== current) return;
    if (!text) {
      pending.current = null;
      return;
    }
    const written = await write;
    if (pending.current !== current) return;
    pending.current = null;
    if (written) return;
    if (
      document.activeElement === input &&
      navigator.userActivation?.isActive !== false &&
      copyWithGesture(text)
    )
      return;
    setManualText(text);
  };

  return { manualText, requestCopy, clearCopy, cancelCopy, receiveCopy };
}
