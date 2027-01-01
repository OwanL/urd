import type { JSX, TargetedKeyboardEvent } from "preact";
import {
  useCallback,
  useContext,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
} from "preact/hooks";
import { Icon } from "../../controls/Icon.tsx";
import { usesTouchInput } from "../../controls/input/TouchInput.ts";
import { nextOptionIndex } from "../../controls/input/OptionNavigation.ts";
import { Popover, scrollOptionIntoView } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { PreferencesContext } from "../../preferences/usePreferences.ts";
import type { ModelIdentity } from "../../preferences/PreferencesClient.ts";
import { ModelDetails } from "./ModelDetails.tsx";
import type { ModelPickerOption } from "./ModelOptions.ts";
import { sortModelPickerOptions } from "./ModelPickerOrder.ts";
import "../../controls/selector.css";
import "./model-picker.css";

export type { ModelPickerOption } from "./ModelOptions.ts";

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
  modelNameOnly?: boolean;
  disabled: boolean;
}

interface ModelContext {
  key: string;
  anchor: { current: HTMLDivElement };
}

interface ModelDetailsTarget extends ModelContext {
  fromHover: boolean;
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
  modelNameOnly = false,
  disabled,
}: ModelPickerProps) {
  const id = useId();
  const preferences = useContext(PreferencesContext);
  const hiddenIdentities = preferences?.preferences?.hiddenModels;
  const hiddenKeys = useMemo(
    () => new Set(hiddenIdentities?.map(hiddenModelKey)),
    [hiddenIdentities],
  );
  const trigger = useRef<HTMLButtonElement>(null);
  const label = useRef<HTMLSpanElement>(null);
  const search = useRef<HTMLInputElement>(null);
  const activeRow = useRef<HTMLDivElement>(null);
  const rows = useRef(new Map<string, HTMLDivElement>());
  const hoveredRow = useRef<ModelContext | null>(null);
  const enterTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const closeTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const touchTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const suppressClick = useRef(false);
  const touchStart = useRef<{ x: number; y: number } | null>(null);
  const [openMode, setOpenMode] = useState<"search" | "browse" | null>(null);
  const [query, setQuery] = useState("");
  const [activeKey, setActiveKey] = useState<string | null>(null);
  const [context, setContext] = useState<ModelContext | null>(null);
  const [details, setDetails] = useState<ModelDetailsTarget | null>(null);
  const [showHidden, setShowHidden] = useState(false);
  const [saveFailed, setSaveFailed] = useState(false);
  const expanded = openMode !== null && !disabled;
  const explicitDetails = details !== null && !details.fromHover;

  const orderedModels = useMemo(
    () => (expanded ? sortModelPickerOptions(models) : []),
    [expanded, models],
  );
  const term = query.trim().toLocaleLowerCase();
  const { options, hiddenResults } = useMemo(() => {
    const options: ModelPickerOption[] = [];
    const hiddenResults: ModelPickerOption[] = [];
    for (const model of orderedModels) {
      if (
        term &&
        !`${model.modelLabel} ${model.providerLabel} ${model.modelId}`
          .toLocaleLowerCase()
          .includes(term)
      )
        continue;
      (hiddenKeys.has(hiddenModelKey(model)) ? hiddenResults : options).push(model);
    }
    return { options, hiddenResults };
  }, [term, orderedModels, hiddenKeys]);
  const keyedActiveIndex = options.findIndex((model) => model.key === activeKey);
  const activeIndex = keyedActiveIndex >= 0 ? keyedActiveIndex : term && options.length ? 0 : -1;
  const activeModel = options[activeIndex];
  const contextModel = context
    ? [...options, ...hiddenResults].find((model) => model.key === context.key)
    : undefined;
  const contextModelHidden = contextModel ? hiddenKeys.has(hiddenModelKey(contextModel)) : false;
  const contextModelSelected = !contextModelHidden && contextModel?.key === modelKey;
  const canChangeVisibility = preferences?.loaded && !preferences.pending && !contextModelSelected;
  const detailsModel = details
    ? [...options, ...hiddenResults].find((model) => model.key === details.key)
    : undefined;
  const selectedModel = models.find((model) => model.key === modelKey);
  const sameLabelModels = selectedModel
    ? models.filter(
        (model) => model.key !== selectedModel.key && model.modelLabel === selectedModel.modelLabel,
      )
    : [];
  const modelIdQualifier =
    selectedModel &&
    sameLabelModels.some((model) => model.providerLabel === selectedModel.providerLabel)
      ? selectedModel.modelId
      : null;
  const selectionQualifier = sameLabelModels.length
    ? (modelIdQualifier ?? selectedModel?.providerLabel)
    : null;
  const triggerLabel =
    !modelNameOnly && selectionQualifier ? `${modelLabel} · ${selectionQualifier}` : modelLabel;
  const tooltipLabel = selectedModel
    ? [selectedModel.providerLabel, selectedModel.modelLabel, modelNameOnly && modelIdQualifier]
        .filter(Boolean)
        .join(" · ")
    : triggerLabel;

  function close(returnFocus: boolean) {
    clearTimeout(touchTimer.current);
    clearDetails();
    setContext(null);
    setOpenMode(null);
    if (returnFocus) trigger.current?.focus({ preventScroll: true });
  }

  function show(fromTouch = false) {
    if (disabled) return;
    setOpenMode(fromTouch ? "browse" : "search");
    clearDetails();
    setQuery("");
    setActiveKey(modelKey);
    setContext(null);
    setShowHidden(false);
    setSaveFailed(false);
  }

  function choose(key: string) {
    if (disabled) return;
    close(true);
    onModelChange(key);
  }

  function showContext(model: ModelPickerOption, row: HTMLDivElement, fromTouch = false) {
    setOpenMode(fromTouch ? "browse" : "search");
    clearDetails();
    if (!hiddenKeys.has(hiddenModelKey(model))) setActiveKey(model.key);
    setContext({ key: model.key, anchor: { current: row } });
  }

  const closeContext = useCallback(
    (returnFocus: boolean) => {
      setContext(null);
      if (!returnFocus) return;
      const target =
        openMode === "search" ? search.current : document.getElementById(`${id}-popover`);
      target?.focus({ preventScroll: true });
    },
    [openMode, id],
  );

  function clearDetails() {
    hoveredRow.current = null;
    clearTimeout(enterTimer.current);
    clearTimeout(closeTimer.current);
    setDetails(null);
  }

  function reveal(model: ModelPickerOption, row: HTMLDivElement) {
    hoveredRow.current = null;
    clearTimeout(enterTimer.current);
    clearTimeout(closeTimer.current);
    setDetails({ key: model.key, anchor: { current: row }, fromHover: false });
  }

  function scheduleHover() {
    clearTimeout(enterTimer.current);
    const target = hoveredRow.current;
    if (target)
      enterTimer.current = setTimeout(() => setDetails({ ...target, fromHover: true }), 300);
  }

  function hoverRow(model: ModelPickerOption, row: HTMLDivElement) {
    if (hoveredRow.current?.anchor.current === row) return;
    if (explicitDetails) setDetails(null);
    clearTimeout(closeTimer.current);
    hoveredRow.current = { key: model.key, anchor: { current: row } };
    scheduleHover();
  }

  function scrollRows() {
    if (details?.fromHover) setDetails(null);
    scheduleHover();
  }

  function closeDetailsSoon() {
    clearTimeout(enterTimer.current);
    clearTimeout(closeTimer.current);
    closeTimer.current = setTimeout(() => {
      const focused = document.activeElement;
      if (
        details?.anchor.current === focused ||
        document.getElementById(`${id}-details`)?.contains(focused)
      )
        return;
      setDetails(null);
    }, 220);
  }

  function rowEvents(model: ModelPickerOption, hidden: boolean): JSX.IntrinsicElements["div"] {
    return {
      ref: (row) => {
        if (row) rows.current.set(model.key, row);
        else rows.current.delete(model.key);
      },
      tabIndex: hidden ? 0 : -1,
      onFocus: (event) => {
        if (!context) reveal(model, event.currentTarget);
      },
      onPointerEnter: (event) => {
        // Scrolling a keyboard-active row into view can move another row under a still pointer.
        if (event.pointerType === "touch" || context || explicitDetails) return;
        hoverRow(model, event.currentTarget);
      },
      onPointerMove: (event) => {
        if (event.pointerType === "touch" && touchStart.current) {
          if (
            Math.hypot(event.clientX - touchStart.current.x, event.clientY - touchStart.current.y) >
            10
          )
            clearTimeout(touchTimer.current);
        } else if (event.pointerType !== "touch" && !context) {
          if (explicitDetails) hoverRow(model, event.currentTarget);
          if (!hidden) setActiveKey(model.key);
        }
      },
      onWheel: explicitDetails ? (event) => hoverRow(model, event.currentTarget) : undefined,
      onPointerLeave: () => {
        clearTimeout(touchTimer.current);
        if (!hoveredRow.current) return;
        hoveredRow.current = null;
        closeDetailsSoon();
      },
      onPointerDown: (event) => {
        suppressClick.current = false;
        if (event.pointerType === "mouse" && event.button === 0) event.preventDefault();
        if (event.pointerType !== "touch") return;
        touchStart.current = { x: event.clientX, y: event.clientY };
        const row = event.currentTarget;
        touchTimer.current = setTimeout(() => {
          suppressClick.current = true;
          showContext(model, row, true);
        }, 500);
      },
      onPointerUp: () => clearTimeout(touchTimer.current),
      onPointerCancel: () => clearTimeout(touchTimer.current),
      onContextMenu: (event) => {
        event.preventDefault();
        clearTimeout(touchTimer.current);
        showContext(model, event.currentTarget, usesTouchInput(event));
      },
      onKeyDown: (event) => {
        if (!hidden || (event.key !== "Enter" && event.key !== " ")) return;
        event.preventDefault();
        choose(model.key);
      },
      onClick: () => {
        if (suppressClick.current) {
          suppressClick.current = false;
          return;
        }
        choose(model.key);
      },
    };
  }

  useLayoutEffect(() => {
    if (!details) return;
    const escape = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      event.preventDefault();
      event.stopPropagation();
      clearDetails();
    };
    window.addEventListener("keydown", escape, true);
    return () => window.removeEventListener("keydown", escape, true);
  }, [details]);

  useEffect(
    () => () => {
      clearTimeout(enterTimer.current);
      clearTimeout(closeTimer.current);
      clearTimeout(touchTimer.current);
    },
    [],
  );

  function rowContents(model: ModelPickerOption) {
    const selected = model.key === modelKey;
    const visibleIdentity = `${model.modelLabel} ${model.providerLabel}`;
    const showModelId =
      term &&
      !visibleIdentity.toLocaleLowerCase().includes(term) &&
      model.modelId.toLocaleLowerCase().includes(term);
    return (
      <>
        <span class="model-picker-selection" aria-hidden="true">
          {selected && <Icon name="check" />}
        </span>
        <span class="model-picker-option-identity">
          <span class="model-picker-label">{model.modelLabel}</span>
          {showModelId && <span class="model-picker-model-id">{model.modelId}</span>}
        </span>
        <span class="model-picker-provider">{model.providerLabel}</span>
      </>
    );
  }

  function optionRow(model: ModelPickerOption, index: number) {
    const active = index === activeIndex;
    const selected = model.key === modelKey;
    return (
      <div
        key={model.key}
        id={`${id}-option-${index}`}
        class={`model-picker-row model-picker-option${active ? " is-active" : ""}`}
        role="option"
        aria-selected={selected}
        aria-label={`${model.modelLabel}, ${model.providerLabel}/${model.modelId}`}
        {...rowEvents(model, false)}
        ref={(row) => {
          if (row) rows.current.set(model.key, row);
          else rows.current.delete(model.key);
          if (active) activeRow.current = row;
        }}
      >
        {rowContents(model)}
      </div>
    );
  }

  function navigate(event: TargetedKeyboardEvent<HTMLInputElement>) {
    if (event.isComposing || event.keyCode === 229) return;
    if (event.key === "Enter") {
      event.preventDefault();
      if (activeModel) choose(activeModel.key);
      return;
    }
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    event.preventDefault();
    const model = options[nextOptionIndex(event.key, activeIndex, options.length)];
    if (!model) return;
    setActiveKey(model.key);
    const row = rows.current.get(model.key);
    if (row) reveal(model, row);
  }

  useEffect(() => {
    if (!disabled) return;
    clearTimeout(touchTimer.current);
    clearDetails();
    setContext(null);
    setOpenMode(null);
  }, [disabled]);

  useLayoutEffect(() => {
    if (!expanded || !activeModel) return;
    scrollOptionIntoView(activeRow.current);
  }, [expanded, activeModel]);

  useLayoutEffect(() => {
    if (!expanded || !context || (contextModel && context.anchor.current.isConnected)) return;
    closeContext(true);
  }, [expanded, context, contextModel, hiddenKeys, closeContext]);

  useLayoutEffect(() => {
    if (details && (!detailsModel || !details.anchor.current.isConnected)) clearDetails();
  }, [details, detailsModel, hiddenKeys]);

  return (
    <div class="model-picker">
      <Tooltip
        content={tooltipLabel}
        disabled={expanded}
        canOpen={() => {
          if (!modelNameOnly || selectedModel) return true;
          const element = label.current;
          return element !== null && element.scrollWidth > element.clientWidth;
        }}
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
          onClick={(event) => (expanded ? close(false) : show(usesTouchInput(event)))}
        >
          <span class="model-picker-label" ref={label}>
            {triggerLabel}
          </span>
          <Icon name="chevron" />
        </button>
      </Tooltip>
      {expanded && (
        <Popover
          anchor={trigger}
          {...(openMode === "search" ? { initialFocus: search } : {})}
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
              aria-description="Right-click or touch and hold a model for actions."
              role="combobox"
              list={undefined}
              aria-autocomplete="list"
              autoComplete="off"
              spellcheck={false}
              aria-expanded="true"
              aria-controls={`${id}-options`}
              aria-activedescendant={activeModel ? `${id}-option-${activeIndex}` : undefined}
              aria-describedby={detailsModel ? `${id}-details` : undefined}
              value={query}
              onInput={(event) => {
                clearDetails();
                setQuery(event.currentTarget.value);
                setShowHidden(false);
                setActiveKey(null);
              }}
              onKeyDown={navigate}
              onContextMenu={(event) => {
                // A keyboard context menu targets the active option. Keep the input's
                // native edit menu for pointer and touch interactions.
                if (event.button !== -1 || !activeModel || !activeRow.current) return;
                event.preventDefault();
                showContext(activeModel, activeRow.current);
              }}
            />
          </div>
          <div
            class="model-picker-options"
            id={`${id}-options`}
            role="listbox"
            aria-label="Models"
            onScroll={scrollRows}
          >
            {options.map(optionRow)}
          </div>
          {!options.length && (!term || !hiddenResults.length) && (!modelsError || term) && (
            <div class="model-picker-empty" role="status">
              {term
                ? "No models match your search"
                : refreshingModels
                  ? "Refreshing models…"
                  : loadingModels
                    ? "Loading models…"
                    : hiddenResults.length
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
                <ul
                  class="model-picker-hidden"
                  id={`${id}-hidden`}
                  aria-label="Hidden models"
                  onScroll={scrollRows}
                >
                  {hiddenResults.map((model) => (
                    <li key={model.key}>
                      <div
                        class={`model-picker-row model-picker-hidden-row${
                          details?.key === model.key || context?.key === model.key
                            ? " is-active"
                            : ""
                        }`}
                        role="button"
                        aria-label={`${model.modelLabel}, ${model.providerLabel}/${model.modelId}`}
                        aria-pressed={model.key === modelKey}
                        aria-describedby={details?.key === model.key ? `${id}-details` : undefined}
                        {...rowEvents(model, true)}
                      >
                        {rowContents(model)}
                      </div>
                    </li>
                  ))}
                </ul>
              )}
            </>
          )}
          {saveFailed && (
            <div class="model-picker-save-error" role="status">
              Could not save hidden models.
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
          {details && detailsModel && (
            <Popover
              anchor={details.anchor}
              id={`${id}-details`}
              placement="diagonal"
              label={`${detailsModel.modelLabel} details`}
              class="model-picker-details"
              autoFocus={false}
              onClose={clearDetails}
            >
              <div
                class="model-picker-details-hover"
                onPointerEnter={() => {
                  clearTimeout(enterTimer.current);
                  clearTimeout(closeTimer.current);
                }}
                onPointerLeave={closeDetailsSoon}
              >
                <div class="model-picker-details-content">
                  <ModelDetails model={detailsModel} />
                </div>
              </div>
            </Popover>
          )}
          {context && contextModel && (
            <Popover
              anchor={context.anchor}
              role="menu"
              label={`Actions for ${contextModel.modelLabel}`}
              class="model-picker-menu"
              onClose={closeContext}
            >
              <button
                type="button"
                role="menuitem"
                aria-disabled={!canChangeVisibility}
                aria-description={contextModelSelected ? "Selected model" : undefined}
                onClick={() => {
                  if (!canChangeVisibility) return;
                  closeContext(true);
                  setSaveFailed(false);
                  void preferences
                    .saveHiddenModels([contextModel], !contextModelHidden)
                    .then((saved) => {
                      if (!saved) setSaveFailed(true);
                    });
                }}
              >
                {contextModelHidden ? "Unhide" : "Hide model"}
              </button>
            </Popover>
          )}
        </Popover>
      )}
    </div>
  );
}

function hiddenModelKey({ connectionId, modelId }: ModelIdentity): string {
  return JSON.stringify([connectionId, modelId]);
}
