import type { ComponentChildren } from "preact";
import { Icon, type IconName } from "../../src/controls/Icon.tsx";
import "../../src/chat/transcript/transcript.css";
import "../../src/chat/transcript/tool-calls/tool-row.css";
import "./turn.css";

export type Phase = "inspecting" | "testing" | "waiting" | "passed" | "failed";
export type Variant = "quiet" | "updates";

function Tool({ icon, title, detail }: { icon: IconName; title: string; detail: string }) {
  return (
    <div class="tool-row is-call-row fold-trace-row">
      <span class="tool-row-icon" aria-hidden="true">
        <Icon name={icon} />
      </span>
      <span class="tool-row-content">
        <span class="tool-row-title">{title}</span>
        <span class="tool-row-detail" title={detail}>
          {detail}
        </span>
      </span>
    </div>
  );
}

function Message({ user, children }: { user?: boolean; children: ComponentChildren }) {
  return (
    <div class={`message message-${user ? "user" : "assistant"}`}>
      <div class="message-text">{children}</div>
    </div>
  );
}

function Work({
  title,
  status,
  failed,
  children,
}: {
  title: string;
  status: string;
  failed?: boolean;
  children: ComponentChildren;
}) {
  return (
    <details class="fold-work">
      <summary>
        <Icon name="chevron" />
        <span>{title}</span>
        <span class="fold-separator" aria-hidden="true">
          ·
        </span>
        <span class={`fold-status${failed ? " is-failed" : ""}`} role="status">
          {status}
        </span>
      </summary>
      <div class="fold-trace">{children}</div>
    </details>
  );
}

export function EarlierTurn() {
  return (
    <div class="fold-turn">
      <Message user>What does Urd save when I scroll up?</Message>
      <Work title="Work" status="Read 2 files">
        <Tool
          icon="file-read"
          title="TranscriptNavigationStorage.ts"
          detail="Saved reading position"
        />
        <Tool icon="file-read" title="useTranscriptNavigation.ts" detail="Restoring the anchor" />
      </Work>
      <Message>
        The message you were reading and your place inside it. New replies shouldn’t pull you to the
        bottom unless you’re following the conversation.
      </Message>
    </div>
  );
}

const status = {
  inspecting: "Reading the restore path",
  testing: "Checking warm and cold reopen",
  waiting: "Cold reopen still running",
  passed: "Both checks passed",
  failed: "Cold reopen failed",
} satisfies Record<Phase, string>;

function Inspection() {
  return (
    <>
      <div class="fold-trace-comment">
        I’ll compare reopening a recent tab with reopening one that was unloaded.
      </div>
      <Tool
        icon="file-read"
        title="TranscriptViewportNavigation.ts"
        detail="Restore a saved message"
      />
      <Tool icon="search" title="Find reopen tests" detail="Warm and cold tabs" />
    </>
  );
}

function Tests({ phase }: { phase: Phase }) {
  const returned = phase === "passed" || phase === "failed";
  return (
    <>
      <Tool
        icon="terminal"
        title="Warm reopen"
        detail={phase === "testing" ? "Running" : "Passed · returned to the saved paragraph"}
      />
      <Tool icon="terminal" title="Cold reopen" detail="Started in background" />
      {phase !== "testing" && <div class="fold-trace-event">Reply sent · cold reopen pending</div>}
      {returned && (
        <Tool
          icon="return"
          title="Cold reopen returned"
          detail={
            phase === "passed"
              ? "Passed · returned to the saved paragraph"
              : "Failed · opened at the latest reply"
          }
        />
      )}
    </>
  );
}

export function FoldedTurn({ variant, phase }: { variant: Variant; phase: Phase }) {
  const inspected = phase !== "inspecting";
  const answered = inspected && phase !== "testing";
  const discovery = (
    <Message>
      A recent tab keeps the transcript in memory. An unloaded tab has to find the same message
      again.
    </Message>
  );
  return (
    <div class="fold-turn">
      <Message user>Can you check that reopening a chat actually keeps my place?</Message>
      {variant === "quiet" ? (
        <Work title="Work" status={status[phase]} failed={phase === "failed"}>
          <Inspection />
          {inspected && discovery}
          {inspected && <Tests phase={phase} />}
        </Work>
      ) : (
        <>
          <Work title="Inspection" status={inspected ? "Read and searched" : status.inspecting}>
            <Inspection />
          </Work>
          {inspected && discovery}
          {inspected && (
            <Work title="Tests" status={status[phase]} failed={phase === "failed"}>
              <Tests phase={phase} />
            </Work>
          )}
        </>
      )}
      {answered && (
        <div class="fold-answer">
          <Message>
            The warm tab reopened at the exact paragraph I left. I’d expect an unloaded tab to
            return there too; that check was still running when I got this result.
          </Message>
        </div>
      )}
      {phase === "failed" && (
        <div class="fold-followup">
          <Message>
            <strong>Correction:</strong> only the warm tab kept my place. The unloaded tab opened at
            the latest reply instead. It lost the saved position before the target message was
            ready.
          </Message>
        </div>
      )}
    </div>
  );
}
