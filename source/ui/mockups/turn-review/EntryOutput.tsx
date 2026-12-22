import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { entryAt, outputLine } from "./Trace.ts";
import "./output.css";

const linesPerPage = 80;
const format = (n: number) => n.toLocaleString("en-US");

export function EntryOutput({
  index,
  initialLine,
  onLineChange,
  onBack,
}: {
  index: number;
  initialLine: number;
  onLineChange: (line: number) => void;
  onBack: () => void;
}) {
  const backRef = useRef<HTMLButtonElement>(null);
  const content = useRef<HTMLDivElement>(null);
  const [cursor, setCursor] = useState(initialLine);
  const [requestedLine, setRequestedLine] = useState("");
  const entry = entryAt(index);
  const lineCount = entry.lineCount;
  const pageCount = Math.ceil(lineCount / linesPerPage);
  const page = Math.floor(cursor / linesPerPage);
  const firstLine = page * linesPerPage;
  const endLine = Math.min(firstLine + linesPerPage, lineCount);

  useLayoutEffect(() => {
    backRef.current?.focus({ preventScroll: true });
  }, []);

  function revealLine(line: number) {
    const node = content.current;
    const row = node?.children[line % linesPerPage];
    if (node && row)
      node.scrollTop += row.getBoundingClientRect().top - node.getBoundingClientRect().top;
  }
  useLayoutEffect(() => revealLine(cursor), [cursor]);

  function goTo(line: number) {
    onLineChange(line);
    if (line === cursor) revealLine(line);
    else setCursor(line);
  }

  function jumpToLine(event: Event) {
    event.preventDefault();
    const line = Number(requestedLine);
    if (!Number.isInteger(line) || line < 1 || line > lineCount) return;
    goTo(line - 1);
  }

  return (
    <section class="entry-output" aria-label={`Output for entry ${index + 1}`}>
      <header class="entry-output-header">
        <button ref={backRef} class="entry-output-back" type="button" onClick={onBack}>
          Back
        </button>
        <h3>
          {entry.title} <span>· Entry {index + 1}</span>
        </h3>
      </header>

      <div class="entry-output-controls">
        <span class="entry-output-range" aria-live="polite">
          {lineCount === 0
            ? "No lines"
            : `Lines ${format(firstLine + 1)}–${format(endLine)} of ${format(lineCount)}`}
        </span>
        {pageCount > 1 && (
          <>
            <nav class="entry-output-pages" aria-label="Output lines">
              <button
                type="button"
                aria-label="First lines"
                disabled={page === 0}
                onClick={() => goTo(0)}
              >
                First
              </button>
              <button
                type="button"
                aria-label="Previous lines"
                disabled={page === 0}
                onClick={() => goTo((page - 1) * linesPerPage)}
              >
                Previous
              </button>
              <button
                type="button"
                aria-label="Next lines"
                disabled={page >= pageCount - 1}
                onClick={() => goTo((page + 1) * linesPerPage)}
              >
                Next
              </button>
              <button
                type="button"
                aria-label="Last lines"
                disabled={cursor === lineCount - 1}
                onClick={() => goTo(lineCount - 1)}
              >
                Last
              </button>
            </nav>
            <form class="entry-output-jump" onSubmit={jumpToLine}>
              <label htmlFor="entry-output-line">Line</label>
              <input
                id="entry-output-line"
                aria-label="Jump to line"
                type="number"
                min="1"
                max={lineCount}
                value={requestedLine}
                onInput={(event) =>
                  setRequestedLine((event.currentTarget as HTMLInputElement).value)
                }
              />
              <button type="submit">Go</button>
            </form>
          </>
        )}
      </div>

      <div
        class="entry-output-content"
        ref={content}
        aria-label="Raw output"
        role="region"
        tabIndex={0}
      >
        {Array.from({ length: endLine - firstLine }, (_, offset) => {
          const lineNumber = firstLine + offset;
          return (
            <div class="entry-output-line" key={lineNumber}>
              <span class="entry-output-number" aria-hidden="true">
                {lineNumber + 1}
              </span>
              <pre>{outputLine(index, lineNumber)}</pre>
            </div>
          );
        })}
      </div>
    </section>
  );
}
