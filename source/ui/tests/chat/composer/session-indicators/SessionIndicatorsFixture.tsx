import { render } from "preact";
import { useState } from "preact/hooks";
import { SessionIndicators } from "../../../../src/chat/composer/SessionIndicators.tsx";
import { usePromptCache } from "../../../../src/chat/composer/prompt-cache/usePromptCache.ts";
import "../../../../src/base.css";
import "../../../../src/chat/composer/composer.css";

function Fixture() {
  const [refresh, setRefresh] = useState(0);
  const [compactions, setCompactions] = useState(0);
  const [mode, setMode] = useState<"compact" | "check" | "queued" | "running" | "unavailable">(
    "compact",
  );
  const sessionId = "00000000-0000-4000-8000-000000000001";
  const promptCache = usePromptCache(sessionId, true, refresh);
  return (
    <>
      <button onClick={() => setRefresh((n) => n + 1)}>Refresh</button>
      <output>Compactions: {compactions}</output>
      <select
        aria-label="Compaction state"
        value={mode}
        onChange={(event) => setMode(event.currentTarget.value as typeof mode)}
      >
        <option value="compact">Compact</option>
        <option value="check">Check</option>
        <option value="queued">Queued</option>
        <option value="running">Running</option>
        <option value="unavailable">Unavailable</option>
      </select>
      <SessionIndicators
        contextUsage={{ usedTokens: 1000, source: "measured" }}
        contextWindow={128000}
        workingTime={{ completedMilliseconds: 12_000, startedAt: null, hasUnknownDuration: false }}
        active
        fenced={false}
        sessionId={sessionId}
        usageActive
        usageBusy={false}
        usageRefresh={refresh}
        promptCache={promptCache}
        compaction={{
          offerCompact: mode === "compact",
          offerCancel: mode === "queued",
          status: mode === "queued" || mode === "running" ? mode : null,
          message: null,
          unavailableReason: mode === "unavailable" ? "No history to compact" : null,
          onCheck: mode === "check" ? () => setCompactions((n) => n + 1) : undefined,
          onCancel: mode === "queued" ? () => setCompactions((n) => n + 1) : undefined,
          onCompact: mode === "compact" ? () => setCompactions((n) => n + 1) : undefined,
        }}
      />
    </>
  );
}
render(<Fixture />, document.body);
