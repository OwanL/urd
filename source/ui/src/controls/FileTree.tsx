import { normalizeProps, useMachine } from "@zag-js/preact";
import * as treeView from "@zag-js/tree-view";
import type { ComponentChildren, RefObject } from "preact";
import { useId, useLayoutEffect, useMemo, useRef, useState } from "preact/hooks";
import "./file-tree.css";

export interface FileTreeNode {
  id: string;
  name: string;
  accessibleLabel?: string;
  iconPath?: string;
  kind: "folder" | "file";
  children?: readonly FileTreeNode[];
  expandable?: boolean;
  detail?: string;
  check?: { state: boolean | "mixed"; disabled?: boolean; reason?: string };
}

interface FileTreeProps {
  label: string;
  nodes: readonly FileTreeNode[];
  expandedIds: readonly string[];
  onExpandedChange(ids: string[]): void;
  selectedId?: string | null;
  onSelect?(id: string): void;
  onToggle?(id: string): void;
  disabled?: boolean;
  treeRef?: RefObject<HTMLDivElement | null>;
  renderBranch?(id: string): ComponentChildren;
  renderBranchEnd?(id: string, childCount: number): ComponentChildren;
}

export function FileTree({
  label,
  nodes,
  expandedIds,
  onExpandedChange,
  selectedId,
  onSelect,
  onToggle,
  disabled = false,
  treeRef,
  renderBranch,
  renderBranchEnd,
}: FileTreeProps) {
  const tree = useMemo(
    () =>
      treeView.collection<FileTreeNode>({
        rootNode: { id: "", name: "", kind: "folder", children: nodes },
        nodeToValue: (node) => node.id,
        nodeToString: (node) => node.name,
        nodeToChildren: (node) => (node.children as FileTreeNode[] | undefined) ?? [],
        nodeToChildrenCount: (node) => (node.expandable ? (node.children?.length ?? 0) : undefined),
      }),
    [nodes],
  );
  const [lastFocus, setLastFocus] = useState<string | null>(null);
  const expandedSet = useMemo(() => new Set(expandedIds), [expandedIds]);
  const visible = useMemo(() => {
    const ids = new Set<string>();
    const visit = (entries: readonly FileTreeNode[]) => {
      for (const node of entries) {
        ids.add(node.id);
        if (node.children && expandedSet.has(node.id)) visit(node.children);
      }
    };
    visit(nodes);
    return ids;
  }, [nodes, expandedSet]);
  const focusedValue = lastFocus && visible.has(lastFocus) ? lastFocus : selectedId || null;
  const focusedRow = useRef<HTMLElement | null>(null);
  const previouslyVisible = useRef(visible);
  const api = treeView.connect(
    useMachine(treeView.machine, {
      id: useId(),
      collection: tree,
      translations: { treeLabel: label },
      expandOnClick: false,
      focusedValue: focusedValue && visible.has(focusedValue) ? focusedValue : null,
      onFocusChange: ({ focusedValue }) => setLastFocus(focusedValue),
      expandedValue: [...expandedIds],
      onExpandedChange: ({ expandedValue }) => onExpandedChange(expandedValue),
      selectedValue: selectedId ? [selectedId] : [],
      onSelectionChange: ({ selectedValue }) => {
        if (!disabled && selectedValue[0]) onSelect?.(selectedValue[0]);
      },
    }),
    normalizeProps,
  );
  useLayoutEffect(() => {
    const previous = previouslyVisible.current;
    previouslyVisible.current = visible;
    const row = focusedRow.current;
    if (!row || row.isConnected) return;
    focusedRow.current = null;
    if (row.ownerDocument.activeElement !== row.ownerDocument.body) return;
    // An optimistic change or poll can remove the focused item without dispatching blur.
    const order = [...previous];
    const index = order.indexOf(row.dataset.value ?? "");
    const next = order.slice(index + 1).find((id) => visible.has(id));
    const prior = order.slice(0, Math.max(index, 0)).findLast((id) => visible.has(id));
    const fallback = next ?? prior ?? visible.values().next().value;
    if (fallback) api.focus(fallback);
  }, [api, visible]);
  const treeProps = api.getTreeProps();
  const toggleBranch = (id: string) => {
    // Focus the branch before collapsing an expanded subtree.
    api.focus(id);
    if (disabled) return;
    if (expandedSet.has(id)) api.collapse([id]);
    else api.expand([id]);
  };

  function renderNode(node: FileTreeNode, indexPath: number[]) {
    const props = { node, indexPath };
    const branch = tree.isBranchNode(node);
    const open = branch && expandedSet.has(node.id);
    const check = node.check;
    const checkDisabled = disabled || !!check?.disabled;
    const rowContent = (
      <>
        {branch ? (
          <button
            type="button"
            class="file-tree-disclosure"
            tabIndex={-1}
            aria-label={`${open ? "Collapse" : "Expand"} ${node.name}`}
            aria-expanded={open}
            aria-disabled={disabled || undefined}
            onClick={(event) => {
              event.stopPropagation();
              toggleBranch(node.id);
            }}
          >
            <svg viewBox="0 0 16 16" aria-hidden="true">
              <path d="m6 3.5 4.5 4.5L6 12.5" />
            </svg>
          </button>
        ) : (
          <span class="file-tree-disclosure" />
        )}
        {check && (
          <span
            class="file-tree-check"
            aria-hidden="true"
            data-checked={String(check.state)}
            data-disabled={checkDisabled || undefined}
            title={check.reason}
            onClick={(event) => {
              event.stopPropagation();
              api.focus(node.id);
              if (!checkDisabled) onToggle?.(node.id);
            }}
          >
            <svg viewBox="0 0 16 16" aria-hidden="true">
              {check.state === true && <path d="m3 8 3.2 3.2L13 4.4" />}
              {check.state === "mixed" && <path d="M4 8h8" />}
            </svg>
          </span>
        )}
        <svg class="file-tree-icon" viewBox="0 0 20 20" aria-hidden="true">
          <path
            d={
              node.iconPath ??
              (node.kind === "folder"
                ? "M2.5 5.2h5l1.5 1.6h8.5v8.6H2.5z"
                : "M5 2.8h6l4 4v10.4H5z M11 2.8v4h4")
            }
          />
        </svg>
        <span class="file-tree-name" title={node.detail ?? node.name}>
          {node.name}
        </span>
      </>
    );
    const semantics = {
      "aria-label": node.accessibleLabel ?? node.name,
      "aria-description": check?.reason,
      "aria-checked": check?.state,
      "aria-disabled": disabled || (!branch && check?.disabled) || undefined,
    } as const;
    if (!branch) {
      const item = api.getItemProps(props);
      return (
        <div
          {...item}
          {...semantics}
          key={node.id}
          class="file-tree-row"
          aria-current={undefined}
          aria-selected={onSelect ? selectedId === node.id : undefined}
          onClick={(event) => {
            api.focus(node.id);
            if (disabled || !onSelect || event.button !== 0) return;
            if (selectedId === node.id) onSelect(node.id);
            else item.onClick?.(event);
          }}
        >
          {rowContent}
        </div>
      );
    }
    const branchProps = api.getBranchProps(props);
    const control = api.getBranchControlProps(props);
    return (
      <div
        {...branchProps}
        {...control}
        {...semantics}
        key={node.id}
        role="treeitem"
        class="file-tree-branch"
        aria-selected={onSelect ? selectedId === node.id : undefined}
        onClick={(event) => {
          if (!(event.target instanceof Element)) return;
          if (event.target.closest(".file-tree-row") !== event.currentTarget.firstElementChild)
            return;
          api.focus(node.id);
          if (disabled || event.button !== 0) return;
          if (!onSelect) toggleBranch(node.id);
          else if (selectedId === node.id) onSelect(node.id);
          else control.onClick?.(event);
        }}
        onDblClick={(event) => {
          if (
            onSelect &&
            !disabled &&
            event.target instanceof Element &&
            !event.target.closest("button") &&
            event.target.closest(".file-tree-row") === event.currentTarget.firstElementChild &&
            !open
          )
            toggleBranch(node.id);
        }}
      >
        <div class="file-tree-row">{rowContent}</div>
        {open && (
          <div {...api.getBranchContentProps(props)}>
            {renderBranch?.(node.id)}
            {node.children?.map((child, index) => renderNode(child, [...indexPath, index]))}
            {renderBranchEnd?.(node.id, node.children?.length ?? 0)}
          </div>
        )}
      </div>
    );
  }

  return (
    <div
      {...treeProps}
      ref={treeRef ?? null}
      class="file-tree"
      aria-labelledby={undefined}
      aria-disabled={disabled || undefined}
      onFocusCapture={(event) => {
        const target = event.target;
        focusedRow.current =
          target instanceof HTMLElement && target.matches('[role="treeitem"]') ? target : null;
      }}
      onKeyDown={(event) => {
        const target = event.target;
        if (!(target instanceof HTMLElement) || !target.matches('[role="treeitem"]')) return;
        const id = target.dataset.value;
        if (disabled || !id || event.isComposing) return;
        const space = event.key === " " || event.key === "Spacebar";
        const enter = event.key === "Enter";
        if (space || enter) {
          if (onToggle) {
            // A check is a caller-owned rule, not a Zag cascade over visible descendants.
            event.preventDefault();
            const node = tree.findNode(id);
            if (enter && node && tree.isBranchNode(node)) toggleBranch(id);
            if (space && node?.check && !node.check.disabled && !event.repeat) onToggle(id);
            return;
          }
          if (onSelect && id === selectedId) {
            // Zag emits changes only when the selected value differs; an explicit activation
            // also needs to discard a caller's uncommitted path edit.
            event.preventDefault();
            onSelect(id);
            return;
          }
        }
        // The optional expand-siblings shortcut would fan out reads in a lazy folder tree.
        if ((renderBranch || renderBranchEnd) && event.key === "*") {
          event.preventDefault();
          return;
        }
        treeProps.onKeyDown?.(event);
      }}
    >
      {nodes.map((node, index) => renderNode(node, [index]))}
    </div>
  );
}
