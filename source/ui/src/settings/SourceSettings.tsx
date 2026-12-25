import { useState } from "preact/hooks";
import { Icon } from "../controls/Icon.tsx";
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
    <details onToggle={(event) => setExpanded(event.currentTarget.open)}>
      <summary class="general-settings-row">
        <span>Instruction &amp; skill sources</span>
        <Icon name="chevron" />
      </summary>
      <div class="settings-disclosure-body">
        <SourceIgnorePicker
          active={showPicker}
          profileConfigurationRevision={profileConfigurationRevision}
        />
      </div>
    </details>
  );
}
