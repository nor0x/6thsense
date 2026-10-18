<script lang="ts">
  import { untrack } from 'svelte'
  import { hierarchy, pack, type HierarchyCircularNode } from 'd3-hierarchy'
  import { api, type TopicTreeNode } from '../api'
  import { app, topicHue } from '../state.svelte'

  interface Datum { key: string; name: string; summary: string; topicId: string | null; noteId: string | null; locked: boolean; children?: Datum[]; value?: number }
  type PNode = HierarchyCircularNode<Datum>

  const SIZE = 1000
  /** A topic whose on-screen radius (in SIZE units) exceeds this is "opened": its children are labelled instead of it. */
  const OPEN = 350
  const MIN_VIEW = SIZE / 400
  const MAX_VIEW = SIZE * 4
  let data = $state<TopicTreeNode | null>(null)
  let focusKey = $state<string>('root')
  let view = $state<[number, number, number]>([SIZE / 2, SIZE / 2, SIZE])
  let hovered = $state<PNode | null>(null)
  let frame = 0
  let svg: SVGSVGElement | undefined = $state()
  let dragged = false
  let panning = $state(false)
  const pointers = new Map<number, { x: number; y: number }>()
  let gesture: { x: number; y: number; dist: number; moved: number } | null = null

  $effect(() => {
    void app.revision
    api.topicTree().then(t => (data = t))
  })

  function toDatum(t: TopicTreeNode, key: string): Datum {
    return {
      key,
      name: t.name,
      summary: t.summary,
      topicId: t.id,
      noteId: null,
      locked: t.locked,
      children: [
        ...t.children.map((c, i) => toDatum(c, c.id ?? `${key}/${i}`)),
        ...t.notes.map(n => ({ key: `note:${n.id}`, name: n.title, summary: '', topicId: t.id, noteId: n.id, locked: false, value: 1 })),
      ],
    }
  }

  const root = $derived.by(() => {
    if (!data) return null
    const h = hierarchy<Datum>(toDatum(data, 'root'))
      .sum(d => d.value ?? 0)
      .sort((a, b) => (b.value ?? 0) - (a.value ?? 0))
    return pack<Datum>().size([SIZE, SIZE]).padding(d => (d.depth === 0 ? 14 : 6))(h)
  })

  const nodes = $derived(root ? root.descendants() : [])
  const focus = $derived(nodes.find(n => n.data.key === focusKey) ?? root)
  const breadcrumb = $derived(focus ? focus.ancestors().reverse() : [])
  const k = $derived(SIZE / view[2])

  // When data (re)loads, snap the camera to the focused node (or the root if it disappeared).
  $effect(() => {
    const r = root
    if (!r) return
    untrack(() => zoomTo(r.descendants().find(n => n.data.key === focusKey) ?? r, false))
  })

  function zoomTo(node: PNode, animate = true) {
    focusKey = node.data.key
    const target: [number, number, number] = [node.x, node.y, node.r * 2.1]
    cancelAnimationFrame(frame)
    if (!animate) { view = target; return }
    const start = [...view] as [number, number, number]
    const t0 = performance.now()
    const step = (now: number) => {
      const t = Math.min(1, (now - t0) / 450)
      const e = t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2
      view = [0, 1, 2].map(i => start[i] + (target[i] - start[i]) * e) as [number, number, number]
      if (t < 1) frame = requestAnimationFrame(step)
    }
    frame = requestAnimationFrame(step)
  }

  // ---- glass orbs: the app's coloured glass (sheen top left, light caught at the rim, a translucent body), in each topic's hue

  /** Every circle takes the hue of its top-level topic; notes outside any topic are grey. */
  function hueOf(n: PNode): number | null {
    let topic: PNode | null = n
    while (topic && topic.depth > 1) topic = topic.parent
    return topic && topic.depth === 1 ? topicHue(topic.data.topicId ?? topic.data.key) : null
  }

  const uid = $props.id()
  const gradientId = (kind: 'bubble' | 'bead', hue: number | null) => `${uid}-${kind}-${hue ?? 'none'}`
  const hues = $derived([...new Set(nodes.filter(n => n.depth > 0).map(hueOf))])
  const dark = $derived(app.resolvedTheme === 'dark')
  const hsl = (hue: number | null, s: number, l: number, a = 1) => `hsl(${hue ?? 0} ${hue === null ? 0 : s}% ${l}% / ${a})`

  /** [offset, colour] stops, from the highlight (the focal point, top left) out to the rim. */
  function stops(kind: 'bubble' | 'bead', h: number | null): [number, string][] {
    // Highlights are tints of the hue, never translucent white: that turns grey on a dark background.
    if (kind === 'bubble') return dark
      ? [[0, hsl(h, 70, 78, .3)], [.16, hsl(h, 60, 64, .13)], [.62, hsl(h, 58, 50, .08)], [.9, hsl(h, 60, 56, .2)], [1, hsl(h, 66, 64, .5)]]
      : [[0, hsl(h, 80, 98, .8)], [.16, hsl(h, 70, 88, .24)], [.62, hsl(h, 60, 62, .1)], [.9, hsl(h, 60, 56, .2)], [1, hsl(h, 62, 48, .42)]]
    return dark
      ? [[0, hsl(h, 80, 94)], [.1, hsl(h, 72, 80)], [.36, hsl(h, 62, 62)], [.82, hsl(h, 56, 46)], [1, hsl(h, 60, 34)]]
      : [[0, hsl(h, 80, 98)], [.1, hsl(h, 78, 88)], [.36, hsl(h, 70, 74)], [.82, hsl(h, 58, 54)], [1, hsl(h, 62, 42)]]
  }

  const rim = (n: PNode) => (dark ? hsl(hueOf(n), 66, 70, .55) : hsl(hueOf(n), 60, 48, .45))
  const selected = (n: PNode) => !!n.data.noteId && n.data.noteId === app.selectedNoteId
  const highlighted = (n: PNode) => !!n.data.noteId && app.highlightedNoteIds.has(n.data.noteId)
  /** Outline width in screen pixels, whatever the zoom. */
  const outline = (n: PNode) => (selected(n) ? 2.5 : highlighted(n) ? 1.5 : 1) / px

  function onClick(n: PNode) {
    if (n.data.noteId) app.openNote(n.data.noteId)
    else if (n === focus && n.parent) zoomTo(n.parent)
    else zoomTo(n)
  }

  const isOpen = (n: PNode) => n.depth === 0 || (!n.data.noteId && n.r * k > OPEN)

  function labelVisible(n: PNode) {
    const r = n.r * k
    // Label only the children of opened topics, so names never pile on top of each other.
    if (!n.parent || !isOpen(n.parent) || isOpen(n)) return false
    return n.data.noteId ? r > 30 : r > 24
  }

  // Labels are sized in screen pixels, so they stay readable however small the stage is (phones).
  const TOPIC_PX = 15
  const NOTE_PX = 13
  let stageW = $state(0)
  let stageH = $state(0)
  /** Screen pixels per SVG unit (the viewBox is fitted with "meet"). */
  const px = $derived(Math.min(stageW, stageH) / view[2] || 1)

  const fontPx = (n: PNode) => (n.data.noteId ? NOTE_PX : TOPIC_PX)
  const fontWeight = (n: PNode) => (n.data.noteId ? 500 : 620)

  let measure: CanvasRenderingContext2D | null = null
  let fontFamily = ''
  /** Rendered text width in screen pixels, to size the label pills. */
  function textWidth(text: string, n: PNode) {
    measure ??= document.createElement('canvas').getContext('2d')
    if (!measure) return text.length * fontPx(n) * 0.56
    fontFamily ||= getComputedStyle(document.body).fontFamily
    measure.font = `${fontWeight(n)} ${fontPx(n)}px ${fontFamily}`
    return measure.measureText(text).width
  }

  /** The frosted pill behind a label, in SVG units. */
  function pill(n: PNode, lines: string[]) {
    const fs = fontPx(n)
    const w = (Math.max(...lines.map(l => textWidth(l, n))) + fs * 1.4) / px
    const h = (lines.length * 1.2 + 0.75) * fs / px
    return { x: n.x - w / 2, y: n.y - h / 2, w, h, rx: Math.min(h / 2, (fs * 1.05) / px) }
  }

  /** The name wrapped onto at most two lines that fit inside the circle, or none if it's too small to label. */
  function labelLines(n: PNode): string[] {
    if (!labelVisible(n)) return []
    const fs = fontPx(n)
    const max = Math.floor((n.r * px * 1.6) / (fs * 0.56))
    if (max < 4) return []
    const cut = (s: string) => (s.length > max ? s.slice(0, max - 1).trimEnd() + '…' : s)
    const words = n.data.name.split(/\s+/)
    let first = ''
    while (words.length && (first ? first.length + 1 + words[0].length : words[0].length) <= max) first = first ? `${first} ${words.shift()}` : words.shift()!
    if (!first) return [cut(words.join(' '))]
    const rest = words.join(' ')
    return rest && n.r * px > fs * 2.2 ? [first, cut(rest)] : [rest ? cut(n.data.name) : first]
  }

  // ---- free pan / zoom (wheel, drag, pinch) ----

  /** Client pixel → SVG units, honouring preserveAspectRatio="xMidYMid meet". */
  function toSvg(clientX: number, clientY: number) {
    const rect = svg!.getBoundingClientRect()
    const scale = Math.min(rect.width, rect.height) / view[2]
    return { x: view[0] + (clientX - rect.left - rect.width / 2) / scale, y: view[1] + (clientY - rect.top - rect.height / 2) / scale, scale }
  }

  /** Zoom by factor around a client point (the point stays under the cursor / fingers). */
  function zoomAt(clientX: number, clientY: number, factor: number) {
    const p = toSvg(clientX, clientY)
    const size = Math.min(MAX_VIEW, Math.max(MIN_VIEW, view[2] / factor))
    const f = size / view[2]
    view = [p.x + (view[0] - p.x) * f, p.y + (view[1] - p.y) * f, size]
  }

  function panBy(dx: number, dy: number) {
    const { scale } = toSvg(0, 0)
    view = [view[0] - dx / scale, view[1] - dy / scale, view[2]]
  }

  /** After free navigation, the breadcrumb follows the deepest opened topic under the view centre. */
  function syncFocus() {
    let best = root
    for (const n of nodes) {
      if (n.depth > (best?.depth ?? 0) && isOpen(n) && Math.hypot(n.x - view[0], n.y - view[1]) < n.r) best = n
    }
    if (best && best.data.key !== focusKey) focusKey = best.data.key
  }

  function onWheel(e: WheelEvent) {
    e.preventDefault()
    cancelAnimationFrame(frame)
    // Trackpad pinch arrives as ctrl+wheel; plain two-finger scroll pans.
    if (e.ctrlKey || e.deltaMode !== 0 || Math.abs(e.deltaX) < 1 && Math.abs(e.deltaY) >= 50) zoomAt(e.clientX, e.clientY, Math.exp(-e.deltaY * (e.ctrlKey ? 0.01 : 0.002)))
    else panBy(-e.deltaX, -e.deltaY)
    syncFocus()
  }

  function gestureState() {
    const ps = [...pointers.values()]
    const x = ps.reduce((s, p) => s + p.x, 0) / ps.length
    const y = ps.reduce((s, p) => s + p.y, 0) / ps.length
    const dist = ps.length > 1 ? Math.hypot(ps[0].x - ps[1].x, ps[0].y - ps[1].y) : 0
    return { x, y, dist }
  }

  function onPointerDown(e: PointerEvent) {
    if (e.button !== 0 && e.pointerType === 'mouse') return
    cancelAnimationFrame(frame)
    pointers.set(e.pointerId, { x: e.clientX, y: e.clientY })
    gesture = { ...gestureState(), moved: gesture?.moved ?? 0 }
    if (pointers.size === 1) dragged = false
  }

  function onPointerMove(e: PointerEvent) {
    if (!pointers.has(e.pointerId) || !gesture) return
    pointers.set(e.pointerId, { x: e.clientX, y: e.clientY })
    const next = gestureState()
    gesture.moved += Math.hypot(next.x - gesture.x, next.y - gesture.y)
    if (gesture.moved > 4 || pointers.size > 1) {
      if (!dragged) svg?.setPointerCapture(e.pointerId)
      dragged = true
      panning = true
      panBy(next.x - gesture.x, next.y - gesture.y)
      if (pointers.size > 1 && gesture.dist > 0) zoomAt(next.x, next.y, next.dist / gesture.dist)
      syncFocus()
    }
    gesture = { ...next, moved: gesture.moved }
  }

  function onPointerUp(e: PointerEvent) {
    pointers.delete(e.pointerId)
    if (!pointers.size) panning = false
    gesture = pointers.size ? { ...gestureState(), moved: gesture?.moved ?? 0 } : null
  }

  /** A drag or pinch shouldn't also count as a click on the circle under it. */
  function onClickCapture(e: MouseEvent) {
    if (dragged) { e.stopPropagation(); e.preventDefault(); dragged = false }
  }

  async function renameFocused() {
    const f = focus
    if (!f?.data.topicId) return
    const name = prompt('Rename topic', f.data.name)?.trim()
    if (!name) return
    await api.updateTopic(f.data.topicId, { name })
    await app.refresh()
  }

  const vb = $derived(`${view[0] - view[2] / 2} ${view[1] - view[2] / 2} ${view[2]} ${view[2]}`)
