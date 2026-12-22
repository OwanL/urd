import { render } from "preact";
import { useState } from "preact/hooks";
import "../../src/base.css";
import { SourceIgnorePicker } from "../../src/setup/SourceIgnorePicker.tsx";

function Fixture() {
  const [active, setActive] = useState(true);
  return (
    <>
      <button type="button" onClick={() => setActive(!active)}>
        {active ? "Close sources" : "Open sources"}
      </button>
      <SourceIgnorePicker active={active} />
    </>
  );
}

render(<Fixture />, document.body);
