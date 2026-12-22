import { useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { Icon, type IconName } from "../../src/controls/Icon.tsx";
import { EntryOutput } from "./EntryOutput.tsx";
import { ENTRY_COUNT, entryAt } from "./Trace.ts";
import "./entries.css";

const format = (n: number) => n.toLocaleString("en-US");
const kindIcons: Record<ReturnType<typeof entryAt>["kind"], IconName> = {
  read: "file-read",
  search: "search",
  command: "terminal",
  note: "book-open",
};

// Only navigation survives closing the inspector, not the result set or output rows.
export type LogPosition = {
  query?: string;
  failuresOnly?: boolean;
  page?: number;
  selected?: number | null;
  line?: number;
};

export function EntryBrowser({
  start = 0,
  count = ENTRY_COUNT,
  initialIndex = start,
  searchable = false,
  position,
}: {
  start?: number;
  count?: number;
  initialIndex?: number;
  searchable?: boolean;
  position?: LogPosition;
}) {
  const pageSize = searchable ? 24 : 6;
  const first = start;
  const end = start + count;
  const [query, setQuery] = useState(position?.query ?? "");
  const [failuresOnly, setFailuresOnly] = useState(position?.failuresOnly ?? false);
  const [page, setPage] = useState(
    () => position?.page ?? Math.floor((initialIndex - first) / pageSize),
  );
  const [selected, setSelected] = useState<number | null>(position?.selected ?? null);
  useLayoutEffect(() => {
    if (position) Object.assign(position, { query, failuresOnly, page, selected });
  }, [position, query, failuresOnly, page, selected]);
  const rowRefs = useRef(new Map<number, HTMLButtonElement>());
  const list = useRef<HTMLDivElement>(null);
  const reveal = useRef<number | null>(initialIndex);
  const returnFocus = useRef(false);

  const matches = useMemo(() => {
    const term = searchable ? query.trim().toLowerCase() : "";
    if (!term && !failuresOnly) return null;
    const result: number[] = [];
    for (let index = first; index < end; index++) {
      const entry = entryAt(index);
      if (failuresOnly && !entry.failed) continue;
      const byNumber = `#${index + 1}` === term;
      if (term && !entry.title.toLowerCase().includes(term) && !byNumber) continue;
      result.push(index);
    }
    return result;
  }, [first, end, query, failuresOnly, searchable]);

  const total = matches?.length ?? count;
  const pageCount = Math.max(1, Math.ceil(total / pageSize));
  const currentPage = Math.min(page, pageCount - 1);
  const offset = currentPage * pageSize;
  const visible =
    matches?.slice(offset, offset + pageSize) ??
    Array.from({ length: Math.min(pageSize, total - offset) }, (_, i) => first + offset + i);

  useLayoutEffect(() => {
    const node = list.current;
    if (selected !== null || !node) return;
    node.scrollTop = 0;
    const row = reveal.current === null ? undefined : rowRefs.current.get(reveal.current);
    if (row) {
      node.scrollTop = Math.max(
        0,
        row.getBoundingClientRect().bottom - node.getBoundingClientRect().bottom + 2,
      );
      if (returnFocus.current) row.focus({ preventScroll: true });
    }
    reveal.current = null;
    returnFocus.current = false;
  }, [selected, currentPage, query, failuresOnly]);

  if (selected !== null) {
    return (
      <EntryOutput
        index={selected}
        initialLine={position?.line ?? 0}
        onLineChange={(line) => {
          if (position) position.line = line;
        }}
        onBack={() => {
          reveal.current = selected;
          returnFocus.current = true;
          setSelected(null);
        }}
      />
    );
  }

  return (
    <section class="entry-browser" aria-label="Work entries">
      {searchable && (
        <div class="entry-browser-filters">
          <input
            type="search"
            aria-label="Search entries"
            placeholder="Search title or #number"
            value={query}
            onInput={(event) => {
              setQuery(event.currentTarget.value);
              setPage(0);
            }}
          />
          <label class="entry-browser-failures">
            <input
              type="checkbox"
              checked={failuresOnly}
              onChange={(event) => {
                setFailuresOnly(event.currentTarget.checked);
                setPage(0);
              }}
            />
            Failures only
          </label>
        </div>
      )}
      <div class="entry-browser-list" ref={list}>
        {visible.length === 0 ? (
          <p class="entry-browser-empty">No entries found.</p>
        ) : (
          <ul>
            {visible.map((index) => {
              const entry = entryAt(index);
              return (
                <li key={index}>
                  <button
                    type="button"
                    class="entry-browser-row"
                    ref={(element) => {
                      if (element) rowRefs.current.set(index, element);
                      else rowRefs.current.delete(index);
                    }}
                    onClick={() => {
                      if (position) position.line = 0;
                      setSelected(index);
                    }}
                  >
                    <span class="entry-browser-number">#{index + 1}</span>
                    <Icon name={kindIcons[entry.kind]} />
                    <span class="entry-browser-title">{entry.title}</span>
                    {entry.failed && <span class="entry-browser-failed">Failed</span>}
                    <span class="entry-browser-lines">
                      {format(entry.lineCount)} {entry.lineCount === 1 ? "line" : "lines"}
                    </span>
                  </button>
                </li>
              );
            })}
          </ul>
        )}
      </div>
      <nav class="entry-browser-pagination" aria-label="Entry pages">
        <span class="entry-browser-range" aria-live="polite">
          {total === 0
            ? "0 entries"
            : `${format(offset + 1)}–${format(offset + visible.length)} of ${format(total)}`}
        </span>
        <div class="entry-browser-page-buttons">
          <button
            type="button"
            aria-label="First page"
            disabled={currentPage === 0}
            onClick={() => setPage(0)}
          >
            «
          </button>
          <button
            type="button"
            aria-label="Previous page"
            disabled={currentPage === 0}
            onClick={() => setPage(currentPage - 1)}
          >
            ‹
          </button>

          <button
            type="button"
            aria-label="Next page"
            disabled={currentPage === pageCount - 1}
            onClick={() => setPage(currentPage + 1)}
          >
            ›
          </button>
          <button
            type="button"
            aria-label="Last page"
            disabled={currentPage === pageCount - 1}
            onClick={() => setPage(pageCount - 1)}
          >
            »
          </button>
        </div>
      </nav>
    </section>
  );
}
