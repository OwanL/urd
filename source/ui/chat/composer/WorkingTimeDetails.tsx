import type { ComponentChildren } from "preact";
import { useEffect, useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Popover } from "../../controls/Popover.tsx";
import { placePopover } from "../../controls/PopoverGeometry.ts";
import type { SessionWorkingTime, WorkingTimeCategory } from "../../sessions/SessionSnapshot.ts";
import {
  formatWorkingTimeDetail,
  formatWorkingTimeRow,
  workingTimeGroups,
} from "./WorkingTimePresentation.ts";
import type { WorkingTimeRow } from "./WorkingTimePresentation.ts";

const detailWidth = 249;
const detailShades = ["#aaa", "#858585", "#696969", "#535353", "#414141"];

interface Selection {
  key: WorkingTimeCategory;
  pinned: boolean;
}

function TimeDistribution({ rows }: { rows: readonly (WorkingTimeRow & { shade: string })[] }) {
  if (!rows.length) return null;
  return (
    <div class="working-time-strip" aria-hidden="true">
      {rows.map(({ key, shade, milliseconds }) => (
        <span key={key} style={{ flexGrow: milliseconds, backgroundColor: shade }} />
      ))}
    </div>
  );
}

function TimeHeading({
  title,
  value,
  children,
}: {
  title: string;
  value: string;
  children?: ComponentChildren;
}) {
  return (
    <header class="working-time-heading">
      {children}
      <h2>{title}</h2>
      <span>{value}</span>
    </header>
  );
}

