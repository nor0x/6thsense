<script lang="ts">
  import { hierarchy, pack } from 'd3-hierarchy'
  import GlassDefs from '../../lib/components/GlassDefs.svelte'
  import { glassId, glassRim } from '../../lib/glass'
  import { theme } from '../theme.svelte'
  import { inView, play, reducedMotion, tween, wait } from '../motion'

  interface T { name: string; hue?: number; notes?: string[]; children?: T[] }

  const TOPICS: T[] = [
    { name: 'Work', hue: 4, children: [
      { name: 'Project Atlas', notes: ['Atlas launch plan', 'Sync architecture decision', 'Onboarding redesign', 'Atlas pricing ideas', 'Whiteboard from design review'] },
      { name: 'Meetings', notes: ['Weekly sync 14 Oct', '1:1 with Maya', 'Retro notes'] },
    ] },
    { name: 'Travel', hue: 88, notes: ['Packing list'], children: [
      { name: 'Lisbon', notes: ['Lisbon itinerary', 'Lisbon restaurants', 'Notes from Ana'] },
    ] },
    { name: 'Home & Health', hue: 172, children: [
      { name: 'Health', notes: ['Half-marathon plan', 'Blood test results'] },
      { name: 'Home', notes: ['Sourdough recipe', 'Dishwasher manual'] },
    ] },
    { name: 'Reading', hue: 238, notes: ['Thinking, Fast and Slow', 'The Design of Everyday Things'] },
  ]

  // The people, projects and places the notes mention: the entity graph.
  const MENTIONS: Record<string, string[]> = {
    'Atlas launch plan': ['Atlas', 'Maya Chen'],
    'Sync architecture decision': ['Atlas', 'Android sync'],
    'Onboarding redesign': ['Atlas', 'Maya Chen', 'Don Norman'],
    'Atlas pricing ideas': ['Atlas'],
    'Whiteboard from design review': ['Atlas', 'Maya Chen'],
    'Weekly sync 14 Oct': ['Atlas', 'Android sync', 'Maya Chen'],
    '1:1 with Maya': ['Maya Chen'],
    'Retro notes': ['Atlas'],
    'Lisbon itinerary': ['Lisbon'],
    'Lisbon restaurants': ['Lisbon', 'Ana'],
    'Notes from Ana': ['Ana', 'Lisbon'],
    'Packing list': ['Lisbon'],
    'Half-marathon plan': ['Running', 'Dr. Weber'],
    'Blood test results': ['Dr. Weber'],
    'Sourdough recipe': ['Kitchen'],
    'Dishwasher manual': ['Kitchen'],
    'Thinking, Fast and Slow': ['Kahneman'],
    'The Design of Everyday Things': ['Don Norman'],
  }

  const W = 560, H = 400
  const pillWidth = (s: string, px: number) => s.length * px * 0.58 + 22
  const uid = $props.id()
  const hues = [null, ...TOPICS.map(t => t.hue!)]

  // ---- layout 1: nested circle packing, like the Topics view
  type Datum = T & { note?: string; value?: number }
  const toDatum = (t: T): Datum => ({ ...t, children: [...(t.children ?? []).map(toDatum), ...(t.notes ?? []).map(note => ({ name: note, note, value: 1 }))] })
  const root = pack<Datum>().size([H - 16, H - 16]).padding(d => (d.depth === 0 ? 10 : 5))(
    hierarchy<Datum>({ name: '', children: TOPICS.map(toDatum) }).sum(d => d.value ?? 0),
  )
  const dx = (W - (H - 16)) / 2, dy = 8
  const hueOf = (n: { ancestors(): { depth: number; data: Datum }[] }) => n.ancestors().find(a => a.depth === 1)?.data.hue ?? null
  const bubbles = root.descendants().filter(n => n.depth > 0 && !n.data.note)
    .map(n => ({ x: n.x + dx, y: n.y + dy, r: n.r, hue: hueOf(n), name: n.data.name, top: n.depth === 1 }))
  const notes = root.leaves().map(n => ({ name: n.data.note!, hue: hueOf(n), tx: n.x + dx, ty: n.y + dy, tr: n.r, gx: 0, gy: 0 }))

  // ---- layout 2: a force-directed graph of notes and entities, started from the packed positions so the morph stays calm
  const entityNames = [...new Set(Object.values(MENTIONS).flat())]
  const edges = notes.flatMap((n, i) => (MENTIONS[n.name] ?? []).map(e => [i, notes.length + entityNames.indexOf(e)] as const))
  const entities = entityNames.map(name => {
    const ns = notes.filter(n => MENTIONS[n.name]?.includes(name))
    return { name, gx: ns.reduce((s, n) => s + n.tx, 0) / ns.length, gy: ns.reduce((s, n) => s + n.ty, 0) / ns.length, lx: 0, ly: 0 }
  })
  {
    const pts = [...notes.map(n => ({ x: n.tx, y: n.ty })), ...entities.map(e => ({ x: e.gx + 3, y: e.gy - 3 }))]
    for (let iter = 0; iter < 500; iter++) {
      const f = pts.map(() => ({ x: 0, y: 0 }))
      for (let i = 0; i < pts.length; i++)
        for (let j = i + 1; j < pts.length; j++) {
          const ux = pts[i].x - pts[j].x, uy = pts[i].y - pts[j].y
          const d2 = Math.max(ux * ux + uy * uy, 1), k = 1500 / d2
          f[i].x += ux * k / Math.sqrt(d2); f[i].y += uy * k / Math.sqrt(d2)
          f[j].x -= ux * k / Math.sqrt(d2); f[j].y -= uy * k / Math.sqrt(d2)
        }
      for (const [a, b] of edges) {
        const ux = pts[b].x - pts[a].x, uy = pts[b].y - pts[a].y, d = Math.hypot(ux, uy) || 1, k = (d - 58) * 0.06
        f[a].x += ux / d * k; f[a].y += uy / d * k
        f[b].x -= ux / d * k; f[b].y -= uy / d * k
      }
      const step = 1 - iter / 500
      pts.forEach((p, i) => {
        p.x += (f[i].x + (W / 2 - p.x) * 0.01) * step
        p.y += (f[i].y + (H / 2 - p.y) * 0.01) * step
      })
    }
    // Fit into the frame, using its width (a little stretch reads fine in a graph).
    const xs = pts.map(p => p.x), ys = pts.map(p => p.y), pad = 40
    const [x0, x1, y0, y1] = [Math.min(...xs), Math.max(...xs), Math.min(...ys), Math.max(...ys)]
    const sy = (H - 2 * pad) / (y1 - y0), sx = Math.min((W - 2 * pad - 40) / (x1 - x0), sy * 1.45)
    const fit = (p: { x: number; y: number }) => ({ x: W / 2 + (p.x - (x0 + x1) / 2) * sx, y: H / 2 + (p.y - (y0 + y1) / 2) * sy })
    notes.forEach((n, i) => { const p = fit(pts[i]); n.gx = p.x; n.gy = p.y })
    entities.forEach((e, i) => { const p = fit(pts[notes.length + i]); e.gx = p.x; e.gy = p.y })
    // Entity labels go under their bead, else above, right or left of it: wherever they cover no other label.
    const placed: { x: number; y: number; w: number }[] = []
    for (const e of entities) {
      const w = pillWidth(e.name, 11)
      const spots = [[0, 9], [0, -29], [w / 2 + 10, -10], [-w / 2 - 10, -10]].map(([dx, dy]) => ({ x: e.gx + dx, y: e.gy + dy }))
      const free = (s: { x: number; y: number }) => !placed.some(p => Math.abs(p.x - s.x) < (p.w + w) / 2 + 4 && Math.abs(p.y - s.y) < 23)
      const spot = spots.find(free) ?? spots[0]
      e.lx = spot.x
      e.ly = spot.y
      placed.push({ ...spot, w })
    }
  }

  // ---- everything below is a function of two numbers: how far the beads have appeared, and topics (0) → graph (1)
  let shown = $state(reducedMotion ? 1 : 0)
  let g = $state(0)
  let mode = $state<'topics' | 'graph'>('topics')
  let manual = $state(false)
  let active = $state(false)
  let hovered = $state<number | null>(null)

  const lerp = (a: number, b: number, t: number) => a + (b - a) * t
  const clamp = (t: number) => Math.max(0, Math.min(1, t))
  const beads = $derived(notes.map((n, i) => {
    const a = clamp(shown * 1.8 - (i / notes.length) * 0.8)
    return { x: lerp(n.tx, n.gx, g), y: lerp(n.ty, n.gy, g), r: lerp(n.tr, 8.5, g) * a, hue: n.hue, name: n.name }
  }))

  async function to(target: 'topics' | 'graph', signal: AbortSignal) {
    mode = target
    const from = g, end = target === 'graph' ? 1 : 0
    await tween(1600, t => (g = lerp(from, end, t)), signal)
  }

  async function scene(signal: AbortSignal) {
    if (shown < 1) await tween(1800, t => (shown = t), signal)
    await wait(3800, signal)
    await to(mode === 'topics' ? 'graph' : 'topics', signal)
    await wait(1200, signal)
  }

  let userTween: AbortController | null = null
  function choose(target: 'topics' | 'graph') {
    manual = true
    userTween?.abort()
    userTween = new AbortController()
    shown = 1
    if (reducedMotion) { mode = target; g = target === 'graph' ? 1 : 0; return }
    to(target, userTween.signal).catch(() => {})
  }

  $effect(() => { if (active && !manual && !reducedMotion) return play(scene) })
