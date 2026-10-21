<script lang="ts">
  import { untrack } from 'svelte'
  import Graph from 'graphology'
  import forceAtlas2 from 'graphology-layout-forceatlas2'
  import { circular } from 'graphology-layout'
  import { api, type EntityDetail, type GraphNode, type GraphView } from '../api'
  import { app, topicHue } from '../state.svelte'
  import { Camera } from '../camera.svelte'
  import { glassId, glassRim, hsl } from '../glass'
  import GlassDefs from '../components/GlassDefs.svelte'

  const FILTER_KEY = 'sixthsense.graph.filter'
  /** The layout is scaled into a square of this many SVG units. */
  const WORLD = 1000
  const MAX_LABELS = 160

  interface Orb extends GraphNode { x: number; y: number; r: number; hue: number | null; rank: number }
  interface Link {
    key: string; type: string; label: string | null; source: Orb; target: Orb
    /** SVG path between the two rims, the label anchor, and the direction at the target (for the arrowhead). */
    d: string; mx: number; my: number; x2: number; y2: number; ux: number; uy: number
  }
  interface Box { x: number; y: number; w: number; h: number }
  interface Tag extends Box { key: string; text: string; fs: number; weight: number; kind: 'node' | 'edge' | 'topic' }

  let data = $state<GraphView | null>(null)
  let filter = $state(readFilter())
  let orbs = $state.raw<Orb[]>([])
  let links = $state.raw<Link[]>([])
  let hovered = $state<string | null>(null)
  let hoveredLink = $state.raw<Link | null>(null)
  /** The clicked orb: its connections stay labelled and are listed in the side card. */
  let pinned = $state<string | null>(null)
  let entity = $state<EntityDetail | null>(null)
  let stageW = $state(0)
  let stageH = $state(0)
  /** Layout positions by node id, so refreshes only nudge what's already placed. */
  let positions = new Map<string, { x: number; y: number }>()
  let fitted = false
  /** Re-fit when the stage resizes (e.g. the note panel opens), until the user moves the camera. */
  let autoFit = true

  const camera = new Camera({ min: WORLD / 400, max: WORLD * 4 }, () => (autoFit = false))
  camera.view = [WORLD / 2, WORLD / 2, WORLD * 1.1]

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

  $effect(() => {
    if (data) layout(data)
  })

  // The stage has no size until it's laid out; fit the camera once it has, and again when it resizes.
  $effect(() => {
    if (!stageW || !stageH || !orbs.length) return
    if (!fitted || untrack(() => autoFit)) { fitted = true; fit(false) }
  })

  // ---- layout

  function layout(view: GraphView) {
    const g = new Graph({ multi: false, type: 'directed' })
    for (const n of view.nodes) g.addNode(n.id, { x: 0, y: 0 })
    for (const e of view.edges) if (g.hasNode(e.source) && g.hasNode(e.target) && !g.hasEdge(e.source, e.target)) g.addEdge(e.source, e.target)
    circular.assign(g, { scale: 100 })
    let known = 0
    g.forEachNode(id => {
      const p = positions.get(id)
      if (p) { g.mergeNodeAttributes(id, p); known++ }
    })
    if (g.order > 0) {
      const settings = forceAtlas2.inferSettings(g)
      forceAtlas2.assign(g, { iterations: known === g.order ? 20 : 250, settings: { ...settings, barnesHutOptimize: g.order > 400 } })
    }
    const placedBefore = positions.size
    positions = new Map()
    g.forEachNode((id, a) => positions.set(id, { x: a.x, y: a.y }))

    // Scale into the WORLD square; orbs are sized against the average spacing so dense graphs don't overlap.
    const ps = [...positions.values()]
    const minX = Math.min(...ps.map(p => p.x)), maxX = Math.max(...ps.map(p => p.x))
    const minY = Math.min(...ps.map(p => p.y)), maxY = Math.max(...ps.map(p => p.y))
    const s = WORLD / Math.max(maxX - minX, maxY - minY, 1e-6)
    const unit = Math.min(10, WORLD / Math.sqrt(Math.max(1, ps.length)) / 12)
    const byId = new Map<string, Orb>()
    const next = view.nodes.map(n => {
      const p = positions.get(n.id)!
      const r = n.type === 'topic' ? unit * 3.4 : n.type === 'note' ? unit * (1.5 + Math.min(1.5, Math.sqrt(n.degree) * 0.3)) : unit * (0.75 + Math.min(0.9, Math.sqrt(n.degree) * 0.22))
      const hue = n.type === 'entity' || !n.topicId ? null : topicHue(n.topicId)
      const rank = (n.type === 'topic' ? 3e6 : n.type === 'note' ? 2e6 : 1e6) + n.degree
      const orb: Orb = { ...n, x: (p.x - minX) * s + (WORLD - (maxX - minX) * s) / 2, y: (p.y - minY) * s + (WORLD - (maxY - minY) * s) / 2, r, hue, rank }
      byId.set(n.id, orb)
      return orb
    })

    const seen = new Set<string>()
    const pairs = new Set(view.edges.map(e => `${e.source}|${e.target}`))
    const nextLinks: Link[] = []
    for (const e of view.edges) {
      const source = byId.get(e.source), target = byId.get(e.target)
      const key = `${e.source}|${e.target}|${e.type}`
      if (!source || !target || source === target || seen.has(key)) continue
      seen.add(key)
      // Links both ways bend apart instead of drawing on top of each other.
      nextLinks.push(geometry(key, e.type, e.label, source, target, pairs.has(`${e.target}|${e.source}`) ? 0.18 : 0))
    }
    orbs = next
    links = nextLinks
    if (fitted && positions.size !== placedBefore) fit()
  }

  function geometry(key: string, type: string, label: string | null, source: Orb, target: Orb, bend: number): Link {
    const dx = target.x - source.x, dy = target.y - source.y
    // Control point of a quadratic curve, pushed sideways by `bend` of the length (0: a straight line).
    const cx = (source.x + target.x) / 2 - dy * bend, cy = (source.y + target.y) / 2 + dx * bend
    const toward = (from: Orb, x: number, y: number, by: number) => {
      const len = Math.hypot(x - from.x, y - from.y) || 1
      return { x: from.x + ((x - from.x) / len) * by, y: from.y + ((y - from.y) / len) * by, ux: (from.x - x) / len, uy: (from.y - y) / len }
    }
    const a = toward(source, cx, cy, source.r)
    const b = toward(target, cx, cy, target.r + 0.6)
    const d = bend ? `M${a.x},${a.y}Q${cx},${cy} ${b.x},${b.y}` : `M${a.x},${a.y}L${b.x},${b.y}`
    return { key, type, label, source, target, d, mx: (a.x + 2 * cx + b.x) / 4, my: (a.y + 2 * cy + b.y) / 4, x2: b.x, y2: b.y, ux: b.ux, uy: b.uy }
  }

  // ---- camera

  /** Screen pixels per SVG unit. */
  const px = $derived(Math.min(stageW, stageH) / camera.view[2] || 1)

  function fit(animate = true) {
    if (!orbs.length) return
    autoFit = true
    const minX = Math.min(...orbs.map(o => o.x - o.r)), maxX = Math.max(...orbs.map(o => o.x + o.r))
    const minY = Math.min(...orbs.map(o => o.y - o.r)), maxY = Math.max(...orbs.map(o => o.y + o.r + 4))
    const W = stageW || WORLD, H = stageH || WORLD
    // Leave room for the labels beside the outermost orbs.
    const mx = Math.min(140, W * 0.15), my = Math.min(36, H * 0.08)
    const scale = Math.min((W - 2 * mx) / Math.max(maxX - minX, 1), (H - 2 * my) / Math.max(maxY - minY, 1))
    camera.moveTo([(minX + maxX) / 2, (minY + maxY) / 2, Math.min(W, H) / scale], animate)
  }

  // ---- focus: the hovered orb, else the pinned one, with its neighbours

  const byId = $derived(new Map(orbs.map(o => [o.id, o])))
  const focusId = $derived(hovered ?? pinned)
  const neighbours = $derived.by(() => {
    if (hoveredLink) return new Set([hoveredLink.source.id, hoveredLink.target.id])
    if (!focusId) return null
    const set = new Set([focusId])
    for (const l of links) {
      if (l.source.id === focusId) set.add(l.target.id)
      else if (l.target.id === focusId) set.add(l.source.id)
    }
    return set
  })

  const active = (l: Link) => l === hoveredLink || (!!focusId && (l.source.id === focusId || l.target.id === focusId))
  function dimOrb(o: Orb) {
    if (neighbours) return !neighbours.has(o.id)
    const sources = app.highlightedNoteIds
    return sources.size > 0 && !sources.has(o.id) && o.id !== app.selectedNoteId
  }
  function dimLink(l: Link) {
    if (hoveredLink) return l !== hoveredLink
    if (focusId) return !active(l)
    const sources = app.highlightedNoteIds
    return sources.size > 0 && !sources.has(l.source.id) && !sources.has(l.target.id)
  }

  // ---- how things connect

  const TYPE_ORDER = ['LINKS_TO', 'MENTIONS', 'RELATED_TO', 'IN_TOPIC', 'SUBTOPIC_OF']
  const FORWARD: Record<string, string> = { LINKS_TO: 'links to', MENTIONS: 'mentions', RELATED_TO: 'related to', IN_TOPIC: 'in topic', SUBTOPIC_OF: 'subtopic of' }
  const BACKWARD: Record<string, string> = { LINKS_TO: 'linked from', MENTIONS: 'mentioned in', RELATED_TO: 'related to', IN_TOPIC: 'contains', SUBTOPIC_OF: 'has subtopic' }
  const described = (l: Link) => l.type === 'RELATED_TO' && !!l.label?.trim()
  /** How the source relates to the target, e.g. "links to", "mentions", or the extracted description of a relation. */
  const relation = (l: Link, from = l.source) =>
    described(l) ? l.label!.trim() : ((from === l.source ? FORWARD : BACKWARD)[l.type] ?? l.type.toLowerCase().replaceAll('_', ' '))
  const linkClass = (l: Link) => l.type.toLowerCase().replaceAll('_', '-')
  const linkHue = (l: Link) => (l.type === 'IN_TOPIC' || l.type === 'SUBTOPIC_OF' ? hsl(l.target.hue, 58, 52) : null)

  /** Links out of focus, merged into one path per style so that big graphs stay quick to pan and zoom. */
  const layers = $derived.by(() => {
    const groups = new Map<string, { key: string; cls: string; dim: boolean; stroke: string | null; d: string; links: Link[] }>()
    for (const l of links) {
      if (active(l)) continue
      const cls = linkClass(l), dim = dimLink(l), stroke = linkHue(l)
      const key = `${cls}|${dim}|${stroke}`
      let g = groups.get(key)
      if (!g) groups.set(key, (g = { key, cls, dim, stroke, d: '', links: [] }))
      g.d += l.d
      g.links.push(l)
    }
    return [...groups.values()]
  })

  /** An arrowhead at the target end, a constant size on screen. */
  function arrowPath(l: Link) {
    const len = 7 / px, w = 3.2 / px
    return `M${l.x2},${l.y2}L${l.x2 + l.ux * len - l.uy * w},${l.y2 + l.uy * len + l.ux * w}L${l.x2 + l.ux * len + l.uy * w},${l.y2 + l.uy * len - l.ux * w}Z`
  }

  const details = $derived.by(() => {
    const orb = pinned ? byId.get(pinned) : null
    if (!orb) return null
    const groups = new Map<string, { out: boolean; text: string; quoted: boolean; order: number; others: Orb[] }>()
    for (const l of links) {
      const out = l.source === orb
      if (!out && l.target !== orb) continue
      const text = relation(l, orb)
      const key = `${out}|${l.type}|${text}`
      let g = groups.get(key)
      if (!g) groups.set(key, (g = { out, text, quoted: described(l), order: TYPE_ORDER.indexOf(l.type) * 2 + (out ? 0 : 1), others: [] }))
      g.others.push(out ? l.target : l.source)
    }
    const list = [...groups.values()].sort((a, b) => a.order - b.order)
    return { orb, groups: list, count: list.reduce((s, g) => s + g.others.length, 0) }
  })

  async function pin(o: Orb, center = false) {
    pinned = o.id
    if (center) { autoFit = false; camera.moveTo([o.x, o.y, camera.view[2]]) }
    if (o.type === 'note') { entity = null; app.openNote(o.id) }
    else if (o.type === 'entity') {
      entity = null
      const detail = await api.entity(o.id)
      if (pinned === o.id) entity = detail
    } else entity = null
  }

  function unpin() { pinned = null; entity = null }

  // ---- labels: frosted pills placed greedily by importance, skipping any that would overlap

  let measure: CanvasRenderingContext2D | null = null
  let fontFamily = ''
  const widths = new Map<string, number>()
  function textWidth(text: string, fs: number, weight: number) {
    const key = `${weight} ${fs}|${text}`
    let w = widths.get(key)
    if (w === undefined) {
      measure ??= document.createElement('canvas').getContext('2d')
      fontFamily ||= getComputedStyle(document.body).fontFamily
      if (measure) { measure.font = `${weight} ${fs}px ${fontFamily}`; w = measure.measureText(text).width }
      else w = text.length * fs * 0.56
      widths.set(key, w)
    }
    return w
  }
  const clip = (s: string, max: number) => (s.length > max ? s.slice(0, max - 1).trimEnd() + '…' : s)

  const ranked = $derived([...orbs].sort((a, b) => b.rank - a.rank))

  const tags = $derived.by(() => {
    const out: Tag[] = []
    const [cx, cy] = camera.view
    const hw = (stageW || WORLD) / px / 2, hh = (stageH || WORLD) / px / 2
    const pad = 3 / px
    const onScreen = (b: Box) => b.x < cx + hw && b.x + b.w > cx - hw && b.y < cy + hh && b.y + b.h > cy - hh
    const hits = (t: Box, o: Box) => t.x < o.x + o.w + pad && t.x + t.w + pad > o.x && t.y < o.y + o.h + pad && t.y + t.h + pad > o.y
    // Labels keep clear of other labels and, where they can, of the orbs too.
    // Orbs are bucketed in a grid so big graphs don't check every label against every orb.
    const cell = 64 / px
    const grid = new Map<string, Box[]>()
    const cells = (b: Box, fn: (key: string) => void) => {
      for (let i = Math.floor((b.x - pad) / cell); i <= Math.floor((b.x + b.w + pad) / cell); i++)
        for (let j = Math.floor((b.y - pad) / cell); j <= Math.floor((b.y + b.h + pad) / cell); j++) fn(`${i},${j}`)
    }
    for (const o of orbs) {
      if (dimOrb(o) || o.r * px < 2) continue
      const b = { x: o.x - o.r * 0.8, y: o.y - o.r * 0.8, w: o.r * 1.6, h: o.r * 1.6 }
      if (onScreen(b)) cells(b, k => { const list = grid.get(k); if (list) list.push(b); else grid.set(k, [b]) })
    }
    const coversOrb = (t: Box) => { let hit = false; cells(t, k => { hit ||= !!grid.get(k)?.some(o => hits(t, o)) }); return hit }
    const free = (t: Tag, strict: boolean) => onScreen(t) && !out.some(o => hits(t, o)) && (!strict || !coversOrb(t))
    /** strict: only where it covers nothing; lenient: may cover orbs; force: wherever it can't be avoided. */
    const place = (options: Tag[], mode: 'strict' | 'lenient' | 'force') => {
      const t = options.find(o => free(o, true)) ?? (mode === 'strict' ? undefined : options.find(o => free(o, false)) ?? (mode === 'force' ? options[0] : undefined))
      if (t) out.push(t)
    }

    /** Below the orb, else above, right or left of it. */
    const nodeTags = (o: Orb, full: boolean): Tag[] => {
      const kind = o.type === 'topic' ? 'topic' : 'node'
      const fs = o.type === 'topic' ? 13 : o.type === 'note' ? 12 : 11
      const weight = o.type === 'topic' ? 640 : o.type === 'note' ? 540 : 460
      const text = full ? o.label : clip(o.label, 40)
      const w = (textWidth(text, fs, weight) + fs * 1.2) / px, h = (fs * 1.75) / px
      const gap = 3 / px
      const tag = (x: number, y: number): Tag => ({ key: o.id, x, y, w, h, text, fs, weight, kind })
      return [
        tag(o.x - w / 2, o.y + o.r + gap),
        tag(o.x - w / 2, o.y - o.r - gap - h),
        tag(o.x + o.r + gap * 2, o.y - h / 2),
        tag(o.x - o.r - gap * 2 - w, o.y - h / 2),
      ]
    }
    const edgeTag = (l: Link): Tag => {
      const text = clip(relation(l), 34), fs = 11, weight = 500
      const w = (textWidth(text, fs, weight) + fs) / px, h = (fs * 1.6) / px
      return { key: `edge:${l.key}`, x: l.mx - w / 2, y: l.my - h / 2, w, h, text, fs, weight, kind: 'edge' }
    }

    const focus = focusId ? byId.get(focusId) : null
    if (focus) place(nodeTags(focus, true), 'force')
    // Extracted descriptions say the most, then wikilinks; short links may have to go without.
    const weight = (l: Link) => (described(l) ? 0 : l.type === 'LINKS_TO' ? 1 : 2)
    for (const l of links.filter(active).sort((a, b) => weight(a) - weight(b))) place([edgeTag(l)], 'lenient')
    if (hoveredLink) { place(nodeTags(hoveredLink.source, true), 'lenient'); place(nodeTags(hoveredLink.target, true), 'lenient') }
    const wanted = (o: Orb) => !dimOrb(o) && o !== focus && o.r * px >= (o.type === 'entity' ? 4.5 : 3)
    // Neighbours, notes and topics may sit over an orb rather than go unlabelled; other entities only take free space.
    const mode = (o: Orb) => (o.type === 'entity' ? 'strict' : 'lenient')
    if (neighbours) for (const o of ranked) if (neighbours.has(o.id) && wanted(o)) place(nodeTags(o, false), 'lenient')
    for (const o of ranked) {
      if (out.length >= MAX_LABELS) break
      if (!neighbours?.has(o.id) && wanted(o)) place(nodeTags(o, false), mode(o))
    }
    return out
  })

  // ---- orbs

  const uid = $props.id()
  const dark = $derived(app.resolvedTheme === 'dark')
  const hues = $derived([...new Set([null, ...orbs.map(o => o.hue)])])
  const fill = (o: Orb) => `url(#${glassId(uid, o.type === 'topic' ? 'bubble' : 'bead', o.hue)})`
