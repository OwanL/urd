import type { ComponentChildren } from "preact";
import { useEffect, useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Icon } from "../../../controls/Icon.tsx";
import { Popover } from "../../../controls/Popover.tsx";
import { placePopover } from "../../../controls/PopoverGeometry.ts";
import type { SessionWorkingTime } from "../../../sessions/SessionSnapshot.ts";
import { formatWorkingTime } from "../../../sessions/SessionWorkingTime.ts";
import {
  formatWorkingTimeDetail,
  formatWorkingTimeRow,
  workingTimeGroups,
} from "./WorkingTimePresentation.ts";
import type { WorkingTimeGroup } from "./WorkingTimePresentation.ts";

const detailWidth = 268;

type TimeSection = "wall" | "agents";

interface Selection {
  section: TimeSection;
  key: WorkingTimeGroup["key"];
  pinned: boolean;
}

function TimeDistribution({ rows }: { rows: readonly WorkingTimeGroup[] }) {
  if (!rows.length) return null;
  return (
    <div class="working-time-strip" aria-hidden="true">
      {rows.map(({ key, color, milliseconds }) => (
        <span key={key} style={{ flexGrow: milliseconds, backgroundColor: color }} />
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
    <header class="detail-card-heading">
      {children}
      <h2 class="detail-card-title">{title}</h2>
      <span class="detail-card-total">{value}</span>
    </header>
  );
}

export function WorkingTimeDetails({
  time,
  value,
  total,
  fenced,
  incomplete,
  agentTime,
  agentTimeUnavailable,
}: {
  time: SessionWorkingTime;
  value: string;
  total: number;
  fenced: boolean;
  incomplete: boolean;
  agentTime: SessionWorkingTime | null;
  agentTimeUnavailable: boolean;
}) {
  const id = useId();
  const [selection, setSelection] = useState<Selection | null>(null);
  const shell = useRef<HTMLDivElement>(null);
  const anchor = useRef<HTMLElement | null>(null);
  const hoverTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const focusOnReturn = useRef<Selection | null>(null);
  const suppressFocus = useRef(false);
  const groups = workingTimeGroups(time, total, !fenced);
  const agentGroups = agentTime
    ? workingTimeGroups(agentTime, agentTime.completedMilliseconds, false)
    : [];
  const selected = (selection?.section === "agents" ? agentGroups : groups).find(
    (group) => group.key === selection?.key && (group.parts.length > 0 || group.note),
  );
  const disappearingDetailHasFocus =
    !selected &&
    Boolean(selection && document.getElementById(id)?.contains(document.activeElement));

  useEffect(() => () => clearTimeout(hoverTimer.current), []);
  useLayoutEffect(() => {
    if (selected) return;
    if (selection) {
      if (disappearingDetailHasFocus) focusOnReturn.current = selection;
      setSelection(null);
    }
    if (!focusOnReturn.current) return;
    const row =
      document.getElementById(
        `${id}-${focusOnReturn.current.section}-${focusOnReturn.current.key}`,
      ) ?? anchor.current;
    focusOnReturn.current = null;
    suppressFocus.current = true;
    row?.focus({ preventScroll: true });
    suppressFocus.current = false;
  }, [id, selected, selection, disappearingDetailHasFocus]);

  function closeDetail(restoreFocus: boolean) {
    clearTimeout(hoverTimer.current);
    if (restoreFocus && selected) focusOnReturn.current = selection;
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

  function reveal(section: TimeSection, key: Selection["key"], pinned: boolean) {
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
    setSelection({ section, key, pinned });
  }

  function renderSection(
    section: TimeSection,
    title: string,
    value: string,
    groups: readonly WorkingTimeGroup[],
    incomplete: boolean,
  ) {
    return (
      <>
        <TimeHeading title={title} value={value} />
        <TimeDistribution rows={groups} />
        <ul class="working-time-categories">
          {groups.map((group) => {
            const active = selection?.section === section && selected?.key === group.key;
            const content = (
              <>
                <span
                  class="working-time-swatch"
                  style={{ backgroundColor: group.color }}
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
                    id={`${id}-${section}-${group.key}`}
                    type="button"
                    class="working-time-row"
                    aria-controls={active ? id : undefined}
                    aria-haspopup="dialog"
                    aria-expanded={active}
                    onPointerEnter={(event) => {
                      if (event.pointerType === "touch" || selection?.pinned) return;
                      clearTimeout(hoverTimer.current);
                      hoverTimer.current = setTimeout(() => reveal(section, group.key, false), 120);
                    }}
                    onPointerLeave={() => clearTimeout(hoverTimer.current)}
                    onFocus={() => reveal(section, group.key, false)}
                    onClick={() => reveal(section, group.key, true)}
                    onKeyDown={(event) => {
                      if (event.key !== "ArrowRight") return;
                      event.preventDefault();
                      reveal(section, group.key, true);
                    }}
                  >
                    {content}
                    <span class="working-time-chevron">
                      <Icon name="chevron" />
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
      </>
    );
  }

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
        {renderSection("wall", agentTime ? "Wall time" : "Working time", value, groups, incomplete)}
        {agentTimeUnavailable && (
          <p class="working-time-note" role="status">
            Agent time unavailable.
          </p>
        )}
        {agentTime && (
          <div class="working-time-agent-section">
            {renderSection(
              "agents",
              "Agent time",
              `${agentTime.hasUnknownDuration ? "≥" : ""}${formatWorkingTime(agentTime.completedMilliseconds)}`,
              agentGroups,
              agentTime.hasUnknownDuration,
            )}
            <p class="working-time-note">Subagents only. Concurrent work counts for each agent.</p>
          </div>
        )}
      </div>
      {selected && (
        <Popover
          key={`${selection?.section}-${selected.key}`}
          anchor={anchor}
          id={id}
          class="working-time-detail detail-card detail-card-text"
          label={`${selected.label} timing breakdown`}
          placement="beside"
          autoFocus={selection?.pinned ?? false}
          onClose={() => closeDetail(false)}
        >
          <div
            style={{ "--working-time-category-color": selected.color }}
            onPointerEnter={() => clearTimeout(hoverTimer.current)}
          >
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
                <Icon name="chevron" />
              </button>
            </TimeHeading>
            {selected.parts.length > 0 && (
              <dl class="working-time-parts">
                {selected.parts.map((part) => (
                  <div
                    key={part.key}
                    class="working-time-part"
                    style={{
                      "--working-time-share": `${(part.milliseconds / selected.milliseconds) * 100}%`,
                    }}
                  >
                    <dt>{part.label}</dt>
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
