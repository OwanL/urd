import { render } from "preact";
import { useEffect, useState } from "preact/hooks";
import { Workspace } from "./Workspace.tsx";
import type { ProjectedTranscriptMode } from "./ProjectedTranscriptMode.ts";
import { RichMessageBody } from "../chat/transcript/RichMessageBody.tsx";
import { errorMessage } from "../http/ErrorMessages.ts";
import type { TranscriptDisplay } from "../chat/transcript/TranscriptDisplay.ts";
import { TranscriptResourceBudget } from "../chat/TranscriptResourceBudget.ts";
import { MarkdownClient } from "../markdown-rendering/MarkdownClient.ts";
import { SetupDialog } from "../setup/SetupDialog.tsx";
import type { SetupState } from "../setup/SetupDialog.tsx";
import { ProviderClient } from "../providers/ProviderClient.ts";

export function mountWorkspace(
  root: HTMLElement,
  limits: Pick<TranscriptDisplay, "retainedPieces" | "retainedTabs">,
  projectedTranscript?: ProjectedTranscriptMode,
) {
  const providerClient = new ProviderClient(new URL(location.href));
  const releases = new Set<Promise<void>>();
  const errors: unknown[] = [];
  let reportError: ((message: string) => void) | null = null;
  const display: TranscriptDisplay = {
    ...limits,
    MessageBody: RichMessageBody,
    // A replacement can briefly hold two leases per body. Leave headroom below the server's 64.
    formattedBodies: new TranscriptResourceBudget({
      retained: 24,
      concurrent: 4,
      estimatedBytes: 4 * 1024 * 1024,
      visibleCeiling: 30,
    }),
    client: new MarkdownClient(new URL(location.href)),
    release(work) {
      releases.add(work);
      void work.then(
        () => releases.delete(work),
        (error: unknown) => {
          releases.delete(work);
          if (errors.length === 0) errors.push(error);
          reportError?.(errorMessage(error, "Transcript release failed."));
        },
      );
    },
  };
  function Application() {
    const [error, setError] = useState<string | null>(null);
    const [setup, setSetup] = useState<SetupState>("checking");
    useEffect(() => {
      reportError = setError;
      return () => {
        reportError = null;
      };
    }, []);
    return (
      <>
        <Workspace
          providerClient={providerClient}
          transcript={display}
          projectedTranscript={projectedTranscript}
          transcriptError={error}
          setup={setup}
        />
        <SetupDialog providerClient={providerClient} state={setup} onStateChange={setSetup} />
      </>
    );
  }
  render(<Application />, root);
  return {
    errors,
    async dispose() {
      render(null, root);
      while (releases.size) await Promise.allSettled([...releases]);
      if (errors.length) throw new AggregateError(errors, "Markdown view release failed.");
    },
  };
}