</script>

<section class="graph">
  <header>
    <h2>Graph</h2>
    <label><input type="checkbox" bind:checked={filter.notes} /> Notes</label>
    <label><input type="checkbox" bind:checked={filter.entities} /> Entities</label>
    <label><input type="checkbox" bind:checked={filter.topics} /> Topics</label>
    <span class="muted legend">
      <span><svg viewBox="0 0 22 8"><path class="link links-to" d="M1,4H15" /><path class="arrow links-to" d="M21,4L14,.8V7.2Z" /></svg>links to</span>
      <span><svg viewBox="0 0 22 8"><path class="link mentions" d="M1,4H21" /></svg>mentions</span>
      <span><svg viewBox="0 0 22 8"><path class="link related-to" d="M1,4H21" /></svg>related</span>
      {#if filter.topics}<span><svg viewBox="0 0 22 8"><path class="link in-topic" d="M1,4H21" /></svg>in topic</span>{/if}
    </span>
    {#if app.highlightedNoteIds.size}<span class="sources-chip">{app.highlightedNoteIds.size} answer sources highlighted <button class="ghost" onclick={() => (app.highlightedNoteIds = new Set())}>✕</button></span>{/if}
    {#if data}<span class="muted count">{data.nodes.length} nodes · {data.edges.length} edges</span>{/if}
    <button class="ghost fit" onclick={() => fit()} title="Fit the whole graph">Fit</button>
  </header>

  <div class="stage" bind:clientWidth={stageW} bind:clientHeight={stageH}>
    <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
    <svg
      bind:this={camera.svg}
      viewBox={camera.viewBox}
      preserveAspectRatio="xMidYMid meet"
      role="img"
      aria-label="Knowledge graph"
      class:dragging={camera.panning}
      style:--u={1 / px}
      onwheel={camera.onwheel}
      onpointerdown={camera.onpointerdown}
      onpointermove={camera.onpointermove}
      onpointerup={camera.onpointerup}
      onpointercancel={camera.onpointerup}
      onclickcapture={camera.onclickcapture}
      onclick={unpin}
    >
      <defs><GlassDefs {uid} {hues} {dark} /></defs>

      <g class="links">
        {#each layers as g (g.key)}
          <path class="link {g.cls}" class:dim={g.dim} d={g.d} style:stroke={g.stroke} />
          {#if g.cls === 'links-to'}<path class="arrow links-to" class:dim={g.dim} d={g.links.map(arrowPath).join('')} />{/if}
        {/each}
        {#each links.filter(active) as l (l.key)}
          <path class="link active {linkClass(l)}" d={l.d} style:stroke={linkHue(l)} />
          <path class="arrow active {linkClass(l)}" d={arrowPath(l)} style:fill={linkHue(l)} />
        {/each}
        {#each links as l (l.key)}
          <path class="hit" d={l.d} role="presentation" onmouseenter={() => (hoveredLink = l)} onmouseleave={() => (hoveredLink = null)} />
        {/each}
      </g>

      {#each orbs as o (o.id)}
        <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
        <circle
          cx={o.x} cy={o.y} r={o.r}
          fill={fill(o)}
          class={o.type}
          class:dim={dimOrb(o)}
          class:focus={o.id === focusId}
          class:selected={o.id === app.selectedNoteId}
          class:highlight={app.highlightedNoteIds.has(o.id)}
          style:--rim={glassRim(o.hue, dark)}
          onclick={e => { e.stopPropagation(); pin(o) }}
          onmouseenter={() => (hovered = o.id)}
          onmouseleave={() => (hovered = null)}
        />
      {/each}

      {#each tags as t (t.key)}
        <g class="tag {t.kind}">
          <rect x={t.x} y={t.y} width={t.w} height={t.h} rx={t.h / 2} />
          <text x={t.x + t.w / 2} y={t.y + t.h / 2} font-size={t.fs / px} font-weight={t.weight}>{t.text}</text>
        </g>
      {/each}
    </svg>

    {#if data && data.nodes.length === 0}
      <div class="empty overlay">Nothing to show yet — write a few notes and link them with [[wikilinks]].</div>
    {/if}

    {#if details}
      {@const o = details.orb}
      <aside class="card">
        <button class="ghost close" onclick={unpin} aria-label="Close">✕</button>
        <div class="title">
          <svg class="orb" viewBox="-1 -1 2 2"><circle r="1" fill={fill(o)} /></svg>
          <strong>{o.label}</strong>
        </div>
        <div class="muted small kind">{o.type === 'entity' ? (entity?.entity.type ?? o.subType ?? 'entity') : o.type}</div>
        {#if entity && o.type === 'entity'}
          {#if entity.entity.description}<p>{entity.entity.description}</p>{/if}
          {#if entity.aliases.length}<p class="muted small">Also: {entity.aliases.join(', ')}</p>{/if}
        {/if}
        <div class="muted small heading">{details.count ? `${details.count} connection${details.count === 1 ? '' : 's'}` : 'Not connected to anything yet'}</div>
        {#each details.groups as g (`${g.out}|${g.order}|${g.text}`)}
          <div class="group">
            <div class="rel"><span class="dir">{g.out ? '→' : '←'}</span><span class:quoted={g.quoted}>{g.text}</span></div>
            <div class="others">
              {#each g.others as other (other.id)}
                <button
                  class="chip"
                  title={g.out ? `${o.label} ${g.text} ${other.label}` : g.quoted ? `${other.label} ${g.text} ${o.label}` : `${o.label} ${g.text} ${other.label}`}
                  onclick={() => pin(other, true)}
                  onmouseenter={() => (hovered = other.id)}
                  onmouseleave={() => (hovered = null)}
                >
                  <svg class="orb" viewBox="-1 -1 2 2"><circle r="1" fill={fill(other)} /></svg><span class="name">{other.label}</span>
                </button>
              {/each}
            </div>
          </div>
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
  .legend { display: flex; align-items: center; gap: 12px; font-size: 12px; }
  .legend > span { display: flex; align-items: center; gap: 5px; }
  .legend svg { width: 22px; height: 8px; overflow: visible; --u: 1; }
  .count { margin-left: auto; font-size: 12px; }
  .fit { height: 26px; padding: 0 10px; font-size: 12px; border-radius: var(--pill); }
  .sources-chip { font-size: 12px; font-weight: 600; border: 1px solid var(--text); border-radius: var(--pill); padding: 1px 3px 1px 10px; display: flex; align-items: center; gap: 6px; }
  .sources-chip::before { content: ''; width: 7px; height: 7px; border-radius: 50%; background: var(--glass); box-shadow: var(--glass-shadow); }
  .sources-chip button { padding: 0 6px; font-size: 11px; }
  .stage { flex: 1; position: relative; min-height: 0; overflow: hidden; }
  .stage > svg { position: absolute; inset: 0; width: 100%; height: 100%; display: block; touch-action: none; user-select: none; cursor: grab; }
  .stage > svg.dragging, .stage > svg.dragging circle { cursor: grabbing; }
  .overlay { position: absolute; inset: 0; display: grid; place-items: center; pointer-events: none; }

  /* Connections: wikilinks are the blue glass, mentions faint, extracted relations dashed, topic membership dotted in the topic's hue. */
  .link { fill: none; stroke: var(--muted); stroke-width: calc(var(--u) * 1px); stroke-opacity: .4; }
  .link.links-to { stroke: var(--accent); stroke-width: calc(var(--u) * 1.6px); stroke-opacity: .7; }
  .link.related-to { stroke-width: calc(var(--u) * 1.2px); stroke-opacity: .6; stroke-dasharray: calc(var(--u) * 5px) calc(var(--u) * 3.5px); }
  .link.in-topic, .link.subtopic-of { stroke-width: calc(var(--u) * 1.3px); stroke-opacity: .5; stroke-dasharray: calc(var(--u) * 1.5px) calc(var(--u) * 3px); stroke-linecap: round; }
  .legend .link.in-topic { stroke: var(--muted); }
  .link.active { stroke-opacity: .95; stroke-width: calc(var(--u) * 1.6px); }
  .link.mentions.active, .link.related-to.active { stroke: var(--text); stroke-opacity: .55; }
  .link.links-to.active { stroke-width: calc(var(--u) * 2.2px); }
  .link.dim { stroke-opacity: .06; }
  .arrow { fill: var(--muted); fill-opacity: .7; stroke: none; }
  .arrow.links-to { fill: var(--accent); fill-opacity: .8; }
  .arrow.active { fill-opacity: 1; }
  .arrow.mentions.active, .arrow.related-to.active { fill: var(--text); fill-opacity: .6; }
  .arrow.dim { fill-opacity: .06; }
  .hit { fill: none; stroke: transparent; stroke-width: calc(var(--u) * 10px); pointer-events: stroke; cursor: help; }
  svg.dragging .hit { pointer-events: none; }

  /* Orbs: the topic view's glass. Notes are beads in their topic's hue, entities colourless beads, topics bubbles. */
  circle { cursor: pointer; transition: opacity .15s, fill-opacity .15s; }
  circle.note { fill-opacity: .92; }
  circle.entity { fill-opacity: .7; }
  circle.topic { stroke: var(--rim); stroke-width: calc(var(--u) * 1px); fill-opacity: .9; }
  circle:hover, circle.focus { fill-opacity: 1; }
  circle.dim { opacity: .16; }
  /* Cited by the latest answer: a plain ring. The open note: the app's blue glass, glowing. */
  circle.highlight { stroke: var(--text); stroke-width: calc(var(--u) * 1.5px); fill-opacity: 1; }
  circle.selected { stroke: var(--accent); stroke-width: calc(var(--u) * 2.5px); fill-opacity: 1; filter: drop-shadow(0 0 calc(var(--u) * 4px) var(--accent-glow)); }

  /* Labels sit on frosted pills, like the topic view's. */
  .tag { pointer-events: none; }
  .tag rect { fill: var(--panel); fill-opacity: .8; stroke: var(--border); stroke-width: calc(var(--u) * 1px); }
  .tag.topic rect { fill-opacity: .9; }
  .tag.edge rect { fill-opacity: .92; stroke-dasharray: calc(var(--u) * 2px) calc(var(--u) * 2px); }
  .tag text { text-anchor: middle; dominant-baseline: central; fill: var(--text); }
  .tag.node text { fill-opacity: .85; }
  .tag.edge text { fill: var(--muted); font-style: italic; }

  .card { position: absolute; top: 12px; right: 12px; width: 300px; max-height: calc(100% - 24px); overflow: auto; background: var(--panel); border: 1px solid var(--border); border-radius: 16px; padding: 14px 16px; box-shadow: var(--shadow-md); }
  .card p { margin: 6px 0; font-size: 13px; }
  .title { display: flex; align-items: flex-start; gap: 8px; padding-right: 26px; }
  .title .orb { width: 14px; height: 14px; margin-top: 2px; }
  .kind { margin: 2px 0 0 22px; text-transform: capitalize; }
  .small { font-size: 12px; }
  .heading { margin: 12px 0 4px; }
  .close { position: absolute; top: 8px; right: 8px; width: 26px; height: 26px; padding: 0; }
  .group { padding: 6px 0; border-top: 1px solid var(--border); }
  .rel { font-size: 12px; font-weight: 600; margin-bottom: 5px; }
  .rel .quoted { font-weight: 500; font-style: italic; }
  .rel .quoted::before { content: '“'; }
  .rel .quoted::after { content: '”'; }
  .dir { color: var(--muted); margin-right: 6px; }
  .others { display: flex; flex-wrap: wrap; gap: 4px; }
  .chip { display: inline-flex; align-items: center; gap: 5px; max-width: 100%; padding: 2px 10px 2px 6px; border-radius: var(--pill); font-size: 12px; background: var(--panel); border: 1px solid var(--border); text-align: left; }
  .chip .name { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .chip .orb { width: 10px; height: 10px; flex-shrink: 0; }

  @media (max-width: 760px) {
    header { padding: 8px 12px; gap: 6px 12px; }
    h2, .legend { display: none; }
    .count { margin-left: 0; }
    .card { top: auto; left: 8px; right: 8px; bottom: 8px; width: auto; max-height: 50%; }
    .chip { padding: 5px 12px 5px 8px; font-size: 13px; }
  }
</style>
