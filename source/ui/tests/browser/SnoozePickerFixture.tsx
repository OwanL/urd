import "@zag-js/preact";
import { render } from "preact";
import { useRef, useState } from "preact/hooks";
import { SnoozePicker } from "../../workspace/snooze/SnoozePicker.tsx";

function Fixture() {
  const anchor = useRef<HTMLButtonElement>(null);
  const [snoozes, setSnoozes] = useState<string[]>([]);
  const [completed, setCompleted] = useState(0);
  return (
    <>
      <button ref={anchor}>Open snooze picker</button>
      <SnoozePicker
        anchor={anchor}
        title="Test chat"
        available={true}
        snooze={async (until) => {
          setSnoozes((current) => [...current, until]);
          return null;
        }}
        onClose={() => {}}
        onSnoozed={() => setCompleted((current) => current + 1)}
      />
      <output aria-label="Snooze calls">{snoozes.join(",")}</output>
      <output aria-label="Completed snoozes">{completed}</output>
    </>
  );
}

render(<Fixture />, document.body);
