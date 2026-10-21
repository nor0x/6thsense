<script lang="ts">
  import { fade, fly, scale, slide } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import { inView, play, reducedMotion, wait } from '../motion'

  interface Topic { id: string; name: string; hue: number; open: boolean; notes: string[]; children?: Topic[] }
  interface Drop { name: string; kind: string; size: string; steps: string[]; title: string; target: string }

  // The same sample knowledge as the app's welcome tour.
  const start = (): Topic[] => [
    { id: 'work', name: 'Work', hue: 4, open: false, notes: [], children: [
      { id: 'atlas', name: 'Project Atlas', hue: 24, open: false, notes: ['Atlas launch plan', 'Sync architecture decision', 'Onboarding redesign', 'Atlas pricing ideas'] },
      { id: 'meetings', name: 'Meetings', hue: 42, open: false, notes: ['Weekly sync 14 Oct', '1:1 with Maya', 'Retro notes'] },
    ] },
    { id: 'travel', name: 'Travel', hue: 88, open: false, notes: ['Lisbon restaurants', 'Notes from Ana', 'Packing list'] },
    { id: 'home', name: 'Home & Health', hue: 172, open: false, notes: ['Sourdough recipe', 'Blood test results', 'Dishwasher manual'] },
    { id: 'reading', name: 'Reading', hue: 238, open: false, notes: ['Thinking, Fast and Slow', 'The Design of Everyday Things'] },
  ]

  const DROPS: Drop[] = [
    { name: 'Lisbon itinerary.pdf', kind: 'PDF', size: '312 KB', steps: ['Converting to text…', 'Finding its topic…'], title: 'Lisbon itinerary', target: 'travel' },
    { name: 'IMG_2041.jpg', kind: 'JPG', size: '2.4 MB', steps: ['Reading the photo…', 'It’s a whiteboard: naming it…'], title: 'Whiteboard from design review', target: 'atlas' },
    { name: 'Half-marathon plan.docx', kind: 'DOC', size: '48 KB', steps: ['Converting to text…', 'Finding its topic…'], title: 'Half-marathon plan', target: 'home' },
  ]

  let tree = $state(start())
  let fresh = $state<string | null>(null)
  let file = $state<Drop | null>(null)
  let status = $state('')
  let dropping = $state(false)
  let active = $state(false)

  const color = (hue: number) => `hsl(${hue} 58% 56%)`
  const count = (t: Topic): number => t.notes.length + (t.children ?? []).reduce((n, c) => n + count(c), 0)

  /** The topic and its parents, outermost first. */
  function path(id: string): Topic[] {
    for (const t of tree) {
      if (t.id === id) return [t]
      const c = t.children?.find(c => c.id === id)
      if (c) return [t, c]
    }
    return []
  }

  function fileInto(d: Drop) {
    const p = path(d.target)
    const ids = p.map(t => t.id)
    for (const t of tree) {
      t.open = ids.includes(t.id)
      for (const c of t.children ?? []) c.open = ids.includes(c.id)
    }
    p[p.length - 1].notes.unshift(d.title)
    fresh = d.title
  }

  async function scene(signal: AbortSignal) {
    tree = start()
    fresh = null
    file = null
    await wait(600, signal)
    for (const d of DROPS) {
      status = ''
      file = d
      dropping = true
      await wait(1200, signal)
      dropping = false
      for (const s of d.steps) { status = s; await wait(1300, signal) }
      status = `Filed under ${path(d.target).map(t => t.name).join(' › ')}`
      await wait(1000, signal)
      file = null
      await wait(250, signal)
      fileInto(d)
      await wait(2600, signal)
    }
    fresh = null
    await wait(1800, signal)
  }

  if (reducedMotion) for (const d of DROPS) fileInto(d)

  $effect(() => { if (active && !reducedMotion) return play(scene) })
</script>