export function WorkingTimeDetails({
  time,
  value,
  total,
  fenced,
  incomplete,
}: {
  time: SessionWorkingTime;
  value: string;
  total: number;
  fenced: boolean;
  incomplete: boolean;
}) {
  const id = useId();
  const [selection, setSelection] = useState<Selection | null>(null);
  const shell = useRef<HTMLDivElement>(null);
  const anchor = useRef<HTMLElement | null>(null);
  const hoverTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const focusOnReturn = useRef<WorkingTimeCategory | null>(null);
  const suppressFocus = useRef(false);
  const groups = workingTimeGroups(time, total, !fenced);
  const selected = groups.find(
    (group) => group.key === selection?.key && (group.parts.length > 0 || group.note),
  );
  const disappearingDetailHasFocus =
    !selected &&
    Boolean(selection && document.getElementById(id)?.contains(document.activeElement));

  useEffect(() => () => clearTimeout(hoverTimer.current), []);
  useLayoutEffect(() => {
    if (selected) return;
    if (selection) {
      if (disappearingDetailHasFocus) focusOnReturn.current = selection.key;
      setSelection(null);
    }
    if (!focusOnReturn.current) return;
    const row = document.getElementById(`${id}-${focusOnReturn.current}`) ?? anchor.current;
    focusOnReturn.current = null;
    suppressFocus.current = true;
    row?.focus({ preventScroll: true });
    suppressFocus.current = false;
  }, [id, selected, selection, disappearingDetailHasFocus]);

  function closeDetail(restoreFocus: boolean) {
    clearTimeout(hoverTimer.current);
    if (restoreFocus && selected) focusOnReturn.current = selected.key;
    setSelection(null);
  }

  // Escape closes the nested detail first, including when hover did not move focus.
  useLayoutEffect(() => {
    if (!selected) return;
    const escape = (event: KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      event.preventDefault();
      event.stopPropagation();
      closeDetail(document.getElementById(id)?.contains(document.activeElement) ?? false);
    };
    document.addEventListener("keydown", escape, true);
    return () => document.removeEventListener("keydown", escape, true);
  });

  function reveal(key: WorkingTimeCategory, pinned: boolean) {
    clearTimeout(hoverTimer.current);
    const surface = shell.current?.closest<HTMLElement>(".working-time-popover");
    if (!surface) return;
    if (!pinned) {
      if (selection?.pinned || suppressFocus.current) return;
      const viewport = { width: window.innerWidth, height: window.innerHeight };
      const placement = placePopover(
        surface.getBoundingClientRect(),
        { width: detailWidth, height: 0 },
        viewport,
        "beside",
      );
      // Do not drill in on focus/hover: narrow layouts need deliberate activation.
      if (placement.placement === "overlap") return;
    }
    anchor.current = surface;
    setSelection({ key, pinned });
  }

  const detailRows = selected?.parts.map((part, index) => ({
    ...part,
    shade: detailShades[Math.min(index, detailShades.length - 1)]!,
  }));
  return (
    <div
      ref={shell}
      style={{ "--working-time-detail-width": `${detailWidth}px` }}
      onKeyDown={(event) => {
        if (
          event.key !== "ArrowLeft" ||
          !document.getElementById(id)?.contains(event.target as Node)
        )
          return;
        event.preventDefault();
        closeDetail(true);
      }}
    >
      <div class="working-time-summary">
        <TimeHeading title="Working time" value={value} />
        <TimeDistribution rows={groups} />
        <ul class="working-time-categories">
          {groups.map((group) => {
            const active = selected?.key === group.key;
            const content = (
              <>
                <span
                  class="working-time-swatch"
                  style={{ backgroundColor: group.shade }}
                  aria-hidden="true"
                />
                <span>{group.label}</span>
                <span class="working-time-value">{formatWorkingTimeRow(group.milliseconds)}</span>
              </>
            );
            return (
              <li key={group.key}>
                {group.parts.length > 0 || group.note ? (
                  <button
                    id={`${id}-${group.key}`}
                    type="button"
                    class="working-time-row"
                    aria-controls={active ? id : undefined}
                    aria-haspopup="dialog"
                    aria-expanded={active}
                    onPointerEnter={(event) => {
                      if (event.pointerType === "touch" || selection?.pinned) return;
                      clearTimeout(hoverTimer.current);
                      hoverTimer.current = setTimeout(() => reveal(group.key, false), 120);
                    }}
                    onPointerLeave={() => clearTimeout(hoverTimer.current)}
                    onFocus={() => reveal(group.key, false)}
                    onClick={() => reveal(group.key, true)}
                    onKeyDown={(event) => {
                      if (event.key !== "ArrowRight") return;
                      event.preventDefault();
                      reveal(group.key, true);
                    }}
                  >
                    {content}
                    <span class="working-time-chevron" aria-hidden="true">
                      ›
                    </span>
                  </button>
                ) : (
                  <span class="working-time-row">{content}</span>
                )}
              </li>
            );
          })}
        </ul>
        {incomplete ? (
          <p class="working-time-note">Interrupted work has unknown duration.</p>
        ) : groups.length === 0 ? (
          <p class="working-time-note">No time recorded yet.</p>
        ) : null}
      </div>
      {selected && detailRows && (
        <Popover
          key={selected.key}
          anchor={anchor}
          id={id}
          class="working-time-detail"
          label={`${selected.label} timing breakdown`}
          placement="beside"
          autoFocus={selection?.pinned ?? false}
          onClose={() => closeDetail(false)}
        >
          <div onPointerEnter={() => clearTimeout(hoverTimer.current)}>
            <TimeHeading
              title={selected.label}
              value={formatWorkingTimeDetail(selected.milliseconds)}
            >
              <button
                class="working-time-back"
                type="button"
                aria-label="Back to working time"
                onClick={() => closeDetail(true)}
              >
                ‹
              </button>
            </TimeHeading>
            <TimeDistribution rows={detailRows} />
            {detailRows.length > 0 && (
              <dl class="working-time-parts">
                {detailRows.map((part) => (
                  <div key={part.key} class="working-time-part">
                    <dt>
                      <span
                        class="working-time-swatch"
                        style={{ backgroundColor: part.shade }}
                        aria-hidden="true"
                      />
                      {part.label}
                    </dt>
                    <dd>{formatWorkingTimeDetail(part.milliseconds)}</dd>
                  </div>
                ))}
              </dl>
            )}
            {selected.note && <p class="working-time-note">{selected.note}</p>}
          </div>
        </Popover>
      )}
    </div>
  );
}
