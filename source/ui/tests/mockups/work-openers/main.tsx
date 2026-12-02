import type { ComponentChildren } from "preact";
import { useState } from "preact/hooks";
import { FoldLabelContext, type FoldLabelProps } from "../session-fold/FoldedBody.tsx";
import { mountFoldPreview } from "../session-fold/mountFoldPreview.tsx";
import { sessions } from "../session-fold/Scenario.ts";
import { OpenerLabel, type OpenerStyle } from "./OpenerLabel.tsx";
import "../dropdown-styles/swatches.css";
import "./preview.css";

const choices = [
  { id: "original", label: "A · Original" },
  { id: "link", label: "B · Text link" },
  { id: "plus", label: "C · Plus" },
  { id: "count", label: "D · Call count" },
] as const;

function OpenerPreview({ children }: { children: ComponentChildren }) {
  const [style, setStyle] = useState<OpenerStyle>(() => {
    const requested = new URL(location.href).searchParams.get("opener");
    return choices.find(({ id }) => id === requested)?.id ?? "link";
  });
  function choose(id: OpenerStyle) {
    const url = new URL(location.href);
    url.searchParams.set("opener", id);
    history.replaceState(null, "", url);
    setStyle(id);
  }
  const label = (props: FoldLabelProps) => <OpenerLabel style={style} {...props} />;
  return (
    <div class="dropdown-preview opener-preview" data-opener={style}>
      <header class="swatch-bar">
        <fieldset>
          <legend>Work opener</legend>
          {choices.map(({ id, label }) => (
            <label key={id}>
              <input
                type="radio"
                name="opener"
                value={id}
                checked={id === style}
                onChange={() => choose(id)}
              />
              <span>{label}</span>
            </label>
          ))}
        </fieldset>
      </header>
      <FoldLabelContext.Provider value={label}>{children}</FoldLabelContext.Provider>
    </div>
  );
}

mountFoldPreview("preview.work-openers.v1", sessions[1]!.id, (workspace) => (
  <OpenerPreview>{workspace}</OpenerPreview>
));
