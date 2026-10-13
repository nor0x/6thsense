<script lang="ts">
  import { onDestroy } from 'svelte'
  import Graph from 'graphology'
  import Sigma from 'sigma'
  import forceAtlas2 from 'graphology-layout-forceatlas2'
  import { circular } from 'graphology-layout'
  import { api, ApiError, type RawGraph, type RawRows, type TableInfo } from '../api'
  import { app } from '../state.svelte'
  import DataGrid from '../components/DataGrid.svelte'

  type Tab = 'tables' | 'graph' | 'sql'
  const TAB_KEY = 'sixthsense.dev.tab'
  const PAGE = 100

  const local = $derived(app.me?.mode === 'local')
  let tab = $state<Tab>(readTab())
  const activeTab = $derived<Tab>(tab === 'sql' && !local ? 'tables' : tab)

  function readTab(): Tab {
    try { const t = localStorage.getItem(TAB_KEY); return t === 'graph' || t === 'sql' ? t : 'tables' } catch { return 'tables' }
  }
  function setTab(t: Tab) {
    tab = t
    try { localStorage.setItem(TAB_KEY, t) } catch { /* ignore */ }
  }

  // ---- inspector drawer
  let inspect = $state<{ title: string; text: string } | null>(null)

  function pick(title: string, value: unknown) {
    let v = value
    if (typeof v === 'string') { try { const p = JSON.parse(v); if (typeof p === 'object' && p !== null) v = p } catch { /* plain text */ } }
    inspect = { title, text: typeof v === 'string' ? v : JSON.stringify(v, null, 2) ?? 'NULL' }
  }

  async function copy() {
    if (!inspect) return
    try { await navigator.clipboard.writeText(inspect.text); app.notify('Copied') } catch { app.notify('Copy failed') }
  }

  const errorText = (e: unknown) => {
    const m = e instanceof ApiError ? e.message : (e as Error).message
    try { const p = JSON.parse(m); return typeof p === 'string' ? p : m } catch { return m }
  }

  // ---- tables
  let tables = $state<TableInfo[]>([])
  let table = $state<string | null>(null)
  let offset = $state(0)
  let page = $state<RawRows | null>(null)
  let tableError = $state<string | null>(null)

  $effect(() => {
    void app.revision
    if (activeTab !== 'tables') return
    api.devTables().then(t => {
      tables = t
      if (!table || !t.some(x => x.name === table)) table = t.find(x => x.name === 'nodes')?.name ?? t[0]?.name ?? null
    }).catch(e => (tableError = errorText(e)))
  })

  $effect(() => {
    void app.revision
    const name = table, off = offset
    if (activeTab !== 'tables' || !name) return
    api.devTable(name, off, PAGE).then(p => { page = p; tableError = null }).catch(e => (tableError = errorText(e)))
  })

  function selectTable(name: string) {
    table = name
    offset = 0
  }

  // ---- sql
  let sql = $state('SELECT name, data FROM nodes LIMIT 50')
  let result = $state<RawRows | null>(null)
  let sqlError = $state<string | null>(null)
  let running = $state(false)

  async function run() {
    running = true
    try { result = await api.devQuery(sql); sqlError = null }
    catch (e) { sqlError = errorText(e); result = null }
    finally { running = false }
  }

  function sqlKey(e: KeyboardEvent) {
    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); run() }
  }

  // ---- raw graph
  let container = $state<HTMLDivElement>()
  let renderer: Sigma | null = null
  let graph = $state<RawGraph | null>(null)
  let hiddenLabels = $state<Set<string>>(new Set())
  let hovered: string | null = null

  const allLabels = $derived([...new Set((graph?.nodes ?? []).flatMap(n => n.labels.length ? n.labels : ['(none)']))].sort())
  const firstLabel = (labels: string[]) => labels[0] ?? '(none)'

  $effect(() => {
    void app.revision
    if (activeTab !== 'graph') return
    api.devGraph().then(g => (graph = g)).catch(e => app.notify(`Graph failed: ${errorText(e)}`))
  })

  $effect(() => {
    void app.resolvedTheme
    const hidden = hiddenLabels
    if (activeTab === 'graph' && graph && container) build(graph, container, hidden)
  })

  $effect(() => {
    if (activeTab !== 'graph') { renderer?.kill(); renderer = null }
  })

  onDestroy(() => renderer?.kill())

  function toggleLabel(label: string) {
    const next = new Set(hiddenLabels)
    if (!next.delete(label)) next.add(label)
    hiddenLabels = next
  }

  const css = (name: string) => getComputedStyle(document.documentElement).getPropertyValue(name).trim() || '#888'

  function build(view: RawGraph, el: HTMLDivElement, hidden: Set<string>) {
    const muted = css('--muted')
    const text = css('--text')
    const style: Record<string, { color: string; size: number }> = {
      Note: { color: text, size: 6 },
      Topic: { color: text, size: 9 },
      Entity: { color: muted, size: 4 },
      Chunk: { color: muted + '88', size: 2.5 },
    }
    const g = new Graph({ multi: true, type: 'directed' })
    for (const n of view.nodes) {
      const label = firstLabel(n.labels)
      if (hidden.has(label)) continue
      const s = style[label] ?? { color: muted, size: 4 }
      g.addNode(n.id, { label: n.name ?? n.id, size: s.size, color: s.color, x: 0, y: 0 })
    }
    for (const e of view.edges) {
      if (!g.hasNode(e.from) || !g.hasNode(e.to)) continue
      g.addEdgeWithKey(e.id, e.from, e.to, { size: 0.8, color: muted + '66', type: 'arrow', label: e.name ?? undefined })
    }

    const previous = renderer?.getGraph()
    circular.assign(g, { scale: 100 })
    let known = 0
    g.forEachNode((id, attrs) => {
      if (previous?.hasNode(id)) { attrs.x = previous.getNodeAttribute(id, 'x'); attrs.y = previous.getNodeAttribute(id, 'y'); known++ }
    })
    if (g.order > 0) {
      const settings = forceAtlas2.inferSettings(g)
      forceAtlas2.assign(g, { iterations: known === g.order ? 20 : 250, settings: { ...settings, barnesHutOptimize: g.order > 400 } })
    }

    renderer?.kill()
    renderer = new Sigma(g, el, {
      renderEdgeLabels: true,
      enableEdgeEvents: true,
      labelColor: { color: text },
      edgeLabelColor: { color: muted },
      edgeLabelSize: 10,
      labelDensity: 0.5,
      labelRenderedSizeThreshold: 8,
      defaultEdgeType: 'arrow',
      nodeReducer: (node, attrs) => {
        if (hovered && hovered !== node && !g.areNeighbors(hovered, node)) return { ...attrs, color: muted + '33', label: '' }
        return attrs
      },
      edgeReducer: (edge, attrs) => {
        if (hovered && !g.extremities(edge).includes(hovered)) return { ...attrs, hidden: true }
        return hovered ? attrs : { ...attrs, label: '' }
      },
    })
    const byNode = new Map(view.nodes.map(n => [n.id, n]))
    const byEdge = new Map(view.edges.map(e => [e.id, e]))
    renderer.on('enterNode', ({ node }) => { hovered = node; renderer?.refresh() })
    renderer.on('leaveNode', () => { hovered = null; renderer?.refresh() })
    renderer.on('clickNode', ({ node }) => { const n = byNode.get(node); if (n) pick(`node ${firstLabel(n.labels)} · ${n.name ?? n.id}`, n) })
    renderer.on('clickEdge', ({ edge }) => { const e = byEdge.get(edge); if (e) pick(`edge ${e.name ?? ''} · ${e.id}`, e) })
    renderer.on('clickStage', () => (inspect = null))
  }
