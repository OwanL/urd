import "../../../src/base.css";
import { render } from "preact";
import { useRef, useState } from "preact/hooks";
import { SnoozePicker } from "../../../src/workspace/snooze/SnoozePicker.tsx";

function Fixture() {
  const anchor = useRef<HTMLButtonElement>(null);
  const release = useRef<(() => void) | null>(null);
  const [snoozes, setSnoozes] = useState<string[]>([]);
  const [completed, setCompleted] = useState(0);
  return (
    <>
      <button ref={anchor}>Open snooze picker</button>
      <SnoozePicker
        anchor={anchor}
        title="Test chat"
        available={true}
        snooze={(until) => {
          setSnoozes((current) => [...current, until]);
          return new Promise((resolve) => {
            release.current = () => resolve(null);
          });
        }}
        onClose={() => {}}
        onSnoozed={() => setCompleted((current) => current + 1)}
      />
      <button onClick={() => release.current?.()}>Complete request</button>
      <output aria-label="Snooze calls">{snoozes.join(",")}</output>
      <output aria-label="Completed snoozes">{completed}</output>
    </>
  );
}

render(<Fixture />, document.body);
