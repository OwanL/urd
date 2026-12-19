import type { PreferencesState } from "./usePreferences.ts";

export function WorkingDirectoryConflict({
  state,
  onReview,
}: {
  state: PreferencesState;
  onReview(): void;
}) {
  if (!state.conflictFor("workingDirectory")) return null;
  if (state.loading) return <p role="status">Checking the saved directory…</p>;
  if (state.loadError)
    return (
      <>
        <p role="alert">{state.loadError}</p>
        <button type="button" onClick={() => void state.refresh()}>
          Retry preferences
        </button>
      </>
    );

  const savedWorkingDirectory = state.preferences?.savedWorkingDirectory ?? null;
  return (
    <>
      <p>
        Current saved directory: <code>{savedWorkingDirectory ?? "Root (unset)"}</code>
      </p>
      <button type="button" onClick={onReview}>
        Review current setting
      </button>
    </>
  );
}
