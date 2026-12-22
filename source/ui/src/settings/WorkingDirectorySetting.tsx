import type { RefObject } from "preact";
import { useState } from "preact/hooks";
import { FolderPicker } from "../folder-browser/FolderPicker.tsx";
import { WorkingDirectoryConflict } from "../preferences/WorkingDirectoryConflict.tsx";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import { useWorkingDirectoryDraft } from "../preferences/useWorkingDirectoryDraft.ts";

export function WorkingDirectorySetting({
  state,
  buttonRef,
}: {
  state: PreferencesState;
  buttonRef: RefObject<HTMLButtonElement | null>;
}) {
  const [pickerOpen, setPickerOpen] = useState(false);
  const directoryDraft = useWorkingDirectoryDraft();
  const workingDirectory = state.preferences?.workingDirectory ?? null;
  const error = state.errorFor("workingDirectory");
  const saveWorkingDirectory = async (path: string | null) => {
    const saved = await state.saveWorkingDirectory(path, directoryDraft.expected());
    if (saved) directoryDraft.setExpected(path);
    return saved;
  };

  return (
    <>
      <div class="working-directory-setting">
        <div class="general-settings-field">
          <span>Working directory for new chats</span>
          <code class="general-settings-path">{workingDirectory ?? "…"}</code>
        </div>
        <div class="general-settings-actions">
          <button
            ref={buttonRef}
            type="button"
            disabled={state.pending || !state.loaded}
            onClick={() => {
              state.clearError();
              directoryDraft.setExpected(state.preferences?.savedWorkingDirectory ?? null);
              setPickerOpen(true);
            }}
          >
            {workingDirectory === null ? "Choose…" : "Edit…"}
          </button>
        </div>
      </div>
      {!pickerOpen && (
        <div class="general-settings-feedback" aria-live="polite" aria-atomic="true">
          {state.pendingFor === "workingDirectory" && <p>Saving…</p>}
          {!state.pending && state.loading && <p>Loading…</p>}
          {error && <p role="alert">{error}</p>}
          {error && !state.loaded && (
            <button type="button" onClick={() => void state.refresh()}>
              Retry
            </button>
          )}
        </div>
      )}
      {pickerOpen && (
        <FolderPicker
          anchor={buttonRef}
          title="Default working directory"
          initialPath={workingDirectory}
          busy={state.pending || state.loading}
          feedback={
            error && (
              <>
                <p role="alert">{error}</p>
                <WorkingDirectoryConflict
                  state={state}
                  onReview={() => {
                    directoryDraft.setExpected(state.preferences?.savedWorkingDirectory ?? null);
                    state.clearError();
                  }}
                />
              </>
            )
          }
          onChoose={saveWorkingDirectory}
          onReset={() => saveWorkingDirectory(null)}
          resetAvailable={state.loaded && workingDirectory !== null}
          onDraftChange={() => {
            if (!state.conflictFor("workingDirectory")) state.clearError();
          }}
          onClose={(returnFocus) => {
            setPickerOpen(false);
            if (returnFocus) buttonRef.current?.focus({ preventScroll: true });
          }}
        />
      )}
    </>
  );
}
