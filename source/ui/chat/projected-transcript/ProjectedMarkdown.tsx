import { createElement, type ComponentChildren } from "preact";
import { memo } from "preact/compat";
import { safeMarkdownLink } from "../../markdown-rendering/MarkdownLinkPolicy.ts";
import { isMarkdownImageKey } from "../../markdown-rendering/MarkdownRenderModel.ts";
import type {
  ProjectedMarkdownText,
  ProjectedTranscriptMarkdown,
} from "../../sessions/transcript/ProjectedTranscriptProtocol.ts";
import { projectedMarkdownValue, type ProjectedMarkdownValues } from "./ProjectedMarkdownModel.ts";
import "../../markdown-rendering/markdown-renderer.css";
import "./projected-markdown.css";

function renderProjectedMarkdown({
  markdown,
  values,
  renderImage,
}: {
  markdown: ProjectedTranscriptMarkdown;
  values: ProjectedMarkdownValues;
  renderImage: (key: string | undefined, alt: string, canOpen: boolean) => ComponentChildren;
}) {
  const children = new Map<number, number[]>();
  const pieces = new Map<number, number[]>();
  markdown.contexts.forEach((context, index) => {
    const parent = context.parent ?? 0;
    const list = children.get(parent) ?? [];
    list.push(index + 1);
    children.set(parent, list);
  });
  markdown.text.forEach((piece, index) => {
    const list = pieces.get(piece.context) ?? [];
    list.push(index);
    pieces.set(piece.context, list);
  });
  const context = (id: number) => markdown.contexts[id - 1]!;
  const flag = (id: number, name: string) =>
    (context(id).flags ?? "").split(/,\s*/u).includes(name);
  const value = (id: number, kind: Parameters<typeof projectedMarkdownValue>[3]) =>
    projectedMarkdownValue(values, markdown, id, kind);
  const attrs = (piece: ProjectedMarkdownText) => ({
    "data-projected-source-start": piece.source.start,
    "data-projected-source-end": piece.source.end,
    "data-projected-source-mapping":
      piece.mapping && piece.mapping !== "exact" ? "containing" : "exact",
    "data-text-kind": piece.kind,
  });
  const pieceNode = (index: number): ComponentChildren => {
    const piece = markdown.text[index]!;
    if (piece.kind === "hardBreak") return <br key={`p${index}`} {...attrs(piece)} />;
    if (piece.kind === "thematicBreak") return <hr key={`p${index}`} {...attrs(piece)} />;
    return (
      <span key={`p${index}`} {...attrs(piece)}>
        {piece.text}
      </span>
    );
  };
  function contents(id: number): ComponentChildren {
    const entries = [
      ...(children.get(id) ?? []).map((child) => ({
        at: context(child).textStart ?? 0,
        order: child,
        node: node(child),
      })),
      ...(pieces.get(id) ?? []).map((piece) => ({
        at: piece,
        order: Number.MAX_SAFE_INTEGER,
        node: pieceNode(piece),
      })),
    ];
    return entries.sort((a, b) => a.at - b.at || a.order - b.order).map((entry) => entry.node);
  }
  function node(id: number): ComponentChildren {
    const c = context(id);
    const attributes = {
      key: id,
      "data-kind": c.kind,
      "data-continues-before": flag(id, "continuesBefore"),
      "data-continues-after": flag(id, "continuesAfter"),
    };
    const content = () => contents(id);
    switch (c.kind) {
      case "document":
        return <div {...attributes}>{content()}</div>;
      case "paragraph":
        return <p {...attributes}>{content()}</p>;
      case "heading":
        return createElement(`h${Math.min(6, Math.max(1, c.detail ?? 1))}`, attributes, content());
      case "quote":
        return <blockquote {...attributes}>{content()}</blockquote>;
      case "list":
        return flag(id, "ordered") ? (
          <ol {...attributes} start={c.detail ?? 0} data-loose={flag(id, "loose")}>
            {content()}
          </ol>
        ) : (
          <ul {...attributes} data-loose={flag(id, "loose")}>
            {content()}
          </ul>
        );
      case "item": {
        const parent = c.parent ? context(c.parent) : undefined;
        return (
          <li
            {...attributes}
            value={
              parent && flag(c.parent!, "ordered")
                ? (parent.detail ?? 0) + (c.position ?? 0)
                : undefined
            }
          >
            {content()}
          </li>
        );
      }
      case "code":
        return (
          <pre {...attributes} tabIndex={0} aria-label="Code">
            <code data-language={value(id, "language")}>{content()}</code>
          </pre>
        );
      case "codeLine":
        return <span {...attributes}>{content()}</span>;
      case "inlineCode":
        return <code {...attributes}>{content()}</code>;
      case "emphasis":
        return <em {...attributes}>{content()}</em>;
      case "strong":
        return <strong {...attributes}>{content()}</strong>;
      case "link": {
        const href = safeMarkdownLink(value(id, "destination"));
        return href === undefined ? (
          <span {...attributes}>{content()}</span>
        ) : (
          <a {...attributes} href={href} title={value(id, "title")}>
            {content()}
          </a>
        );
      }
      case "image": {
        const indexes = pieces.get(id) ?? [];
        const alt = indexes.map((index) => markdown.text[index]!.text).join("");
        let parent = c.parent ?? 0;
        let canOpen = true;
        while (parent) {
          if (context(parent).kind === "link") canOpen = false;
          parent = context(parent).parent ?? 0;
        }
        return (
          <span {...attributes}>
            <span className="projected-markdown-image-alt" aria-hidden="true">
              {indexes.map(pieceNode)}
            </span>
            {renderImage(
              isMarkdownImageKey(value(id, "imageKey")) ? value(id, "imageKey") : undefined,
              alt,
              canOpen,
            )}
          </span>
        );
      }
      case "thematicBreak":
        return <div {...attributes}>{content()}</div>;
      case "html":
        return <div {...attributes}>{content()}</div>;
      case "table": {
        const columns = Math.max(1, c.detail ?? 1);
        return (
          <div className="markdown-renderer-table" tabIndex={0} role="region" aria-label="Table">
            <table {...attributes}>
              <colgroup>
                {Array.from({ length: columns }, (_, i) => (
                  <col key={i} style={{ width: `${100 / columns}%` }} />
                ))}
              </colgroup>
              <tbody>{content()}</tbody>
            </table>
          </div>
        );
      }
      case "row": {
        const table = c.parent ? context(c.parent) : undefined;
        const columns = Math.max(1, table?.detail ?? 1);
        const cells = children.get(id) ?? [];
        const byPosition = new Map(cells.map((child) => [context(child).position ?? 0, child]));
        return (
          <tr {...attributes}>
            {Array.from({ length: columns }, (_, i) => {
              const child = byPosition.get(i);
              return child === undefined ? (
                <td key={`empty${i}`} aria-hidden="true" />
              ) : (
                node(child)
              );
            })}
          </tr>
        );
      }
      case "cell": {
        const alignment = [undefined, "left", "center", "right"][c.detail ?? 0] as
          | "left"
          | "center"
          | "right"
          | undefined;
        const style = alignment ? { textAlign: alignment } : undefined;
        return flag(id, "header") ? (
          <th {...attributes} scope="col" style={style}>
            {content()}
          </th>
        ) : (
          <td {...attributes} style={style}>
            {content()}
          </td>
        );
      }
    }
  }
  return <div className="markdown-renderer projected-markdown">{contents(0)}</div>;
}

export const ProjectedMarkdown = memo(
  renderProjectedMarkdown,
  (prior, next) =>
    prior.markdown === next.markdown &&
    prior.values === next.values &&
    // Plain markup can be promoted from staging without rebuilding its tree. Images
    // must still receive the live scrollport and activation state through renderImage.
    (prior.renderImage === next.renderImage ||
      !next.markdown.contexts.some(({ kind }) => kind === "image")),
);