</script>

<div class="window" {@attach inView(v => (active = v))}>
  <header>
    <strong>{mode === 'topics' ? 'Topics' : 'Graph'}</strong>
    <span class="muted">{mode === 'topics' ? 'All topics' : 'People, projects and places'}</span>
    <span class="spacer"></span>
    <div class="seg" role="group" aria-label="View">
      <button class:active={mode === 'topics'} aria-pressed={mode === 'topics'} onclick={() => choose('topics')}>Topics</button>
      <button class:active={mode === 'graph'} aria-pressed={mode === 'graph'} onclick={() => choose('graph')}>Graph</button>
    </div>
  </header>
  <svg viewBox="0 0 {W} {H}" aria-hidden="true">
    <defs><GlassDefs {uid} {hues} dark={theme.dark} /></defs>
    <g class="float">
      <g style:opacity={(1 - g) * shown}>
        {#each bubbles as b (b.name)}
          <circle cx={b.x} cy={b.y} r={b.r * (1 + g * 0.06)} fill="url(#{glassId(uid, 'bubble', b.hue)})" stroke={glassRim(b.hue, theme.dark)} class="bubble" />
        {/each}
      </g>
      <g class="edges" style:opacity={g * g}>
        {#each edges as [a, e], i (i)}
          {@const n = beads[a]}
          {@const en = entities[e - notes.length]}
          <line x1={n.x} y1={n.y} x2={en.gx} y2={en.gy} class:lit={hovered === a} />
        {/each}
      </g>
      {#each entities as e (e.name)}
        <circle cx={e.gx} cy={e.gy} r={6 * g} fill="url(#{glassId(uid, 'bead', null)})" class="entity" />
      {/each}
      {#each beads as b, i (b.name)}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <circle cx={b.x} cy={b.y} r={Math.max(0, b.r)} fill="url(#{glassId(uid, 'bead', b.hue)})" class="bead" class:hover={hovered === i}
          onpointerenter={() => (hovered = i)} onpointerleave={() => (hovered = null)} />
      {/each}
      <g style:opacity={clamp(1 - g * 2.5) * shown}>
        {#each bubbles.filter(b => b.top) as b (b.name)}
          {@const w = pillWidth(b.name, 13)}
          <g class="label topic"><rect x={b.x - w / 2} y={b.y - 13} width={w} height="26" rx="13" /><text x={b.x} y={b.y + 1} font-size="13">{b.name}</text></g>
        {/each}
      </g>
      <g style:opacity={clamp(g * 2 - 1)}>
        {#each entities as e (e.name)}
          {@const w = pillWidth(e.name, 11)}
          <g class="label"><rect x={e.lx - w / 2} y={e.ly} width={w} height="20" rx="10" /><text x={e.lx} y={e.ly + 10.5} font-size="11">{e.name}</text></g>
        {/each}
      </g>
      {#if hovered !== null && shown === 1}
        {@const b = beads[hovered]}
        {@const w = pillWidth(b.name, 12)}
        {@const x = Math.min(Math.max(b.x, w / 2 + 6), W - w / 2 - 6)}
        <g class="label tip"><rect x={x - w / 2} y={b.y - b.r - 30} width={w} height="23" rx="11.5" /><text x={x} y={b.y - b.r - 18} font-size="12">{b.name}</text></g>
      {/if}
    </g>
  </svg>
</div>

<style>
  .window { height: 440px; display: flex; flex-direction: column; }
  header { display: flex; align-items: baseline; gap: 12px; }
  header .muted { font-size: 12.5px; white-space: nowrap; }
  .spacer { flex: 1; }
  .seg { align-self: center; }
  svg { flex: 1; min-height: 0; width: 100%; display: block; }
  .float { animation: float 9s ease-in-out infinite alternate; }
  @keyframes float { from { transform: translateY(-3px); } to { transform: translateY(3px); } }
  @media (prefers-reduced-motion: reduce) { .float { animation: none; } }

  /* As in the app's Topics view: glass bubbles for topics, glass beads for notes, labels on frosted pills. */
  .bubble { fill-opacity: .9; stroke-width: 1; }
  .bead { fill-opacity: .78; cursor: pointer; transition: fill-opacity .15s; }
  .bead.hover { fill-opacity: 1; stroke: var(--accent); stroke-width: 1.5; filter: drop-shadow(0 0 4px var(--accent-glow)); }
  .entity { fill-opacity: .9; }
  .edges line { stroke: var(--muted); stroke-opacity: .35; stroke-width: 1; }
  .edges line.lit { stroke: var(--accent); stroke-opacity: .9; stroke-width: 1.5; }
  .label { pointer-events: none; }
  .label rect { fill: var(--panel); fill-opacity: .86; stroke: var(--border); }
  .label text { text-anchor: middle; dominant-baseline: middle; fill: var(--text); }
  .label.topic text { font-weight: 650; }
  .label.tip rect { fill-opacity: .96; filter: drop-shadow(0 2px 6px rgb(0 0 0 / .12)); }

  @media (max-width: 760px) {
    .window { height: 380px; }
    header .muted { display: none; }
  }
</style>
