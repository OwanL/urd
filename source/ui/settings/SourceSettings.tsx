import { useState } from "preact/hooks";
import { SourceIgnorePicker } from "../setup/SourceIgnorePicker.tsx";

export function SourceSettings({
  active,
  profileConfigurationRevision = 0,
}: {
  active: boolean;
  profileConfigurationRevision?: number;
}) {
  const [expanded, setExpanded] = useState(false);
  const showPicker = active && expanded;

  return (
    <details
      class="settings-disclosure"
      onToggle={(event) => setExpanded(event.currentTarget.open)}
    >
      <summary>Instruction &amp; skill sources</summary>
      <div class="settings-disclosure-body">
        <SourceIgnorePicker
          active={showPicker}
          profileConfigurationRevision={profileConfigurationRevision}
        />
      </div>
    </details>
  );
}
