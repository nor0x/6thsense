<script lang="ts">
  import { onMount } from 'svelte'
  import Graph from 'graphology'
  import Sigma from 'sigma'
  import forceAtlas2 from 'graphology-layout-forceatlas2'
  import { circular } from 'graphology-layout'
  import { api, type EntityDetail, type GraphView } from '../api'
  import { app, topicColorHex } from '../state.svelte'

  const FILTER_KEY = 'sixthsense.graph.filter'

  let container: HTMLDivElement
  let renderer: Sigma | null = null
  let data = $state<GraphView | null>(null)
  let filter = $state(readFilter())
  let entity = $state<EntityDetail | null>(null)
  let hoveredNode: string | null = null

  function readFilter() {
    try { return { notes: true, entities: true, topics: false, ...JSON.parse(localStorage.getItem(FILTER_KEY) ?? '{}') } }
    catch { return { notes: true, entities: true, topics: false } }
  }

  $effect(() => {
    void app.revision
    const f = { ...filter }
    try { localStorage.setItem(FILTER_KEY, JSON.stringify(f)) } catch { /* ignore */ }
    api.graph(f).then(g => (data = g))
  })

  // Sigma draws on a canvas with colours read at build time, so rebuild when the theme changes.
  $effect(() => {
    void app.resolvedTheme
    if (data && container) build(data)
  })

  // Highlight the open note and the latest answer's sources.
  $effect(() => {
    void app.selectedNoteId
    void app.highlightedNoteIds
    renderer?.refresh()
  })

  onMount(() => () => renderer?.kill())

  const css = (name: string) => getComputedStyle(document.documentElement).getPropertyValue(name).trim() || '#888'

  function build(view: GraphView) {
    const muted = css('--muted')
    const text = css('--text')
    const g = new Graph({ multi: false, type: 'directed' })
    for (const n of view.nodes) {
      const color = n.type === 'entity' ? muted : n.topicId ? topicColorHex(n.topicId) : text
      const size = n.type === 'topic' ? 10 : n.type === 'note' ? 5 + Math.min(10, Math.sqrt(n.degree) * 2) : 3 + Math.min(8, Math.sqrt(n.degree) * 1.5)
      g.addNode(n.id, { label: n.label, size, color, kind: n.type, x: 0, y: 0 })
    }
    for (const e of view.edges) {
      if (!g.hasNode(e.source) || !g.hasNode(e.target) || g.hasEdge(e.source, e.target)) continue
      g.addEdge(e.source, e.target, {
        size: e.type === 'LINKS_TO' ? 1.6 : 0.7,
        color: e.type === 'LINKS_TO' ? text + 'aa' : muted + '55',
        type: e.type === 'LINKS_TO' ? 'arrow' : 'line',
        label: e.label ?? undefined,
      })
    }

    // Keep node positions stable across refreshes where possible.
    const previous = renderer?.getGraph()
    circular.assign(g, { scale: 100 })
    let known = 0
    g.forEachNode((id, attrs) => {
      if (previous?.hasNode(id)) {
        attrs.x = previous.getNodeAttribute(id, 'x')
        attrs.y = previous.getNodeAttribute(id, 'y')
        known++
      }
    })
    if (g.order > 0) {
      const settings = forceAtlas2.inferSettings(g)
      forceAtlas2.assign(g, { iterations: known === g.order ? 20 : 250, settings: { ...settings, barnesHutOptimize: g.order > 400 } })
    }

    renderer?.kill()
    renderer = new Sigma(g, container, {
      renderEdgeLabels: false,
      labelColor: { color: text },
      labelDensity: 0.6,
      labelRenderedSizeThreshold: 7,
      defaultEdgeType: 'line',
      // Sigma's default hover box is white; draw a theme-aware one instead.
      defaultDrawNodeHover: (ctx, node, settings) => {
        const size = settings.labelSize
        ctx.font = `${settings.labelWeight} ${size}px ${settings.labelFont}`
        const label = node.label ?? ''
        const w = ctx.measureText(label).width + 10
        const h = size + 8
        ctx.fillStyle = css('--panel')
        ctx.strokeStyle = css('--border')
        ctx.beginPath()
        ctx.roundRect(node.x + node.size + 2, node.y - h / 2, w, h, h / 2)
        ctx.fill()
        ctx.stroke()
        ctx.beginPath()
        ctx.arc(node.x, node.y, node.size + 2, 0, Math.PI * 2)
        ctx.fillStyle = node.color
        ctx.fill()
        ctx.fillStyle = text
        ctx.fillText(label, node.x + node.size + 7, node.y + size / 3)
      },
      nodeReducer: (node, attrs) => {
        const res = { ...attrs }
        if (node === app.selectedNoteId) { res.highlighted = true; res.size = attrs.size * 1.4 }
        const sources = app.highlightedNoteIds
        if (sources.size > 0 && !hoveredNode) {
          if (sources.has(node)) { res.highlighted = true; res.size = attrs.size * 1.2; res.zIndex = 1 }
          else if (node !== app.selectedNoteId) { res.color = muted + '55'; res.label = '' }
        }
        if (hoveredNode && hoveredNode !== node && !g.areNeighbors(hoveredNode, node)) { res.color = muted + '44'; res.label = '' }
        return res
      },
      edgeReducer: (edge, attrs) => {
        const res = { ...attrs }
        if (hoveredNode && !g.extremities(edge).includes(hoveredNode)) res.hidden = true
        else if (!hoveredNode && app.highlightedNoteIds.size > 0 && !g.extremities(edge).some(n => app.highlightedNoteIds.has(n))) res.color = muted + '22'
        return res
      },
    })
    renderer.on('enterNode', ({ node }) => { hoveredNode = node; renderer?.refresh() })
    renderer.on('leaveNode', () => { hoveredNode = null; renderer?.refresh() })
    renderer.on('clickNode', async ({ node }) => {
      const kind = g.getNodeAttribute(node, 'kind')
      if (kind === 'note') { entity = null; app.openNote(node) }
      else if (kind === 'entity') entity = await api.entity(node)
    })
    renderer.on('clickStage', () => (entity = null))
  }
