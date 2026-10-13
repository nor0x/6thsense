<script lang="ts">
  import { untrack } from 'svelte'
  import { SvelteFlow, Background, Controls, MiniMap, type Node, type Edge } from '@xyflow/svelte'
  import '@xyflow/svelte/dist/style.css'
  import { api, type CanvasPosition, type CanvasView } from '../api'
  import { app } from '../state.svelte'
  import NoteCard from './NoteCard.svelte'

  const nodeTypes = { note: NoteCard }
  const CARD_W = 260
  const CARD_H = 150
  const COLS = 3

  let data = $state<CanvasView | null>(null)
  let nodes = $state.raw<Node[]>([])
  let edges = $state.raw<Edge[]>([])

  $effect(() => {
    void app.revision
    api.canvas().then(c => (data = c))
  })

  $effect(() => {
    if (!data) return
    const topicNames = new Map(data.topics.map(t => [t.id, t.title]))
    const auto = autoLayout(data, data.cards.filter(c => !c.position).map(c => c.id))
    // Cards already on screen keep where the user left them (drags are saved but data isn't re-fetched).
    const current = new Map(untrack(() => nodes).map(n => [n.id, n.position]))
    nodes = data.cards.map(c => ({
      id: c.id,
      type: 'note',
      position: current.get(c.id) ?? (c.position ? { x: c.position.x, y: c.position.y } : auto.get(c.id)!),
      data: { title: c.title, snippet: c.snippet, topicId: c.topicId, topicName: c.topicId ? topicNames.get(c.topicId) ?? null : null, active: c.id === app.selectedNoteId, highlighted: app.highlightedNoteIds.has(c.id) },
    }))
    edges = data.links.map(l => ({ id: l.id, source: l.source, target: l.target, animated: false }))
  })

  /** Unplaced notes are grouped by topic into columns, below anything already arranged. */
  function autoLayout(view: CanvasView, ids: string[]) {
    const placed = view.cards.filter(c => c.position)
    const startY = placed.length ? Math.max(...placed.map(c => c.position!.y)) + CARD_H * 2 : 0
    const byTopic = new Map<string, string[]>()
    for (const c of view.cards.filter(c => ids.includes(c.id))) {
      const key = c.topicId ?? '~'
      byTopic.set(key, [...(byTopic.get(key) ?? []), c.id])
    }
    const result = new Map<string, { x: number; y: number }>()
    let groupX = 0
    for (const [, members] of [...byTopic.entries()].sort()) {
      members.forEach((id, i) => result.set(id, { x: groupX + (i % COLS) * CARD_W, y: startY + Math.floor(i / COLS) * CARD_H }))
      groupX += Math.min(COLS, members.length) * CARD_W + 120
    }
    return result
  }

  async function savePositions(moved: Node[]) {
    const positions: Record<string, CanvasPosition> = {}
    for (const n of moved) positions[n.id] = { x: Math.round(n.position.x), y: Math.round(n.position.y) }
    if (Object.keys(positions).length) await api.saveCanvas(positions)
  }

  async function tidy() {
    if (!data || !confirm('Re-arrange all cards by topic?')) return
    const layout = autoLayout({ ...data, cards: data.cards.map(c => ({ ...c, position: null })) }, data.cards.map(c => c.id))
    const positions: Record<string, CanvasPosition> = {}
    layout.forEach((p, id) => (positions[id] = p))
    await api.saveCanvas(positions)
    nodes = nodes.map(n => ({ ...n, position: positions[n.id] ?? n.position }))
  }

  // Touch screens have no reliable double-click: a tap opens the note (dragging still moves it).
  const touch = typeof matchMedia !== 'undefined' && matchMedia('(hover: none)').matches
</script>

<section class="canvas">
  <header>
    <h2>Canvas</h2>
    <span class="muted hint">Drag cards to arrange your thinking; double-click to open. Positions are saved in your knowledge file.</span>
    <button onclick={tidy}>Tidy by topic</button>
  </header>
  <div class="stage">
    {#if data && data.cards.length === 0}
      <div class="empty">No notes yet.</div>
    {:else}
      <SvelteFlow
        bind:nodes
        bind:edges
        {nodeTypes}
        fitView
        minZoom={0.1}
        colorMode={app.resolvedTheme}
        nodesConnectable={false}
        deleteKey={null}
        onnodedragstop={({ nodes: moved }) => savePositions(moved)}
        onnodeclick={({ node, event }) => { if ((event as MouseEvent).detail >= 2 || touch) app.openNote(node.id) }}
      >
        <Background gap={24} />
        <Controls showLock={false} />
        <MiniMap pannable zoomable />
      </SvelteFlow>
    {/if}
  </div>
</section>

<style>
  .canvas { height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { display: flex; align-items: center; gap: 12px; padding: 12px 20px; border-bottom: 1px solid var(--border); }
  h2 { margin: 0; font-size: 16px; letter-spacing: -.01em; }
  .hint { font-size: 12px; flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .stage { flex: 1; min-height: 0; position: relative; }
  .stage :global(.svelte-flow) { background: var(--bg); --xy-background-color: var(--bg); --xy-minimap-background-color: var(--panel); --xy-node-background-color: transparent; --xy-node-border: none; --xy-background-pattern-dots-color-default: var(--border); --xy-edge-stroke-default: var(--muted); }
  .stage :global(.svelte-flow__controls) { box-shadow: var(--shadow-md); border-radius: var(--pill); overflow: hidden; }
  .stage :global(.svelte-flow__controls-button) { background: var(--panel); border-color: var(--border); color: var(--text); fill: var(--text); box-shadow: none; }
  .stage :global(.svelte-flow__controls-button:hover) { background: var(--panel-2); }
  @media (max-width: 760px) {
    header { padding: 8px 12px; justify-content: flex-end; }
    h2, .hint { display: none; }
    .stage :global(.svelte-flow__minimap) { display: none; }
  }
  .stage :global(.svelte-flow__minimap) { background: var(--panel); border-radius: var(--radius); overflow: hidden; box-shadow: var(--shadow-md); }
</style>
