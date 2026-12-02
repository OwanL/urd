import { mountFoldPreview } from "../session-fold/mountFoldPreview.tsx";
import { sessions } from "../session-fold/Scenario.ts";
import "./swatches.css";
import "./skins.css";

const options = document.querySelectorAll<HTMLInputElement>('.swatch-bar input[name="style"]');
const initial = new URL(location.href).searchParams.get("style");
for (const input of options) {
  if (input.value === initial) input.checked = true;
  input.addEventListener("change", () => {
    document.body.dataset.dropdownStyle = input.value;
    const url = new URL(location.href);
    url.searchParams.set("style", input.value);
    history.replaceState(null, "", url);
  });
}
document.body.dataset.dropdownStyle = [...options].find((input) => input.checked)!.value;
mountFoldPreview("preview.dropdown-styles.v1", sessions[1]!.id);