</script>

<section class="graph">
  <header>
    <h2>Graph</h2>
    <label><input type="checkbox" bind:checked={filter.notes} /> Notes</label>
    <label><input type="checkbox" bind:checked={filter.entities} /> Entities</label>
    <label><input type="checkbox" bind:checked={filter.topics} /> Topics</label>
    <span class="muted legend">
      <i class="line accent"></i> wikilink <i class="line"></i> mentions / related
    </span>
    {#if app.highlightedNoteIds.size}<span class="sources-chip">{app.highlightedNoteIds.size} answer sources highlighted <button class="ghost" onclick={() => (app.highlightedNoteIds = new Set())}>✕</button></span>{/if}
    {#if data}<span class="muted count">{data.nodes.length} nodes · {data.edges.length} edges</span>{/if}
  </header>
  <div class="stage">
    <div class="sigma" bind:this={container}></div>
    {#if data && data.nodes.length === 0}
      <div class="empty overlay">Nothing to show yet — write a few notes and link them with [[wikilinks]].</div>
    {/if}
    {#if entity}
      <aside class="entity">
        <button class="ghost close" onclick={() => (entity = null)}>✕</button>
        <strong>{entity.entity.name}</strong> <span class="muted">{entity.entity.type}</span>
        <p>{entity.entity.description}</p>
        {#if entity.aliases.length}<p class="muted small">Also: {entity.aliases.join(', ')}</p>{/if}
        <div class="muted small">Mentioned in</div>
        {#each entity.notes as n (n.id)}
          <button class="ghost note" onclick={() => app.openNote(n.id)}>{n.title}</button>
        {/each}
      </aside>
    {/if}
  </div>
</section>

<style>
  .graph { height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { display: flex; align-items: center; gap: 14px; padding: 12px 20px; border-bottom: 1px solid var(--border); flex-wrap: wrap; }
  h2 { margin: 0; font-size: 16px; letter-spacing: -.01em; }
  label { display: flex; align-items: center; gap: 4px; font-size: 13px; }
  .legend { display: flex; align-items: center; gap: 6px; font-size: 12px; }
  .line { display: inline-block; width: 18px; height: 2px; background: var(--muted); }
  .line.accent { background: var(--rod); box-shadow: var(--rod-shadow); height: 3px; border-radius: 2px; }
  .count { margin-left: auto; font-size: 12px; }
  .sources-chip { font-size: 12px; font-weight: 600; border: 1px solid var(--text); border-radius: var(--pill); padding: 1px 3px 1px 10px; display: flex; align-items: center; gap: 6px; }
  .sources-chip::before { content: ''; width: 7px; height: 7px; border-radius: 50%; background: var(--glass); box-shadow: var(--glass-shadow); }
  .sources-chip button { padding: 0 6px; font-size: 11px; }
  .stage { flex: 1; position: relative; min-height: 0; }
  .sigma { position: absolute; inset: 0; }
  .overlay { position: absolute; inset: 0; display: grid; place-items: center; }
  .entity { position: absolute; top: 12px; right: 12px; width: 280px; max-height: calc(100% - 24px); overflow: auto; background: var(--panel); border: 1px solid var(--border); border-radius: 16px; padding: 14px 16px; box-shadow: var(--shadow-md); }
  .entity p { margin: 6px 0; font-size: 13px; }
  .small { font-size: 12px; }
  .close { position: absolute; top: 8px; right: 8px; width: 26px; height: 26px; padding: 0; }
  .note { display: block; width: 100%; text-align: left; padding: 3px 6px; font-size: 13px; }

  @media (max-width: 760px) {
    header { padding: 8px 12px; gap: 6px 12px; }
    h2, .legend { display: none; }
    .count { margin-left: 0; }
    .entity { top: auto; left: 8px; right: 8px; bottom: 8px; width: auto; max-height: 50%; }
    .note { padding: 6px; font-size: 14px; }
  }
</style>