</script>

<section class="topics">
  <header>
    <nav class="crumbs">
      {#each breadcrumb as c, i (c.data.key)}
        {#if i > 0}<span class="muted">›</span>{/if}
        <button class="ghost" class:current={i === breadcrumb.length - 1} onclick={() => zoomTo(c)}>{c.data.name}</button>
      {/each}
    </nav>
    {#if focus?.data.topicId}
      <button onclick={renameFocused} title="Renaming locks the topic">Rename{focus.data.locked ? ' · locked' : ''}</button>
    {/if}
  </header>

  <div class="stage" bind:clientWidth={stageW} bind:clientHeight={stageH}>
    {#if root && root.children?.length}
      <svg
        bind:this={svg}
        viewBox={vb}
        preserveAspectRatio="xMidYMid meet"
        role="img"
        aria-label="Topic clusters"
        class:dragging={panning}
        onwheel={onWheel}
        onpointerdown={onPointerDown}
        onpointermove={onPointerMove}
        onpointerup={onPointerUp}
        onpointercancel={onPointerUp}
        onclickcapture={onClickCapture}
      >
        <defs>
          {#each hues as h (h)}
            {#each ['bubble', 'bead'] as const as kind (kind)}
              <radialGradient id={gradientId(kind, h)} cx="50%" cy="50%" r="50%" fx={kind === 'bead' ? '34%' : '32%'} fy={kind === 'bead' ? '28%' : '24%'}>
                {#each stops(kind, h) as [offset, color] (offset)}<stop {offset} stop-color={color} />{/each}
              </radialGradient>
            {/each}
          {/each}
        </defs>
        {#each nodes as n (n.data.key)}
          {#if n.depth > 0}
            <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
            <circle
              cx={n.x} cy={n.y} r={n.r}
              fill="url(#{gradientId(n.data.noteId ? 'bead' : 'bubble', hueOf(n))})"
              class:leaf={!!n.data.noteId}
              class:selected={selected(n)}
              class:highlight={highlighted(n)}
              style:--rim={rim(n)}
              style:stroke-width={outline(n)}
              style:--glow="{4 / px}px"
              onclick={e => { e.stopPropagation(); onClick(n) }}
              onmouseenter={() => (hovered = n)}
              onmouseleave={() => (hovered = null)}
            />
          {/if}
        {/each}
        {#each nodes as n (n.data.key)}
          {@const lines = n.depth > 0 ? labelLines(n) : []}
          {#if lines.length}
            {@const p = pill(n, lines)}
            <g class="label" class:topic={!n.data.noteId}>
              <rect x={p.x} y={p.y} width={p.w} height={p.h} rx={p.rx} style:stroke-width={1 / px} />
              <text x={n.x} y={n.y} font-size={fontPx(n) / px} font-weight={fontWeight(n)}>
                {#each lines as line, i}
                  <tspan x={n.x} dy={i === 0 ? `${-(lines.length - 1) * 0.6}em` : '1.2em'}>{line}</tspan>
                {/each}
              </text>
            </g>
          {/if}
        {/each}
      </svg>
    {:else if root}
      <div class="empty">
        <p>No topics yet.</p>
        <p class="muted">Topics appear automatically once you have a handful of notes and an embedding model is configured.</p>
      </div>
    {/if}

    {#if hovered || focus?.data.summary}
      {@const info = hovered ?? focus}
      {#if info}
        <aside class="info">
          <strong>{info.data.name}</strong>
          {#if !info.data.noteId}<span class="muted"> · {info.value} notes</span>{/if}
          {#if info.data.summary}<p>{info.data.summary}</p>{/if}
        </aside>
      {/if}
    {/if}
  </div>
</section>

<style>
  .topics { height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { display: flex; align-items: center; gap: 12px; padding: 10px 20px; border-bottom: 1px solid var(--border); }
  .crumbs { display: flex; align-items: center; gap: 2px; flex: 1; overflow: hidden; }
  .crumbs button { position: relative; padding: 4px 10px; color: var(--muted); }
  .crumbs button.current { color: var(--text); font-weight: 600; }
  .crumbs button.current::after { content: ''; position: absolute; height: 3px; border-radius: 2px; background: var(--rod); box-shadow: var(--rod-shadow); left: 10px; right: 10px; bottom: 0; }
  .stage { flex: 1; position: relative; min-height: 0; }
  svg { width: 100%; height: 100%; display: block; touch-action: none; user-select: none; cursor: grab; }
  svg.dragging, svg.dragging circle { cursor: grabbing; }
  /* Topics are glass bubbles, notes glass beads inside them (fills: the gradients in <defs>). */
  circle { stroke: var(--rim); fill-opacity: .9; cursor: pointer; transition: fill-opacity .15s, stroke .15s; }
  circle:hover { fill-opacity: 1; }
  circle.leaf { stroke: none; fill-opacity: .62; }
  circle.leaf:hover { fill-opacity: 1; }
  /* Cited by the latest answer: a plain ring. The open note: the app's blue glass, glowing. */
  circle.leaf.highlight { fill-opacity: 1; stroke: var(--text); }
  circle.leaf.selected { fill-opacity: 1; stroke: var(--accent); filter: drop-shadow(0 0 var(--glow) var(--accent-glow)); }
  /* Labels sit on frosted pills, like the app's buttons, so they read on any hue. */
  .label { pointer-events: none; }
  .label rect { fill: var(--panel); fill-opacity: .82; stroke: var(--border); }
  .label.topic rect { fill-opacity: .9; }
  text { text-anchor: middle; dominant-baseline: middle; fill: var(--text); }
  .label:not(.topic) text { fill-opacity: .85; }
  .info { position: absolute; left: 16px; bottom: 16px; max-width: 360px; background: var(--panel); border: 1px solid var(--border); border-radius: 16px; padding: 12px 16px; box-shadow: var(--shadow-md); font-size: 13px; }
  .info p { margin: 6px 0 0; color: var(--muted); }

  @media (max-width: 760px) {
    header { padding: 6px 8px; gap: 6px; }
    .crumbs { overflow-x: auto; scrollbar-width: none; }
    .crumbs button { flex-shrink: 0; white-space: nowrap; }
    .info { left: 8px; right: 8px; bottom: 8px; max-width: none; }
  }
</style>
