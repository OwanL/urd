import { Fragment, type RefObject } from "preact";
import type { TranscriptMarkdown } from "../../../sessions/transcript/TranscriptProtocol.ts";
import type { ToolCallTranscript } from "../../../sessions/transcript/Messages.ts";
import { QuestionMarkdown } from "../../ask-user/QuestionMarkdown.tsx";
import { MarkdownContent } from "../TranscriptMarkdown.tsx";
import type { ToolInspectionPresentation } from "./ToolInspectionPresentation.ts";

interface Props {
  presentation: ToolInspectionPresentation;
  outputRow: RefObject<HTMLDivElement | null>;
  outputRoot: RefObject<HTMLElement | null>;
  outputMarkdown?: readonly TranscriptMarkdown[] | null;
  askUserMarkdown?: ToolCallTranscript["askUserMarkdown"];
  raw: boolean;
}

export function ToolInspectionArtifacts({
  presentation: p,
  outputRow,
  outputRoot,
  outputMarkdown,
  askUserMarkdown,
  raw,
}: Props) {
  const exactEditCounts =
    p.kind === "edit" && p.changes.every((c) => c.added !== null && c.removed !== null);
  const proseOutput = p.kind === "ask_user" || p.kind === "agent";
  const outputEmpty = p.output === "";
  const outputMuted = p.output === null || outputEmpty;
  const outputText = outputEmpty ? "(no output)" : (p.output ?? p.outputPlaceholder);
  const outputClass = [
    p.danger ? "is-danger" : "",
    proseOutput ? "is-prose" : "",
    outputMuted && !p.danger ? "is-muted" : "",
  ]
    .filter(Boolean)
    .join(" ");
  const showMarkdown = p.kind === "agent" && !raw && Boolean(outputMarkdown?.length);
  const output = (
    <div class="tool-inspection-output" ref={outputRow} data-live-height-output>
      {showMarkdown ? (
        <div
          ref={(node) => {
            outputRoot.current = node;
          }}
          class={`${outputClass} tool-inspection-markdown`}
        >
          {outputMarkdown!.map((markdown, index) => (
            <MarkdownContent key={index} markdown={markdown} renderImage={() => null} />
          ))}
        </div>
      ) : (
        <pre
          ref={(node) => {
            outputRoot.current = node;
          }}
          class={outputClass}
        >
          {outputText}
        </pre>
      )}
    </div>
  );
  return (
    <div class="tool-inspection-artifact">
      {p.kind === "command" && (
        <>
          {p.workdir && (
            <div class="tool-artifact-label">
              <span class="tool-artifact-command">workdir: {p.workdir}</span>
            </div>
          )}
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
          {p.warning && (
            <p class="tool-artifact-warning" role="status">
              {p.warning}
            </p>
          )}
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
      {p.kind === "ask_user" && (
        <>
          <div class="tool-artifact-question">
            <QuestionMarkdown text={p.question} blocks={askUserMarkdown?.question} />
          </div>
          {p.context && (
            <div class="tool-artifact-context">
              <QuestionMarkdown text={p.context} blocks={askUserMarkdown?.context} />
            </div>
          )}
          {p.choices.length > 0 && (
            <div class="tool-artifact-choices">
              {p.choices.map((choice, i) => (
                <span
                  class={
                    p.output !== null && p.output.trim() === choice.trim()
                      ? "tool-artifact-choice is-selected"
                      : "tool-artifact-choice"
                  }
                  key={i}
                >
                  <QuestionMarkdown text={choice} blocks={askUserMarkdown?.choices[i]} inline />
                </span>
              ))}
            </div>
          )}
          {output}
        </>
      )}
      {p.kind === "agent" && (
        <>
          {(p.heading || p.tag) && (
            <div class="tool-artifact-label">
              <span>{p.heading ?? ""}</span>
              {p.tag && <span class="tool-artifact-tag">{p.tag}</span>}
            </div>
          )}
          {p.prompt && <div class="tool-artifact-prompt">{p.prompt}</div>}
          {output}
        </>
      )}
      {p.kind === "generic" && (
        <>
          {p.rows && p.rows.length > 0 && (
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
