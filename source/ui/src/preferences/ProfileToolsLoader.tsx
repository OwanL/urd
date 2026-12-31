import type { ComponentProps } from "preact";
import { useEffect, useLayoutEffect, useState } from "preact/hooks";
import { Popover } from "../controls/Popover.tsx";

type Tools = typeof import("./ProfileTools.ts");
let loaded: Tools | null | undefined;
let request: Promise<Tools | null> | undefined;

// Await the whole Vite preload, including its stylesheet. A .then directly on
// import() can run inside Vite's wrapper and miss CSS failures.
async function importTools() {
  try {
    loaded = await import("./ProfileTools.ts");
  } catch {
    loaded = null;
  }
  return loaded;
}

function load() {
  return (request ??= importTools());
}

export function useWarmProfileTools(ready: boolean) {
  useEffect(() => {
    if (!ready || request) return;
    const warm = () => void load();
    if (window.requestIdleCallback) {
      const idle = window.requestIdleCallback(warm, { timeout: 2_000 });
      return () => window.cancelIdleCallback(idle);
    }
    const timer = window.setTimeout(warm, 1_000);
    return () => window.clearTimeout(timer);
  }, [ready]);
}

// Don't mount controllers just to warm the code. Once opened, Settings owns ongoing commands.
export function useProfileTools(open: boolean) {
  const [tools, setTools] = useState<Tools | null>();
  useLayoutEffect(() => {
    if (!open || tools !== undefined) return;
    if (loaded !== undefined) return setTools(loaded);
    let current = true;
    void load().then((result) => {
      if (current) setTools(result);
    });
    return () => {
      current = false;
    };
  }, [open, tools]);
  return tools ?? (open ? loaded : undefined);
}

export function ProfileToolsStatus({ failed, label }: { failed: boolean; label: string }) {
  if (!failed) return <span role="status">Loading {label}…</span>;
  // Browsers can cache failed module imports. Reload only at the user's request.
  return (
    <span role="alert">
      Could not load {label}.{" "}
      <button type="button" onClick={() => location.reload()}>
        Reload page
      </button>
    </span>
  );
}

export function Settings(props: ComponentProps<Tools["Settings"]>) {
  const tools = useProfileTools(props.open);
  if (tools) return <tools.Settings {...props} />;
  if (!props.open) return null;
  return (
    <Popover anchor={props.anchor} label="Settings" onClose={props.onClose}>
      <ProfileToolsStatus label="Settings" failed={tools === null} />
    </Popover>
  );
}

export function FolderPicker(
  props: Extract<ComponentProps<Tools["FolderPicker"]>, { inline?: false }>,
) {
  const tools = useProfileTools(true);
  if (tools) return <tools.FolderPicker {...props} />;
  const label = props.title ?? "Working directory";
  return (
    <Popover anchor={props.anchor} label={label} onClose={props.onClose} placement="center">
      <ProfileToolsStatus label="folder picker" failed={tools === null} />
    </Popover>
  );
}