</script>

<section class="dev">
  <header>
    <h2>Developer</h2>
    <div class="seg">
      <button class:active={activeTab === 'tables'} onclick={() => setTab('tables')}>Tables</button>
      <button class:active={activeTab === 'graph'} onclick={() => setTab('graph')}>Graph</button>
      {#if local}<button class:active={activeTab === 'sql'} onclick={() => setTab('sql')}>SQL</button>{/if}
    </div>
    <span class="muted small note">Read-only · exactly as stored in the knowledge file</span>
  </header>

  <div class="body">
    {#if activeTab === 'tables'}
      <div class="tables">
        <aside class="list">
          {#each tables as t (t.name)}
            <button class="ghost item" class:is-active={t.name === table} onclick={() => selectTable(t.name)} title={t.columns.map(c => `${c.name} ${c.type}`).join('\n')}>
              <span class="name">{t.name}</span><span class="muted">{t.rowCount}</span>
            </button>
          {/each}
        </aside>
        <div class="rows">
          {#if tableError}<div class="error">{tableError}</div>
          {:else if page}
            <div class="pager small">
              <span class="muted">{page.total === 0 ? 0 : offset + 1}–{offset + page.rows.length} of {page.total}</span>
              <button class="ghost" disabled={offset === 0} onclick={() => (offset = Math.max(0, offset - PAGE))}>‹ Prev</button>
              <button class="ghost" disabled={offset + PAGE >= page.total} onclick={() => (offset += PAGE)}>Next ›</button>
            </div>
            <DataGrid columns={page.columns} rows={page.rows} {offset} onpick={pick} />
          {/if}
        </div>
      </div>
    {:else if activeTab === 'graph'}
      <div class="graph">
        <div class="filters small">
          {#each allLabels as l (l)}
            <label><input type="checkbox" checked={!hiddenLabels.has(l)} onchange={() => toggleLabel(l)} /> {l}</label>
          {/each}
          {#if graph}<span class="muted count">{graph.nodes.length} nodes · {graph.edges.length} edges · hover a node to see edge names</span>{/if}
        </div>
        <div class="sigma" bind:this={container}></div>
      </div>
    {:else}
      <div class="sql">
        <textarea bind:value={sql} onkeydown={sqlKey} spellcheck="false" rows="5"></textarea>
        <div class="pager small">
          <button class="primary" onclick={run} disabled={running}>Run</button>
          <kbd>Ctrl Enter</kbd>
          {#if result}<span class="muted">{result.rows.length} rows · {result.elapsedMs} ms{result.truncated ? ' · truncated' : ''}</span>{/if}
        </div>
        {#if sqlError}<div class="error">{sqlError}</div>
        {:else if result}<DataGrid columns={result.columns} rows={result.rows} onpick={pick} />{/if}
      </div>
    {/if}

    {#if inspect}
      <aside class="inspect">
        <div class="inspect-head">
          <strong class="small">{inspect.title}</strong>
          <button class="ghost small" onclick={copy}>Copy</button>
          <button class="ghost close" onclick={() => (inspect = null)}>✕</button>
        </div>
        <pre>{inspect.text}</pre>
      </aside>
    {/if}
  </div>
</section>

<style>
  .dev { height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { display: flex; align-items: center; gap: 14px; padding: 12px 20px; border-bottom: 1px solid var(--border); flex-wrap: wrap; }
  h2 { margin: 0; font-size: 16px; letter-spacing: -.01em; }
  .note { margin-left: auto; }
  .small { font-size: 12px; }
  .body { flex: 1; min-height: 0; position: relative; display: flex; }
  .tables { display: flex; flex: 1; min-width: 0; }
  .list { width: 210px; flex-shrink: 0; border-right: 1px solid var(--border); overflow: auto; padding: 8px; display: flex; flex-direction: column; gap: 1px; }
  .item { display: flex; align-items: center; gap: 8px; padding: 4px 10px; font-family: var(--mono); font-size: 12px; text-align: left; }
  .item .name { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .rows, .sql { flex: 1; min-width: 0; display: flex; flex-direction: column; min-height: 0; }
  .sql { padding: 12px 0 0; }
  .sql textarea { margin: 0 16px; font-family: var(--mono); font-size: 13px; resize: vertical; }
  .pager { display: flex; align-items: center; gap: 8px; padding: 8px 16px; }
  .pager button { padding: 3px 10px; font-size: 12px; }
  .error { margin: 12px 16px; padding: 10px 14px; border: 1px solid var(--text); border-radius: var(--radius); font-family: var(--mono); font-size: 12px; white-space: pre-wrap; }
  .graph { flex: 1; min-width: 0; display: flex; flex-direction: column; }
  .filters { display: flex; align-items: center; gap: 14px; padding: 8px 20px; flex-wrap: wrap; }
  .filters label { display: flex; align-items: center; gap: 4px; }
  .count { margin-left: auto; }
  .sigma { flex: 1; min-height: 0; position: relative; }
  .inspect { position: absolute; top: 12px; right: 12px; bottom: 12px; width: min(460px, calc(100% - 24px)); display: flex; flex-direction: column; background: var(--panel); border: 1px solid var(--border); border-radius: 16px; box-shadow: var(--shadow-md); z-index: 3; }
  .inspect-head { display: flex; align-items: center; gap: 6px; padding: 10px 10px 8px 16px; border-bottom: 1px solid var(--border); }
  .inspect-head strong { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-family: var(--mono); }
  .inspect-head button { padding: 3px 10px; }
  .close { width: 26px; height: 26px; padding: 0 !important; }
  pre { margin: 0; padding: 12px 16px; overflow: auto; flex: 1; font-family: var(--mono); font-size: 12px; white-space: pre-wrap; overflow-wrap: anywhere; }

  /* Phones: the table list becomes a scrolling strip above the rows. */
  @media (max-width: 760px) {
    header { padding: 8px 12px; gap: 8px 12px; }
    h2 { display: none; }
    .note { margin-left: 0; }
    .tables { flex-direction: column; }
    .list { width: auto; flex-direction: row; overflow-x: auto; overflow-y: hidden; border-right: 0; border-bottom: 1px solid var(--border); padding: 6px 8px; gap: 4px; flex-shrink: 0; }
    .item { flex-shrink: 0; }
    .item .name { overflow: visible; }
    .filters { padding: 8px 12px; }
    .sql textarea { margin: 0 12px; }
    .inspect { left: 8px; right: 8px; top: 8px; bottom: 8px; width: auto; }
  }
</style>
