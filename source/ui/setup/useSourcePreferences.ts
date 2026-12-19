import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { PreferencesClient, type SourcesPreview } from "../preferences/PreferencesClient.ts";
import { applySourceChange, type SourceChange } from "./sourceRules.ts";

export function useSourcePreferences(
  active: boolean,
  onBusyChange?: (busy: boolean) => void,
  profileConfigurationRevision = 0,
) {
  const client = useMemo(() => new PreferencesClient(new URL(window.location.origin)), []);
  const [preview, setPreview] = useState<SourcesPreview | null>(null);
  const [readFailed, setReadFailed] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [refreshing, setRefreshing] = useState(false);
  const [revision, setRevision] = useState(0);
  const saving = useRef(false);
  const readRequest = useRef<AbortController | null>(null);
  const mounted = useRef(true);
  const busyChanged = useRef(onBusyChange);
  busyChanged.current = onBusyChange;

  useLayoutEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      if (saving.current) busyChanged.current?.(false);
      readRequest.current?.abort();
    };
  }, []);

  useEffect(() => {
    if (!active && !busy) setPreview(null);
  }, [active, busy]);

  useEffect(() => {
    if (!active || busy) return;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let delay = 1000;
    let stopped = false;
    const read = async () => {
      clearTimeout(timer);
      if (document.hidden || readRequest.current || saving.current || stopped) return;
      const controller = new AbortController();
      readRequest.current = controller;
      const current = () => !stopped && !controller.signal.aborted;
      try {
        const next = await client.getSources(controller.signal);
        if (!current()) return;
        setPreview(next);
        setReadFailed(false);
        setRefreshing(false);
        delay =
          next.instructions.partial || next.skills.partial ? Math.min(delay * 2, 5000) : 30000;
      } catch {
        if (current()) setReadFailed(true);
        delay = Math.min(delay * 2, 30000);
      } finally {
        if (readRequest.current === controller) readRequest.current = null;
        if (current() && !document.hidden) timer = setTimeout(() => void read(), delay);
      }
    };
    const cancelRead = () => {
      clearTimeout(timer);
      readRequest.current?.abort();
      readRequest.current = null;
    };
    const onFocus = () => void read();
    const onVisibility = () => {
      if (document.hidden) cancelRead();
      else void read();
    };
    void read();
    window.addEventListener("focus", onFocus);
    document.addEventListener("visibilitychange", onVisibility);
    return () => {
      stopped = true;
      cancelRead();
      window.removeEventListener("focus", onFocus);
      document.removeEventListener("visibilitychange", onVisibility);
    };
  }, [active, client, busy, profileConfigurationRevision, revision]);

  async function save(change: SourceChange) {
    if (!preview || saving.current) return;
    saving.current = true;
    readRequest.current?.abort();
    setBusy(true);
    busyChanged.current?.(true);
    setError(null);
    setRefreshing(true);
    setPreview({ ...preview, rules: applySourceChange(preview.rules, change) });
    try {
      const result = await ("filename" in change
        ? client.setSourceFilename(change.filename, change.ignored)
        : "rule" in change
          ? client.removeSourcePathRule(change)
          : client.setSourceSelection(change));
      if (!result.sourceIgnores) throw new Error("Missing source rules in save response");
      if (mounted.current) setPreview({ ...preview, rules: result.sourceIgnores });
    } catch {
      if (mounted.current) {
        setPreview(preview);
        setError("Could not confirm the save.");
      }
    } finally {
      saving.current = false;
      if (mounted.current) {
        setBusy(false);
        setRevision((value) => value + 1);
        busyChanged.current?.(false);
      }
    }
  }

  return { preview, busy, readFailed, error, refreshing, save };
}
