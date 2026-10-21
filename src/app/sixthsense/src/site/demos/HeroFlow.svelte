<script lang="ts">
  import { onMount } from 'svelte'
  import { pack, hierarchy } from 'd3-hierarchy'
  import GlassDefs from '../../lib/components/GlassDefs.svelte'
  import { glassId, glassRim } from '../../lib/glass'
  import { theme } from '../theme.svelte'
  import { inView, reducedMotion } from '../motion'

  // What goes in (each with a topic hue for its beads) and who reads from it.
  const SOURCES = [
    { glyph: '✎', label: 'Notes', hue: 42 },
    { glyph: '▤', label: 'PDFs & documents', hue: 4 },
    { glyph: '◫', label: 'Photos & scans', hue: 88 },
    { glyph: '↗', label: 'Web pages', hue: 172 },
  ]
  const TOOLS = ['Claude', 'ChatGPT', 'Cursor']
  const OUT_HUE = 216
  const BUBBLE_HUE = 216

  const uid = $props.id()
  const hues = [...new Set([...SOURCES.map(s => s.hue), OUT_HUE, BUBBLE_HUE, 24, 238, 292, 196, 148])]

  // The knowledge inside the bubble: a small packed cluster of topic-coloured beads, as in Topics.
  const BEADS = [[24, 5], [4, 4], [88, 4], [172, 3], [238, 3], [42, 3], [292, 2], [196, 2], [148, 2], [4, 1.5], [88, 1.5]] as const
  const SIZE = 240
  const R = SIZE / 2 - 6
  type Bead = { hue?: number; value?: number; children?: Bead[] }
  const packed = pack<Bead>().size([R * 1.32, R * 1.32]).padding(5)(
    hierarchy<Bead>({ children: BEADS.map(([hue, value]) => ({ hue, value })) }).sum(d => d.value ?? 0),
  ).leaves()
  const offset = SIZE / 2 - R * 0.66
  const beads = packed.map((n, i) => ({
    x: n.x + offset, y: n.y + offset, r: n.r, hue: n.data.hue!,
    // A slow, individual drift, so the cluster looks alive without going anywhere.
    dur: 6 + (i % 4) * 1.7, delay: -i * 1.3, dx: ((i * 37) % 7) - 3, dy: ((i * 53) % 7) - 3,
  }))

  let root: HTMLDivElement
  let core: HTMLDivElement
  let wiresSvg: SVGSVGElement | undefined = $state()
  let w = $state(0)
  let h = $state(0)
  let wires = $state<{ d: string; hue: number; dur: number; delay: number }[]>([])
  let active = $state(false)

  // Curves from each pill to the bubble's rim (and out again), measured from the real layout so they fit any width.
  function measure() {
    const box = root.getBoundingClientRect()
    w = box.width
    h = box.height
    const c = core.getBoundingClientRect()
    const cx = c.left + c.width / 2 - box.left
    const cy = c.top + c.height / 2 - box.top
    const rim = (c.width / SIZE) * R + 2
    const wire = (el: HTMLElement, out: boolean) => {
      const r = el.getBoundingClientRect()
      const px = r.left + r.width / 2 - box.left, py = r.top + r.height / 2 - box.top
      const horizontal = Math.abs(px - cx) > Math.abs(py - cy)
      const pill = horizontal
        ? { x: px < cx ? r.right - box.left + 8 : r.left - box.left - 8, y: py }
        : { x: px, y: py < cy ? r.bottom - box.top + 6 : r.top - box.top - 6 }
      const a = Math.atan2(pill.y - cy, pill.x - cx)
      const edge = { x: cx + Math.cos(a) * rim, y: cy + Math.sin(a) * rim }
      const [p0, p3] = out ? [edge, pill] : [pill, edge]
      const k = 0.55
      const [c1, c2] = horizontal
        ? [{ x: p0.x + (p3.x - p0.x) * k, y: p0.y }, { x: p3.x - (p3.x - p0.x) * k, y: p3.y }]
        : [{ x: p0.x, y: p0.y + (p3.y - p0.y) * k }, { x: p3.x, y: p3.y - (p3.y - p0.y) * k }]
      const f = (p: { x: number; y: number }) => `${p.x.toFixed(1)} ${p.y.toFixed(1)}`
      return `M${f(p0)} C${f(c1)} ${f(c2)} ${f(p3)}`
    }
    // Pills hidden on small screens get no wire.
    const pills = (side: string) => [...root.querySelectorAll<HTMLElement>(`.${side} li`)].filter(el => el.offsetParent)
    wires = [
      ...pills('sources').map((el, i) => ({ d: wire(el, false), hue: SOURCES[i].hue, dur: 3.4 + i * 0.25, delay: i * 0.7 })),
      ...pills('tools').map((el, i) => ({ d: wire(el, true), hue: OUT_HUE, dur: 3.2 + i * 0.3, delay: 1.6 + i * 0.6 })),
    ]
  }

  onMount(() => {
    const ro = new ResizeObserver(measure)
    ro.observe(root)
    measure()
    return () => ro.disconnect()
  })

  // SMIL keeps running off-screen; pause it there.
  $effect(() => {
    if (!wiresSvg) return
    if (active) wiresSvg.unpauseAnimations()
    else wiresSvg.pauseAnimations()
  })
</script>

