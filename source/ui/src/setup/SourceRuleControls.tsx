import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { SavedSourcePathRule } from "../preferences/PreferencesClient.ts";
import { filenameKey, ruleId, sourceLabel } from "./sourceRules.ts";

export function SourceFilenames({
  available,
  ignored,
  busy,
  onChange,
}: {
  available: readonly string[];
  ignored: readonly string[];
  busy: boolean;
  onChange(filename: string, ignored: boolean): void;
}) {
  const names = new Map(available.map((name) => [filenameKey(name), name]));
  const excluded = new Set<string>();
  for (const name of ignored) {
    const key = filenameKey(name);
    excluded.add(key);
    if (!names.has(key)) names.set(key, name);
  }
  if (!names.size) return null;
  return (
    <details class="source-picker-disclosure">
      <summary>Ignore by filename</summary>
      <div class="source-picker-names">
        {[...names].map(([key, name]) => (
          <label key={key} class="source-picker-name">
            <input
              type="checkbox"
              aria-disabled={busy || undefined}
              checked={excluded.has(key)}
              onClick={(event) => {
                if (busy) event.preventDefault();
              }}
              onChange={(event) => !busy && onChange(name, event.currentTarget.checked)}
            />
            {name}
          </label>
        ))}
      </div>
    </details>
  );
}

export function SourceSavedPathRules({
  rules,
  busy,
  remove,
}: {
  rules: readonly SavedSourcePathRule[];
  busy: boolean;
  remove(rule: SavedSourcePathRule): void;
}) {
  const [visited, setVisited] = useState(false);
  const summary = useRef<HTMLElement>(null);
  const focused = useRef<HTMLButtonElement | null>(null);
  useLayoutEffect(() => {
    if (!focused.current || focused.current.isConnected || document.activeElement !== document.body)
      return;
    focused.current = null;
    summary.current?.focus({ preventScroll: true });
  }, [rules]);
  if (!visited && !rules.length) return null;
  return (
    <details
      class="source-picker-disclosure"
      onToggle={(event) => {
        if (event.currentTarget.open) setVisited(true);
      }}
    >
      <summary ref={summary} onFocus={() => setVisited(true)}>
        Saved path rules
      </summary>
      {!rules.length ? (
        <p class="source-picker-muted">No other saved path rules.</p>
      ) : (
        <ul class="source-picker-rules">
          {rules.map((rule) => (
            <li key={ruleId(rule)}>
              <div>
                <div>{rule.path}</div>
                <div class="source-picker-muted">
                  {rule.rule === "include" ? "Include" : "Exclude"} {sourceLabel[rule.kind]} sources
                </div>
              </div>
              <button
                type="button"
                aria-label={`Remove ${rule.kind} ${rule.rule} for ${rule.path}`}
                aria-disabled={busy || undefined}
                onFocus={(event) => {
                  focused.current = event.currentTarget;
                }}
                onClick={() => {
                  if (!busy) remove(rule);
                }}
              >
                Remove
              </button>
            </li>
          ))}
        </ul>
      )}
    </details>
  );
}
