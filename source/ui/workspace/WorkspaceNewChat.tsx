import type { LlmSelection } from "../providers/LlmSelection.ts";
import type { ModelOptionsState } from "../providers/models/useModelOptions.ts";
import type { PreferencesState } from "../preferences/usePreferences.ts";
import { submissionTextError } from "../sessions/inputs/UserMessageSubmission.ts";
import type { WorkspaceCommandAccess } from "./WorkspaceCommands.ts";
import type { useNewChatDraft } from "./useNewChatDraft.ts";
import { NewChat } from "./NewChat.tsx";

interface WorkspaceNewChatProps {
  local: ReturnType<typeof useNewChatDraft>;
  access: WorkspaceCommandAccess;
  defaultSelection: LlmSelection | null;
  models: ModelOptionsState;
  preferences: PreferencesState;
  connected: boolean;
  pasteEnabled: boolean;
  refresh: number;
  onSetUpProvider(): void;
}

export function WorkspaceNewChat({
  local: { draft, view, images, input },
  access,
  defaultSelection,
  models,
  preferences,
  connected,
  pasteEnabled,
  refresh,
  onSetUpProvider,
}: WorkspaceNewChatProps) {
  const { state, status, storageIssue } = view;
  const selection = state.attempt?.original.llmSelection ?? state.selection ?? defaultSelection;
  const defaults = preferences.preferences;
  const workingDirectory = state.attempt
    ? state.attempt.settings.workingDirectory
    : (state.workingDirectory ?? defaults?.workingDirectory ?? null);
  const connectionIds = state.attempt
    ? state.attempt.settings.connectionIds
    : state.connectionIds === undefined
      ? (defaults?.subagentProviderConnectionIds ?? null)
      : state.connectionIds;
  const unavailable =
    selection !== null && models.availableProviderIds?.has(selection.connection.id) === false;
  const configurationPending =
    preferences.saveBlocks("prepare") || preferences.saveBlocks("execute");
  const canContact = connected && access.canPersist() && !storageIssue;
  const canEdit = draft.editable;
  const textError = submissionTextError(state.text);
  const canSend =
    canContact &&
    canEdit &&
    !configurationPending &&
    !!defaults &&
    !!selection &&
    !unavailable &&
    !textError &&
    !images.pending &&
    (!state.imageIds.length || selection.supportsImages);
  const rememberSelection = (next: LlmSelection) =>
    access.save({ ...access.read(), lastSelection: next });

  return (
    <NewChat
      input={input}
      models={models}
      selection={selection}
      selectedProviderUnavailable={unavailable}
      text={state.text}
      onTextChange={(text) => draft.editText(text)}
      onSelectionChange={(next) => {
        if (draft.selectModel(next)) rememberSelection(next);
      }}
      canSend={canSend}
      onSend={() => {
        if (
          canSend &&
          selection &&
          !images.isPasting() &&
          !preferences.saveBlocks("prepare") &&
          !preferences.saveBlocks("execute") &&
          rememberSelection(selection)
        )
          void draft.send(selection, { workingDirectory, connectionIds });
      }}
      configurationPending={configurationPending}
      hasImages={state.imageIds.length > 0}
      images={images.previews}
      imageError={images.error}
      onRemoveImage={images.remove}
      onPasteImages={images.paste}
      pasteEnabled={pasteEnabled}
      connected={connected}
      canEdit={canEdit}
      refresh={refresh}
      workingDirectory={workingDirectory}
      onWorkingDirectoryChange={(path) => draft.selectDirectory(path)}
      connections={models.availableConnections ?? []}
      providerSelection={connectionIds}
      onProviderChange={(ids) => draft.selectProviders(ids)}
      status={status}
      textError={textError}
      canCheck={canContact}
      canRetry={canContact && !configurationPending}
      onCheck={() => {
        if (canContact) void draft.check();
      }}
      onRetry={() => {
        if (canContact && !configurationPending) void draft.retry();
      }}
      onKeepDraft={() => draft.keepDraft()}
      onSetUpProvider={onSetUpProvider}
    />
  );
}
