import { Icon, type IconName } from "../../src/controls/Icon.tsx";
import type { FoldLabelProps } from "../session-fold/FoldedBody.tsx";
import "./activity-mix.css";

const groups = [
  { icon: "file-read", one: "read", many: "reads" },
  { icon: "terminal", one: "command", many: "commands" },
  { icon: "tool", one: "other call", many: "other calls" },
] as const satisfies readonly { icon: IconName; one: string; many: string }[];

export function ActivityMix({ work, duration }: FoldLabelProps) {
  const totals = { "file-read": 0, terminal: 0, tool: 0 };
  for (const { label } of work) {
    const kind =
      label.icon === "read" ? "file-read" : label.icon === "terminal" ? "terminal" : "tool";
    totals[kind]++;
  }
  return (
    <>
      {groups.map(({ icon, one, many }) => {
        const n = totals[icon];
        return (
          n > 0 && (
            <span key={icon} class="mix-group">
              <Icon name={icon} />
              <span>
                <b>{n}</b> {n === 1 ? one : many}
              </span>
            </span>
          )
        );
      })}
      {work.length === 0 && <span>No tool calls</span>}
      <span class="mix-tail">
        <span>{duration}</span>
        <Icon name="chevron" />
      </span>
    </>
  );
}
