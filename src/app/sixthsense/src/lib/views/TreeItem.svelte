<script lang="ts">
  import type { TreeNode } from '../api'
  import { app, externalDragKind, topicColor } from '../state.svelte'
  import TreeItem from './TreeItem.svelte'

  let {
    node,
    depth,
    expanded,
    toggle,
    onDropNote,
    onRename,
    onNewNote,
  }: {
    node: TreeNode
    depth: number
    expanded: Set<string>
    toggle: (id: string) => void
    onDropNote: (noteId: string, folder: TreeNode) => void
    onRename: (folder: TreeNode) => void
    onNewNote: (folder: TreeNode) => void
  } = $props()

  let dragOver = $state(false)
  const open = $derived(expanded.has(node.id))
  const count = $derived(countNotes(node))

  function countNotes(n: TreeNode): number {
    return n.kind === 'note' ? 1 : n.children.reduce((s, c) => s + countNotes(c), 0)
  }

  function onDrop(e: DragEvent) {
    dragOver = false
    if (e.dataTransfer && externalDragKind(e) === 'files') { e.preventDefault(); app.importDropped(e.dataTransfer, node.path || null); return }
    const id = e.dataTransfer?.getData('application/x-sixthsense-note')
    if (id) { e.preventDefault(); onDropNote(id, node) }
  }
</script>

{#if node.kind === 'folder'}
  <div
    class="row folder"
    class:drag={dragOver}
    data-drop-folder={node.path}
    style:padding-left="{depth * 14 + 8}px"
    ondragover={e => { e.preventDefault(); dragOver = true }}
    ondragleave={() => (dragOver = false)}
    ondrop={onDrop}
    role="treeitem"
    aria-expanded={open}
    aria-selected="false"
    tabindex="-1"
  >
    <button class="ghost twisty" onclick={() => toggle(node.id)}>{open ? '▾' : '▸'}</button>
    <button class="ghost name" onclick={() => toggle(node.id)} ondblclick={() => onRename(node)}>
      <span class="dot" class:own={!node.derived} style:--c={node.derived ? topicColor(node.topicId) : 'var(--muted)'} title={node.derived ? 'Topic folder (auto)' : 'Your folder'}></span>
      {node.name}
    </button>
    <span class="count muted">{count}</span>
    <button class="ghost add" title="New note here" onclick={() => onNewNote(node)}>+</button>
  </div>
  {#if open}
    {#each node.children as child (child.id)}
      <TreeItem node={child} depth={depth + 1} {expanded} {toggle} {onDropNote} {onRename} {onNewNote} />
    {/each}
  {/if}
{:else}
  <button
    class="row note ghost"
    class:is-active={app.selectedNoteId === node.noteId}
    class:highlight={!!node.noteId && app.highlightedNoteIds.has(node.noteId)}
    style:padding-left="{depth * 14 + 30}px"
    draggable="true"
    ondragstart={e => e.dataTransfer?.setData('application/x-sixthsense-note', node.noteId ?? '')}
    onclick={() => app.openNote(node.noteId)}
  >
    <span class="doc">◇</span>{node.name}
  </button>
{/if}

<style>
  .row { display: flex; align-items: center; gap: 2px; width: 100%; min-height: 28px; border-radius: var(--pill); }
  .row.drag { outline: 1px dashed var(--text); }
  .folder:hover .add { opacity: 1; }
  .twisty { width: 22px; height: 22px; padding: 0; color: var(--muted); }
  .name { flex: 1; display: flex; align-items: center; gap: 8px; text-align: left; padding: 3px 4px; font-weight: 550; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .dot { width: 8px; height: 8px; border-radius: 50%; flex-shrink: 0; background: var(--c); }
  .dot.own { background: transparent; border: 1.5px solid var(--c); }
  .count { font-size: 11px; padding: 0 4px; }
  .add { opacity: 0; width: 22px; height: 22px; padding: 0; }
  .note { text-align: left; gap: 8px; padding-top: 3px; padding-bottom: 3px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; display: flex; }
  .note { color: var(--muted); }
  .note:hover, .note.is-active { color: var(--text); }
  .note.is-active { background: transparent; }
  .note.is-active .doc { display: none; }
  .note.highlight { color: var(--text); font-weight: 600; text-decoration: underline dotted 1.5px; text-underline-offset: 4px; }
  .note.highlight .doc { color: var(--text); }
  .doc { color: var(--muted); font-size: 11px; }

  /* Touch: no hover to reveal the add button, and rows need room for a finger. */
  @media (hover: none) {
    .add { opacity: 1; width: 32px; height: 32px; }
    .twisty { width: 32px; height: 32px; }
    .row { min-height: 38px; }
  }
</style>