<div class="stage" {@attach inView(v => (active = v))}>
  <div class="window">
    <header><strong>Explorer</strong><span class="muted">Coloured dots are topics</span></header>
    <ul class="tree">
      {#each tree as t (t.id)}
        {@render topicRow(t, 0)}
        {#if t.open}
          <li class="group" transition:slide={{ duration: 420 }}>
            <ul>
              {#each t.children ?? [] as c (c.id)}
                {@render topicRow(c, 1)}
                {#if c.open}
                  <li class="group" transition:slide={{ duration: 420 }}><ul>{#each c.notes as n (n)}{@render noteRow(n, 2)}{/each}</ul></li>
                {/if}
              {/each}
              {#each t.notes as n (n)}{@render noteRow(n, 1)}{/each}
            </ul>
          </li>
        {/if}
      {/each}
    </ul>
    {#if dropping}
      <div class="drop" transition:fade={{ duration: 250 }}><span>Drop to add to your knowledge</span></div>
    {/if}
  </div>

  {#if file}
    <div class="file" in:fly={{ x: 60, y: -40, duration: 800, easing: cubicOut }} out:scale={{ start: 0.9, duration: 320 }}>
      <span class="type">{file.kind}</span>
      <div class="meta">
        <strong>{file.name}</strong>
        {#key status}
          <span class="status" in:fade={{ duration: 220 }}>
            {#if status}<span class="orb" class:pulse={!status.startsWith('Filed')}></span>{status}{:else}{file.size}{/if}
          </span>
        {/key}
      </div>
    </div>
  {/if}
</div>

{#snippet topicRow(t: Topic, depth: number)}
  <li class="row topic" style:--depth={depth}>
    <span class="caret">{t.open ? '▾' : '▸'}</span>
    <span class="topic-dot" style:--c={color(t.hue)}></span>
    <span class="name">{t.name}</span>
    {#key count(t)}<span class="count" in:fade={{ duration: 300 }}>{count(t)}</span>{/key}
  </li>
{/snippet}

{#snippet noteRow(n: string, depth: number)}
  <li class="row note" class:fresh={fresh === n} style:--depth={depth} in:slide={{ duration: fresh === n ? 450 : 0 }}>
    {#if fresh === n}<span class="orb"></span>{:else}<span class="glyph">◇</span>{/if}
    <span class="name">{n}</span>
  </li>
{/snippet}

<style>
  .stage { position: relative; padding-top: 28px; }
  .window { height: 400px; }
  header { display: flex; align-items: baseline; gap: 12px; }
  header .muted { font-size: 12.5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  ul { list-style: none; margin: 0; padding: 0; }
  .tree { padding: 10px 12px; }
  .row { display: flex; align-items: center; gap: 8px; height: 32px; padding: 0 10px 0 calc(10px + var(--depth) * 20px); border-radius: 8px; font-size: 14px; white-space: nowrap; }
  .caret { width: 12px; font-size: 10px; color: var(--muted); }
  .topic .name { font-weight: 600; }
  .name { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .count { margin-left: auto; font-size: 12px; color: var(--muted); font-variant-numeric: tabular-nums; }
  .note { color: var(--muted); padding-left: calc(30px + var(--depth) * 20px); }
  .glyph { width: 9px; font-size: 10px; text-align: center; }
  .note .orb { width: 8px; height: 8px; }
  .note.fresh { color: var(--text); font-weight: 600; animation: arrive 2.6s ease-out; }
  @keyframes arrive { 0%, 30% { background: var(--panel-2); } 100% { background: transparent; } }

  .drop { position: absolute; inset: 10px; border: 1.5px dashed var(--muted); border-radius: 10px; display: grid; place-items: center; background: color-mix(in srgb, var(--bg) 60%, transparent); }
  .drop span { background: var(--panel); border: 1px solid var(--border); border-radius: var(--pill); padding: 8px 18px; box-shadow: var(--shadow-md); font-size: 13px; font-weight: 600; }

  .file { position: absolute; top: 0; right: -18px; z-index: 2; display: flex; align-items: center; gap: 12px; width: 262px; padding: 12px 14px; background: var(--panel); border: 1px solid var(--border); border-radius: 14px; box-shadow: var(--shadow); }
  .type { flex-shrink: 0; width: 38px; height: 46px; display: grid; place-items: end center; padding-bottom: 6px; font-size: 9.5px; font-weight: 700; letter-spacing: .06em; color: var(--muted); border: 1px solid var(--border); border-radius: 4px 12px 4px 4px; background: linear-gradient(225deg, var(--panel-2) 0 10px, transparent 10px); }
  .meta { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
  .meta strong { font-size: 13.5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .status { display: flex; align-items: center; gap: 7px; font-size: 12px; color: var(--muted); white-space: nowrap; }
  .pulse { animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }

  @media (max-width: 760px) {
    .window { height: 380px; }
    .file { right: 8px; width: min(270px, calc(100% - 16px)); }
    header .muted { display: none; }
    .row { font-size: 13.5px; }
  }
</style>
