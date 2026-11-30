import type { TargetedKeyboardEvent } from "preact";
import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { Popover, scrollOptionIntoView } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { hiddenModelKey, setModelHidden, useHiddenModelKeys } from "./HiddenModels.ts";
import { ModelDetails } from "./ModelDetails.tsx";
import { sortModelPickerOptions } from "./ModelPickerOrder.ts";
import "../../controls/selector.css";
import "./model-picker.css";

export interface ModelPickerOption {
  key: string;
  connectionId: string;
  modelId: string;
  modelLabel: string;
  providerLabel: string;
  inputPrice: number | null;
  outputPrice: number | null;
  priceSource: string | null;
  priceCapturedAt: string | null;
  supportsImages: boolean;
}

interface ModelPickerProps {
  models: readonly ModelPickerOption[];
  modelKey: string | null;
  modelLabel: string;
  ariaLabel?: string;
  onModelChange: (key: string) => void;
  loadingModels?: boolean;
  refreshingModels?: boolean;
  modelsError?: string | null;
  onRetryModels?: (() => void) | undefined;
  disabled: boolean;
}

interface ModelContext {
  key: string;
  anchor: { current: HTMLDivElement };
}

export function ModelPicker({
  models,
  modelKey,
  modelLabel,
  ariaLabel,
  onModelChange,
  loadingModels,
  refreshingModels,
  modelsError,
  onRetryModels,
  disabled,
}: ModelPickerProps) {
  const id = useId();
  const hiddenKeys = useHiddenModelKeys();
  const trigger = useRef<HTMLButtonElement>(null);
  const search = useRef<HTMLInputElement>(null);
  const activeRow = useRef<HTMLDivElement>(null);
  const hiddenDisclosure = useRef<HTMLButtonElement>(null);
  const hideAction = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [activeKey, setActiveKey] = useState<string | null>(null);
  const [context, setContext] = useState<ModelContext | null>(null);
  const [showHidden, setShowHidden] = useState(false);
  const [saveFailed, setSaveFailed] = useState(false);
  const expanded = open && !disabled;

  const orderedModels = useMemo(
    () => (expanded ? sortModelPickerOptions(models) : []),
    [expanded, models],
  );
  const { visibleModels, hiddenModels } = useMemo(() => {
    const visibleModels: ModelPickerOption[] = [];
    const hiddenModels: ModelPickerOption[] = [];
    for (const model of orderedModels) {
      (hiddenKeys.has(hiddenModelKey(model)) ? hiddenModels : visibleModels).push(model);
    }
    return { visibleModels, hiddenModels };
  }, [hiddenKeys, orderedModels]);
  const term = query.trim().toLocaleLowerCase();
  const { options, hiddenResults } = useMemo(() => {
    if (!term) return { options: visibleModels, hiddenResults: hiddenModels };
    const matches = (model: ModelPickerOption) =>
      `${model.modelLabel} ${model.providerLabel} ${model.modelId}`
        .toLocaleLowerCase()
        .includes(term);
    return { options: visibleModels.filter(matches), hiddenResults: hiddenModels.filter(matches) };
  }, [term, visibleModels, hiddenModels]);
  const keyedActiveIndex = options.findIndex((model) => model.key === activeKey);
  const activeIndex = keyedActiveIndex >= 0 ? keyedActiveIndex : term && options.length ? 0 : -1;
  const activeModel = options[activeIndex];
  const contextModel = context ? options.find((model) => model.key === context.key) : undefined;
  const selectedModel = models.find((model) => model.key === modelKey);
  const sameLabelModels = selectedModel
    ? models.filter(
        (model) => model.key !== selectedModel.key && model.modelLabel === selectedModel.modelLabel,
      )
    : [];
  const selectionQualifier =
    selectedModel && sameLabelModels.length
      ? sameLabelModels.some((model) => model.providerLabel === selectedModel.providerLabel)
        ? selectedModel.modelId
        : selectedModel.providerLabel
      : null;
  const triggerLabel = selectionQualifier ? `${modelLabel} · ${selectionQualifier}` : modelLabel;

  function close(returnFocus: boolean) {
    setContext(null);
    setOpen(false);
    if (returnFocus) trigger.current?.focus({ preventScroll: true });
  }

  function show() {
    if (disabled) return;
    setQuery("");
    setActiveKey(modelKey);
    setContext(null);
    setShowHidden(false);
    setSaveFailed(false);
    setOpen(true);
  }

  function choose(key: string) {
    if (disabled) return;
    close(true);
    onModelChange(key);
  }

  function showContext(model: ModelPickerOption, row: HTMLDivElement) {
    setActiveKey(model.key);
    setContext({ key: model.key, anchor: { current: row } });
  }

  function closeContext(returnFocus: boolean) {
    setContext(null);
    if (returnFocus) search.current?.focus({ preventScroll: true });
  }

  function restore(model: ModelPickerOption) {
    const saved = setModelHidden(model, false);
    setSaveFailed(!saved);
    if (!saved) return;
    if (term) search.current?.focus({ preventScroll: true });
    else if (hiddenModels.length > 1) hiddenDisclosure.current?.focus({ preventScroll: true });
    else {
      setShowHidden(false);
      search.current?.focus({ preventScroll: true });
    }
  }

  function navigate(event: TargetedKeyboardEvent<HTMLInputElement>) {
    if (event.isComposing || event.keyCode === 229) return;
    if (event.key === "ContextMenu" || (event.key === "F10" && event.shiftKey)) {
      event.preventDefault();
      event.stopPropagation();
      if (activeModel && activeRow.current) showContext(activeModel, activeRow.current);
      return;
    }
    if (event.key === "Enter") {
      event.preventDefault();
      if (activeModel) choose(activeModel.key);
      return;
    }
    if (event.key === "Home" || event.key === "End") {
      event.preventDefault();
      const next = event.key === "Home" ? options[0] : options.at(-1);
      if (next) setActiveKey(next.key);
      return;
    }
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    event.preventDefault();
    if (!options.length) return;
    const direction = event.key === "ArrowDown" ? 1 : -1;
    const next =
      activeIndex < 0
        ? direction > 0
          ? 0
          : options.length - 1
        : (activeIndex + direction + options.length) % options.length;
    setActiveKey(options[next]!.key);
  }

  useEffect(() => {
    if (!disabled) return;
    setContext(null);
    setOpen(false);
  }, [disabled]);

  useLayoutEffect(() => {
    if (expanded) scrollOptionIntoView(activeRow.current);
  }, [expanded, activeModel?.key]);

  useLayoutEffect(() => {
    if (!expanded || !context || contextModel) return;
    setContext(null);
    search.current?.focus({ preventScroll: true });
  }, [expanded, context, contextModel]);

  return (
    <div class="model-picker">
      <Tooltip
        content={
          selectedModel
            ? `${selectedModel.providerLabel} · ${selectedModel.modelLabel}`
            : modelLabel
        }
        disabled={expanded}
      >
        <button
          class="selector model-picker-trigger"
          type="button"
          ref={trigger}
          disabled={disabled}
          aria-label={ariaLabel ?? `Model: ${triggerLabel}`}
          aria-haspopup="dialog"
          aria-expanded={expanded}
          aria-controls={expanded ? `${id}-popover` : undefined}
          onClick={() => (expanded ? close(false) : show())}
          onKeyDown={(event) => {
            if (event.key === "ArrowDown" || event.key === "ArrowUp") {
              event.preventDefault();
              show();
            }
          }}
        >
          <span class="model-picker-label">{triggerLabel}</span>
          <Icon name="chevron" />
        </button>
      </Tooltip>
      {expanded && (
        <Popover
          anchor={trigger}
          initialFocus={search}
          onClose={() => close(false)}
          placement="above"
          class="model-picker-popover"
          id={`${id}-popover`}
          label="Choose model"
        >
          <div class="model-picker-search-row">
            <Icon name="search" />
            <input
              class="model-picker-search"
              ref={search}
              type="search"
              placeholder="Search models"
              aria-label="Search models"
              aria-description="Right-click a model or use Shift+F10 for the highlighted model's menu. Tab opens model details."
              role="combobox"
              list={undefined}
              aria-autocomplete="list"
              autoComplete="off"
              spellcheck={false}
              aria-expanded="true"
              aria-controls={`${id}-options`}
              aria-activedescendant={activeModel ? `${id}-option-${activeIndex}` : undefined}
              value={query}
              onInput={(event) => {
                setQuery(event.currentTarget.value);
                setShowHidden(false);
                setActiveKey(null);
              }}
              onKeyDown={navigate}
            />
          </div>
          <div class="model-picker-options" id={`${id}-options`} role="listbox" aria-label="Models">
            {options.map((model, index) => {
              const active = index === activeIndex;
              const selected = model.key === modelKey;
              const visibleIdentity = `${model.modelLabel} ${model.providerLabel}`;
              const showModelId =
                term &&
                !visibleIdentity.toLocaleLowerCase().includes(term) &&
                model.modelId.toLocaleLowerCase().includes(term);
              return (
                <div
                  key={model.key}
                  class={`model-picker-row${active ? " is-active" : ""}`}
                  role="presentation"
                  ref={active ? activeRow : null}
                  onPointerMove={(event) => {
                    if (!context && event.pointerType !== "touch") setActiveKey(model.key);
                  }}
                >
                  <div
                    id={`${id}-option-${index}`}
                    class="model-picker-option"
                    role="option"
                    aria-selected={selected}
                    aria-label={`${model.modelLabel}, ${model.providerLabel}/${model.modelId}`}
                    onPointerDown={(event) => {
                      if (event.pointerType === "mouse" && event.button === 0)
                        event.preventDefault();
                    }}
                    onContextMenu={(event) => {
                      event.preventDefault();
                      showContext(model, event.currentTarget);
                    }}
                    onClick={() => choose(model.key)}
                  >
                    <span class="model-picker-selection" aria-hidden="true">
                      {selected && <Icon name="check" />}
                    </span>
                    <span class="model-picker-option-identity">
                      <span class="model-picker-label">{model.modelLabel}</span>
                      {showModelId && <span class="model-picker-model-id">{model.modelId}</span>}
                    </span>
                    <span class="model-picker-provider">{model.providerLabel}</span>
                  </div>
                  <ModelDetails
                    model={model}
                    enabled={!context}
                    tabIndex={index === Math.max(activeIndex, 0) ? 0 : -1}
                  />
                </div>
              );
            })}
          </div>
          {!options.length && (!term || !hiddenResults.length) && (!modelsError || term) && (
            <div class="model-picker-empty" role="status">
              {term
                ? "No models match your search"
                : refreshingModels
                  ? "Refreshing models…"
                  : loadingModels
                    ? "Loading models…"
                    : hiddenModels.length
                      ? "No visible models"
                      : "No models available"}
            </div>
          )}
          {hiddenResults.length > 0 && (
            <>
              {term ? (
                <div class="model-picker-hidden-heading">
                  Hidden models ({hiddenResults.length})
                </div>
              ) : (
                <button
                  ref={hiddenDisclosure}
                  class="model-picker-disclosure"
                  type="button"
                  aria-expanded={showHidden}
                  aria-controls={showHidden ? `${id}-hidden` : undefined}
                  onClick={() => setShowHidden(!showHidden)}
                >
                  <Icon name="chevron" />
                  Hidden models ({hiddenResults.length})
                </button>
              )}
              {(term || showHidden) && (
                <ul class="model-picker-hidden" id={`${id}-hidden`} aria-label="Hidden models">
                  {hiddenResults.map((model) => {
                    const visibleIdentity = `${model.modelLabel} ${model.providerLabel}`;
                    const showModelId =
                      term &&
                      !visibleIdentity.toLocaleLowerCase().includes(term) &&
                      model.modelId.toLocaleLowerCase().includes(term);
                    return (
                      <li class="model-picker-hidden-row" key={model.key}>
                        <span class="model-picker-option-identity">
                          <span class="model-picker-label">{model.modelLabel}</span>
                          {showModelId && (
                            <span class="model-picker-model-id">{model.modelId}</span>
                          )}
                        </span>
                        <span class="model-picker-provider">{model.providerLabel}</span>
                        <button
                          type="button"
                          class="model-picker-restore"
                          aria-label={`Restore ${model.modelLabel}, ${model.providerLabel}`}
                          onClick={() => restore(model)}
                        >
                          Restore
                        </button>
                      </li>
                    );
                  })}
                </ul>
              )}
            </>
          )}
          {saveFailed && (
            <div class="model-picker-save-error" role="status">
              Could not save hidden models in this browser.
            </div>
          )}
          {(modelsError || (refreshingModels && options.length > 0)) && (
            <div class="model-picker-footer">
              <div class="model-picker-feedback">
                {refreshingModels && (
                  <div class="model-picker-refreshing" role="status">
                    Refreshing models…
                  </div>
                )}
                {modelsError && (
                  <div class="model-picker-error" role="status">
                    {modelsError}
                  </div>
                )}
              </div>
              {onRetryModels && (
                <button
                  class="model-picker-retry"
                  type="button"
                  aria-label="Retry loading models"
                  onClick={onRetryModels}
                >
                  <Icon name="refresh" />
                  Retry
                </button>
              )}
            </div>
          )}
          {context && contextModel && (
            <Popover
              anchor={context.anchor}
              initialFocus={hideAction}
              role="menu"
              label={`Actions for ${contextModel.modelLabel}`}
              class="model-picker-menu"
              onClose={closeContext}
            >
              <button
                ref={hideAction}
                class="model-picker-hide"
                type="button"
                role="menuitem"
                aria-disabled={contextModel.key === modelKey}
                aria-description={contextModel.key === modelKey ? "Selected model" : undefined}
                onClick={() => {
                  if (contextModel.key === modelKey) return;
                  setSaveFailed(!setModelHidden(contextModel, true));
                  closeContext(true);
                }}
              >
                Hide model
              </button>
            </Popover>
          )}
        </Popover>
      )}
    </div>
  );
}
