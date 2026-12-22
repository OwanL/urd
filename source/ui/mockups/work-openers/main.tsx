import type { ComponentChildren } from "preact";
import { useState } from "preact/hooks";
import { FoldLabelContext, type FoldLabelProps } from "../session-fold/FoldedBody.tsx";
import { mountFoldPreview } from "../session-fold/mountFoldPreview.tsx";
import { sessions } from "../session-fold/Scenario.ts";
import { ActivityMix } from "./ActivityMix.tsx";
import { FirstStep } from "./FirstStep.tsx";
import { OpenerLabel, type OpenerStyle } from "./OpenerLabel.tsx";
import "../dropdown-styles/swatches.css";
import "./preview.css";

const labelChoices = [
  { id: "original", label: "A · Original" },
  { id: "link", label: "B · Text link" },
  { id: "plus", label: "C · Plus" },
  { id: "count", label: "D · Call count" },
] as const;
const contentChoices = [
  { id: "original", label: "A · Original" },
  { id: "activity", label: "B · Activity mix" },
  { id: "first-step", label: "C · First step" },
] as const;
type Opener = OpenerStyle | (typeof contentChoices)[number]["id"];
const contentStudy = new URL(location.href).searchParams.get("set") === "contents";
const choices = contentStudy ? contentChoices : labelChoices;

function OpenerPreview({ children }: { children: ComponentChildren }) {
  const [style, setStyle] = useState<Opener>(() => {
    const requested = new URL(location.href).searchParams.get("opener");
    return choices.find(({ id }) => id === requested)?.id ?? (contentStudy ? "activity" : "link");
  });
  function choose(id: Opener) {
    const url = new URL(location.href);
    url.searchParams.set("opener", id);
    history.replaceState(null, "", url);
    setStyle(id);
  }
  const label = (props: FoldLabelProps) => {
    if (style === "activity") return <ActivityMix {...props} />;
    if (style === "first-step") return <FirstStep {...props} />;
    return <OpenerLabel style={style} {...props} />;
  };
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
