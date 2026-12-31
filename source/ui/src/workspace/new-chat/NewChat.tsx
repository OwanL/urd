import type { RefObject } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { Composer } from "../../chat/composer/Composer.tsx";
import { LocalSubagentProviderControl } from "../../chat/composer/SubagentProviderControl.tsx";
import { LocalEmptyChatOverview } from "../../chat/EmptyChatOverview.tsx";
import { SubmissionPreview } from "../../chat/transcript/SubmissionPreview.tsx";
import type { UserMessageSubmission } from "../../sessions/inputs/UserMessageSubmission.ts";
import { DraftImagePreviews } from "../../chat/user-images/DraftImagePreviews.tsx";
import { imageModelError, pasteTarget, pastedImages } from "../../chat/user-images/ImagePaste.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import { composerModelPresentation } from "../../chat/composer/ComposerModelPresentation.ts";
import { selectModelOption } from "../../providers/models/ModelOptions.ts";
import type { ModelOptionsState } from "../../providers/models/useModelOptions.ts";
import type { ProviderConnection } from "../../providers/ProviderConnection.ts";
import type { SubagentProviderConnectionIds } from "../../providers/subagents/SubagentProviderSelection.ts";
import type { NewChatSendStatus } from "./NewChatDraft.ts";

interface NewChatProps {
  input: RefObject<HTMLTextAreaElement | null>;
  models: ModelOptionsState;
  selection: LlmSelection | null;
  selectedProviderUnavailable: boolean;
  text: string;
  onTextChange(text: string): void;
  onSelectionChange(selection: LlmSelection): void;
  canSend: boolean;
  onRetryDefaults: (() => void) | undefined;
  onSend(): void;
  stopOperationId: string | undefined;
  canStop: boolean;
  onStop(): void;
  configurationPending: boolean;
  hasImages: boolean;
  images: readonly { id: string; url: string; error?: string }[];
  imageError: string | null;
  onRemoveImage(id: string): void;
  onPasteImages(files: readonly File[]): void;
  pasteEnabled: boolean;
  connected: boolean;
  canEdit: boolean;
  refresh: number;
  workingDirectory: string | null;
  onWorkingDirectoryChange(path: string): boolean;
  connections: readonly ProviderConnection[];
  providerSelection: SubagentProviderConnectionIds;
  onProviderChange(ids: SubagentProviderConnectionIds): void;
  status: NewChatSendStatus;
  interruptError: string | null;
  preview: UserMessageSubmission | undefined;
  textError: string | null;
  canCheck: boolean;
  canRetry: boolean;
  onCheck(): void;
  onRetry(): void;
  onKeepDraft(): void;
  onSetUpProvider(): void;
}

export function NewChat(props: NewChatProps) {
  const { input, canEdit, models, selection, status, preview } = props;
  const showImages =
    props.images.length > 0 &&
    props.images.length === preview?.imageIds?.length &&
    props.images.every(({ url }) => url);
  const readPaste = useRef<(event: ClipboardEvent) => void>(() => {});
  readPaste.current = (event) => {
    if (
      event.defaultPrevented ||
      !canEdit ||
      pasteTarget(event.composedPath(), input.current) !== "composer"
    )
      return;
    const files = pastedImages(event.clipboardData);
    if (!files.length) return;
    event.preventDefault();
    input.current?.focus({ preventScroll: true });
    props.onPasteImages(files);
  };
  useLayoutEffect(() => {
    if (!props.pasteEnabled) return;
    const paste = (event: ClipboardEvent) => readPaste.current(event);
    window.addEventListener("paste", paste);
    return () => window.removeEventListener("paste", paste);
  }, [props.pasteEnabled]);

  const selected = props.selectedProviderUnavailable ? null : selection;
  const modelPresentation = composerModelPresentation(
    selected,
    models.options,
    !props.selectedProviderUnavailable,
  );

  return (
    <section id="chat-view" class="chat-view" aria-label="New chat">
      <div class="transcript-area">
        <div
          class={preview ? "transcript transcript-scrollport" : "transcript transcript-empty"}
          role="region"
          aria-label="Conversation"
          tabIndex={0}
        >
          {preview ? (
            <div class="transcript-messages">
              <SubmissionPreview submission={preview}>
                {showImages && (
                  <div class="message message-user transcript-user-images">
                    {props.images.map(({ id, url }) => (
                      <img key={id} src={url} alt="Attached image" />
                    ))}
                  </div>
                )}
              </SubmissionPreview>
            </div>
          ) : (
            <div class="empty-transcript">
              <LocalEmptyChatOverview
                workingDirectory={props.workingDirectory}
                disabled={!canEdit || !props.connected}
                connected={props.connected}
                refresh={props.refresh}
                onChange={props.onWorkingDirectoryChange}
              />
            </div>
          )}
        </div>
      </div>
      <div class="chat-status" aria-live="polite">
        {props.onRetryDefaults && (
          <>
            <span class="inline-error">Could not load chat defaults. </span>
            <button type="button" onClick={props.onRetryDefaults}>
              Retry defaults
            </button>
          </>
        )}
        {props.textError && <span class="inline-error">{props.textError} </span>}
        {props.interruptError && <span class="inline-error">{props.interruptError} </span>}
        {status.kind === "checking" && <span>Checking first Send…</span>}
        {status.message && <span class="inline-error">{status.message} </span>}
        {status.kind === "unknown" && (
          <>
            <button type="button" disabled={!props.canCheck} onClick={props.onCheck}>
              Check
            </button>
            <button type="button" disabled={!props.canRetry} onClick={props.onRetry}>
              Retry
            </button>
          </>
        )}
        {(status.kind === "closed" || status.kind === "invalid") && (
          <button type="button" onClick={props.onKeepDraft}>
            Keep draft
          </button>
        )}
      </div>
      <Composer
        input={input}
        text={preview ? "" : props.text}
        hasImages={!preview && props.hasImages}
        readOnly={!canEdit}
        imagePreviews={
          <DraftImagePreviews
            images={[]}
            uploads={{
              images: preview ? [] : props.images,
              pasteError: props.imageError,
              remove: props.onRemoveImage,
            }}
            input={input}
            modelError={
              props.hasImages && selected?.supportsImages === false ? imageModelError : null
            }
            readOnly={!canEdit}
            onRemove={props.onRemoveImage}
            local
          />
        }
        onTextChange={props.onTextChange}
        models={models.options}
        {...modelPresentation}
        modelBinding={selected}
        onModelChange={(key) => {
          const option = models.options.find((item) => item.key === key);
          if (option)
            props.onSelectionChange(selectModelOption(option, selection?.reasoningEffort));
        }}
        hasProviders={models.hasProviders}
        loadingModels={models.loading}
        refreshingModels={models.refreshing}
        modelsError={models.error}
        onRetryModels={models.canRetry ? () => void models.retry() : undefined}
        onSetUpProvider={props.onSetUpProvider}
        onReasoningChange={(reasoningEffort) => {
          if (selected) props.onSelectionChange({ ...selected, reasoningEffort });
        }}
        selectionLocked={!canEdit}
        configurationPending={props.configurationPending}
        canSend={props.canSend}
        canContinue={false}
        continuationAvailable={false}
        canStop={props.canStop}
        startInterruptKey={props.stopOperationId}
        starting={!!preview || status.kind === "checking"}
        onSend={props.onSend}
        onContinue={() => {}}
        onStop={props.onStop}
        subagentProviders={
          <LocalSubagentProviderControl
            connections={props.connections}
            selection={props.providerSelection}
            disabled={!canEdit}
            onChange={props.onProviderChange}
          />
        }
      />
    </section>
  );
}
