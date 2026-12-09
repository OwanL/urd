import { Fragment, type RefObject } from "preact";
import type { ToolInspectionPresentation } from "./ToolInspectionPresentation.ts";

interface Props {
  presentation: ToolInspectionPresentation;
  outputRow: RefObject<HTMLDivElement | null>;
  outputRoot: RefObject<HTMLPreElement | null>;
}

export function ToolInspectionArtifacts({ presentation: p, outputRow, outputRoot }: Props) {
  const exactEditCounts =
    p.kind === "edit" && p.changes.every((c) => c.added !== null && c.removed !== null);
  const output = (
    <div class="tool-inspection-output" ref={outputRow} data-live-height-output>
      <pre ref={outputRoot} class={p.danger ? "is-danger" : ""}>
        {p.output ?? p.outputPlaceholder}
      </pre>
    </div>
  );
  return (
    <div class="tool-inspection-artifact">
      {p.kind === "command" && (
        <>
          <div class="tool-artifact-label">
            <span class="tool-artifact-command">$ {p.command}</span>
            <span>
              {p.timeout !== null && p.timeout !== 120 ? `timeout ${p.timeout}s` : ""}{" "}
              {p.badge && <span class="is-danger">{p.badge}</span>}
            </span>
          </div>
          {output}
        </>
      )}
      {p.kind === "read" && (
        <>
          <div class="tool-artifact-label">
            <span>{p.path}</span>
            <span>{p.range}</span>
          </div>
          {p.lines.length > 0 && <Lines lines={p.lines} omitted={p.omitted} />}
          {(p.danger || p.output === null || !p.lines.length) && output}
        </>
      )}
      {p.kind === "write" && (
        <>
          <div class="tool-artifact-label">
            <span>{p.path}</span>
            <span>
              {p.lineCount} lines · {p.size}
            </span>
          </div>
          <Lines lines={p.lines} omitted={p.omitted} />
          {(p.danger || p.output === null) && output}
        </>
      )}
      {p.kind === "edit" && (
        <>
          <div class="tool-artifact-label">
            <span>{p.path}</span>
            <span>
              {p.changes.length > 1 && `${p.changes.length} edits${exactEditCounts ? " · " : ""}`}
              {exactEditCounts && (
                <>
                  <span class="is-added">
                    +{p.changes.reduce((sum, c) => sum + (c.added ?? 0), 0)}
                  </span>{" "}
                  <span class="is-danger">
                    −{p.changes.reduce((sum, c) => sum + (c.removed ?? 0), 0)}
                  </span>
                </>
              )}
            </span>
          </div>
          {p.changes
            .filter((change) => change.lines.length > 0)
            .map((change, i) => (
              <div class="tool-artifact-code" key={i}>
                {change.lines.map((line, j) => (
                  <div class={`tool-artifact-line is-${line.kind}`} key={j}>
                    <span class="tool-artifact-sign" aria-hidden="true">
                      {line.kind === "added" ? "+" : line.kind === "removed" ? "−" : " "}
                    </span>
                    <span>{line.text}</span>
                  </div>
                ))}
              </div>
            ))}
          {p.changes.some((change) => change.omitted > 0) && (
            <div class="tool-artifact-omitted">
              … {p.changes.reduce((sum, change) => sum + change.omitted, 0)} more lines
            </div>
          )}
          {(p.danger || p.output === null) && output}
        </>
      )}
      {p.kind === "web_search" && (
        <>
          <div class="tool-artifact-label">
            <span>{p.query}</span>
            <span>{p.results.length + p.omitted} results</span>
          </div>
          <div class="tool-artifact-results">
            {p.results.map((result, i) => (
              <div class="tool-artifact-result" key={i}>
                <div>{result.title}</div>
                <small>{result.hostname}</small>
                <p>{result.snippet}</p>
              </div>
            ))}
            {p.omitted > 0 && <div class="tool-artifact-omitted">+{p.omitted} more</div>}
          </div>
          {(p.danger || p.output === null || !p.results.length) && output}
        </>
      )}
      {p.kind === "web_read" && (
        <>
          <div class="tool-artifact-label">
            <span>{p.title || p.url}</span>
            <span>{p.finalUrl || p.url}</span>
          </div>
          {p.excerpt && <div class="tool-artifact-excerpt">{p.excerpt}</div>}
          {(p.danger || p.output === null || !p.excerpt) && output}
        </>
      )}
      {p.kind === "browser" && (
        <>
          <div class="tool-artifact-label">
            <span>{p.action}</span>
            <span>{p.args.map(({ key, value }) => `${key}: ${value}`).join(" · ")}</span>
          </div>
          {output}
        </>
      )}
      {p.kind === "generic" && (
        <>
          {p.rows && (
            <div class="tool-artifact-kv">
              {p.rows.map(({ key, value }, i) => (
                <Fragment key={i}>
                  <span>{key}</span>
                  <span>{value}</span>
                </Fragment>
              ))}
            </div>
          )}
          {!p.rows && p.rawInput && <pre class="tool-artifact-input">{p.rawInput}</pre>}
          {output}
        </>
      )}
    </div>
  );
}

function Lines({ lines, omitted }: { lines: { number: number; text: string }[]; omitted: number }) {
  return (
    <div class="tool-artifact-code">
      {lines.map((line, i) => (
        <div class="tool-artifact-line" key={i}>
          <span class="tool-artifact-number">{line.number}</span>
          <span>{line.text}</span>
        </div>
      ))}
      {omitted > 0 && <div class="tool-artifact-omitted">… {omitted} more lines</div>}
    </div>
  );
}
