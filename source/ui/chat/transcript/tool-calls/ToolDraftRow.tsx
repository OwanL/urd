import type { ComponentChildren } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import type { DraftPreview } from "./ToolDraftPresentation.ts";

export function ToolDraftRow({
  children,
  draftEntryId,
  preview,
  continueBatch,
}: {
  children: ComponentChildren;
  draftEntryId: string;
  preview: DraftPreview | null;
  continueBatch: boolean;
}) {
  return (
    <div data-streaming-draft={draftEntryId}>
      {children}
      {preview && <ToolDraftPreview preview={preview} continueBatch={continueBatch} />}
    </div>
  );
}

function ToolDraftPreview({
  preview,
  continueBatch,
}: {
  preview: DraftPreview;
  continueBatch: boolean;
}) {
  const panel = useRef<HTMLDivElement>(null);
  const content = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    const node = panel.current;
    const body = content.current;
    if (!node || !body) return;
    const measure = () => {
      node.dataset.overflow = String(node.scrollHeight > node.clientHeight);
      node.scrollTop = node.scrollHeight;
    };
    const observer = new ResizeObserver(measure);
    observer.observe(body);
    observer.observe(node);
    measure();
    return () => observer.disconnect();
  }, []);

  return (
    <div
      ref={panel}
      class="tool-row-draft-preview"
      data-preview-style={preview.style}
      data-continue-batch={continueBatch}
    >
      <div ref={content} class="tool-row-draft-preview-content">
        {preview.style === "edit"
          ? preview.parts.map(({ kind, text }, index) => (
              <span key={index} class={`tool-row-draft-${kind}`}>
                {index > 0 ? `\n${text}` : text}
              </span>
            ))
          : preview.text}
      </div>
    </div>
  );
}