<div class="flow" bind:this={root} {@attach inView(v => (active = v), 0.05)}>
  <svg class="wires" bind:this={wiresSvg} width={w} height={h} viewBox="0 0 {w || 1} {h || 1}" aria-hidden="true">
    <defs><GlassDefs {uid} {hues} dark={theme.dark} /></defs>
    {#each wires as wire, i (i)}
      <path id="{uid}-wire-{i}" d={wire.d} class="wire" />
    {/each}
    {#if !reducedMotion}
      {#each wires as wire, i (i)}
        {#each [0, 0.5] as phase (phase)}
          {@const begin = `${wire.delay + phase * wire.dur}s`}
          <circle r="4.5" fill="url(#{glassId(uid, 'bead', wire.hue)})" opacity="0">
            <animateMotion dur="{wire.dur}s" {begin} repeatCount="indefinite" calcMode="spline" keyTimes="0;1" keyPoints="0;1" keySplines=".4 0 .6 1">
              <mpath href="#{uid}-wire-{i}" />
            </animateMotion>
            <animate attributeName="opacity" values="0;1;1;0" keyTimes="0;.15;.82;1" dur="{wire.dur}s" {begin} repeatCount="indefinite" />
          </circle>
        {/each}
      {/each}
    {/if}
  </svg>

  <ul class="side sources">
    {#each SOURCES as s (s.label)}
      <li><span class="glyph">{s.glyph}</span>{s.label}</li>
    {/each}
  </ul>

  <div class="core" bind:this={core}>
    <svg viewBox="0 0 {SIZE} {SIZE}" aria-hidden="true">
      <defs><GlassDefs uid="{uid}-core" {hues} dark={theme.dark} /></defs>
      <circle class="glow" cx={SIZE / 2} cy={SIZE / 2} r={R} />
      <circle cx={SIZE / 2} cy={SIZE / 2} r={R} fill="url(#{glassId(`${uid}-core`, 'bubble', BUBBLE_HUE)})" stroke={glassRim(BUBBLE_HUE, theme.dark)} stroke-width="1.2" />
      {#each beads as b, i (i)}
        <g class="drift" style:--dur="{b.dur}s" style:--delay="{b.delay}s" style:--dx="{b.dx}px" style:--dy="{b.dy}px">
          <circle cx={b.x} cy={b.y} r={b.r} fill="url(#{glassId(`${uid}-core`, 'bead', b.hue)})" fill-opacity=".72" />
        </g>
      {/each}
      <g class="label">
        <rect x={SIZE / 2 - 52} y={SIZE / 2 - 15} width="104" height="30" rx="15" />
        <text x={SIZE / 2} y={SIZE / 2 + 1}>SixthSense</text>
      </g>
    </svg>
    <span class="caption">private to you</span>
  </div>

  <ul class="side tools">
    {#each TOOLS as t (t)}
      <li>{t}</li>
    {/each}
    <li class="more">Your own agents</li>
  </ul>
</div>

<style>
  .flow { position: relative; display: grid; grid-template-columns: 1fr auto 1fr; align-items: center; column-gap: clamp(64px, 11vw, 150px); padding: 12px 0; }
  .wires { position: absolute; inset: 0; pointer-events: none; overflow: visible; }
  .wire { fill: none; stroke: var(--border); stroke-width: 1.25; }

  .side { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 14px; position: relative; z-index: 1; }
  .sources { align-items: flex-end; }
  .tools { align-items: flex-start; }
  .side li { display: flex; align-items: center; gap: 10px; padding: 9px 18px; background: var(--panel); border: 1px solid var(--border); border-radius: var(--pill); box-shadow: var(--shadow-sm); white-space: nowrap; font-size: 15px; }
  .side li.more { background: transparent; border-style: dashed; box-shadow: none; color: var(--muted); }
  .glyph { width: 14px; text-align: center; color: var(--muted); }

  .core { position: relative; z-index: 1; display: flex; flex-direction: column; align-items: center; gap: 6px; }
  .core svg { width: clamp(200px, 22vw, 260px); height: auto; display: block; overflow: visible; }
  /* An opaque disc behind the translucent bubble, so the wires stop at the rim; its shadow is a faint blue halo. */
  .glow { fill: var(--bg); filter: drop-shadow(0 16px 36px var(--accent-glow)); }
  .caption { font-size: 13px; color: var(--muted); }
  .label rect { fill: var(--panel); fill-opacity: .88; stroke: var(--border); }
  .label text { text-anchor: middle; dominant-baseline: middle; fill: var(--text); font-size: 14px; font-weight: 650; letter-spacing: -.01em; }

  .drift { animation: drift var(--dur) ease-in-out var(--delay) infinite alternate; }
  @keyframes drift { from { transform: translate(0, 0); } to { transform: translate(var(--dx), var(--dy)); } }
  @media (prefers-reduced-motion: reduce) { .drift { animation: none; } }

  /* Narrow screens: sources above, tools below, wires running vertically. */
  @media (max-width: 760px) {
    .flow { grid-template-columns: 1fr; row-gap: 64px; justify-items: center; }
    .side { flex-direction: row; flex-wrap: wrap; justify-content: center; gap: 8px; max-width: 420px; }
    .sources, .tools { align-items: center; }
    .side li { font-size: 13px; padding: 6px 12px; gap: 6px; }
    .core svg { width: 200px; }
    .caption, .more { display: none; }
  }
</style>
