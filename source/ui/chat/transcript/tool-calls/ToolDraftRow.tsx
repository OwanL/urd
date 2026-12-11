import type { ComponentChildren } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import type { DraftPreview } from "./ToolDraftPresentation.ts";

export function ToolDraftRow({
  children,
  draftEntryId,
  preview = null,
  continueBatch = false,
  immediateHeader = false,
}: {
  children: ComponentChildren;
  draftEntryId: string;
  preview?: DraftPreview | null;
  continueBatch?: boolean;
  immediateHeader?: boolean;
}) {
  return (
    <div class="tool-call-motion" data-streaming-draft={draftEntryId}>
      <div data-live-height-content style={{ display: "flow-root" }}>
        <div class="tool-call-header" data-live-height-floor={immediateHeader ? "" : undefined}>
          {children}
        </div>
        {preview && <ToolDraftPreview preview={preview} continueBatch={continueBatch} />}
      </div>
    </div>
  );
}

export function ToolDraftPreview({
  preview,
  continueBatch = false,
  className = "",
  hidden = false,
}: {
  preview: DraftPreview;
  continueBatch?: boolean;
  className?: string;
  hidden?: boolean;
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
      class={`tool-row-draft-preview ${className}`}
      data-live-height-preview=""
      data-preview-style={preview.style}
      data-continue-batch={continueBatch}
      aria-hidden={hidden || undefined}
    >
      <div ref={content} class="tool-row-draft-preview-content" data-streaming-field="preview">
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
