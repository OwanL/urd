import type { ComponentChildren } from "preact";
import { ResponseHeader } from "../../../chat/prepass/PrepassRows.tsx";
import { Icon, type IconName } from "../../../controls/Icon.tsx";
import "./turn.css";

const modelNames = new Map([["gpt-5.5", "GPT-5.5"]]);

function WorkRow({ icon, children }: { icon: IconName; children: ComponentChildren }) {
  return (
    <li>
      <Icon name={icon} />
      <span>{children}</span>
    </li>
  );
}

function WorkDisclosure() {
  return (
    <details class="work-disclosure">
      <summary>
        <Icon name="chevron" />
        <span class="work-label">
          <span>Show work</span>
          <span>Hide work</span>
        </span>
      </summary>
      <div class="work-log">
        <p>
          I’ll check the same paragraph in a tab that’s still in memory and one that has to reload.
        </p>
        <ul>
          <WorkRow icon="file-read">
            Read <code>TranscriptNavigationStorage.ts</code>
          </WorkRow>
          <WorkRow icon="file-read">
            Read <code>useTranscriptNavigation.ts</code>
          </WorkRow>
        </ul>
        <p>
          Both paths use the saved message and offset. The difference is when the older messages
          arrive.
        </p>
        <ul>
          <WorkRow icon="terminal">
            <b>Warm reopen</b> · Stayed at the saved paragraph
          </WorkRow>
          <WorkRow icon="terminal">
            <b>Cold reopen</b> · Jumped to the latest reply after loading
          </WorkRow>
        </ul>
      </div>
    </details>
  );
}

export function ReviewTurn() {
  return (
    <section class="review-turn" aria-label="Reopen check">
      <div class="message message-user">Can you check that reopening a chat keeps my place?</div>
      <ResponseHeader
        modelNames={modelNames}
        response={{
          modelId: "gpt-5.5",
          reasoningEffort: "medium",
          startedAt: "2026-12-02T10:42:00",
        }}
      />
      <WorkDisclosure />
      <div class="message message-assistant">
        <strong>Only the warm tab kept its place.</strong> The cold tab opened at the saved
        paragraph, then jumped to the latest reply when older messages finished loading.
      </div>
    </section>
  );
}
