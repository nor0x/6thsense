<script lang="ts">
  import { fade, fly, scale } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import { inView, play, reducedMotion, wait } from '../motion'
  import { userOs } from '../downloads.svelte'
  import FileWindow from './FileWindow.svelte'
  import FileList, { type FileRow } from './FileList.svelte'

  // The SixthSense folder in Explorer / Finder: dropped files and folders land in Inbox, are read, and move into the
  // folder (topic) that fits them, or a new one.
  interface Folder { id: string; name: string; hue?: number; count: number; unit?: string; tag?: string; state?: FileRow['state'] }
  interface Drop { kind: string; name: string; sub: string; steps: string[]; filed: { into: string; create?: { name: string; hue: number } }[]; done: string }

  const start = (): Folder[] => [
    { id: 'home', name: 'Home & Health', hue: 172, count: 5 },
    { id: 'inbox', name: 'Inbox', count: 0 },
    { id: 'reading', name: 'Reading', hue: 238, count: 4 },
    { id: 'skills', name: 'Skills', count: 3, unit: 'skill' },
    { id: 'travel', name: 'Travel', hue: 88, count: 3 },
    { id: 'work', name: 'Work', hue: 24, count: 12 },
  ]

  const DROPS: Drop[] = [
    {
      kind: 'PDF', name: 'Lisbon itinerary.pdf', sub: '312 KB',
      steps: ['Converting to text…', 'Finding where it belongs…'],
      filed: [{ into: 'travel' }], done: 'Filed under Travel',
    },
    {
      kind: 'DIR', name: 'Scans', sub: 'Folder · 2 files',
      steps: ['Reading the photos…', 'Using “Scans” as a hint…'],
      filed: [{ into: 'home' }, { into: 'taxes', create: { name: 'Taxes 2026', hue: 292 } }], done: 'Filed 2 files, 1 new folder',
    },
  ]

  const TRAVEL: FileRow[] = [
    { id: 'it', name: 'Lisbon itinerary.pdf', kind: 'file', meta: 'PDF', state: 'cloud', fresh: true },
    { id: 'rest', name: 'Lisbon restaurants.md', kind: 'file', meta: 'Note', state: 'cloud' },
    { id: 'ana', name: 'Notes from Ana.md', kind: 'file', meta: 'Note', state: 'local' },
    { id: 'pack', name: 'Packing list.md', kind: 'file', meta: 'Note', state: 'cloud' },
  ]

  let os = $state<'windows' | 'mac'>(userOs === 'mac' ? 'mac' : 'windows')
  let folders = $state(start())
  let fresh = $state<string[]>([])
  let open = $state<'root' | 'travel'>('root')
  let travel = $state<FileRow[]>([])
  let selected = $state<string | null>(null)
  let card = $state<Drop | null>(null)
  let step = $state('')
  let dropping = $state(false)
  let status = $state('Up to date')
  let active = $state(false)

  const plural = (n: number, unit = 'item') => (n ? `${n} ${unit}${n === 1 ? '' : 's'}` : '')
  const rows = $derived<FileRow[]>(open === 'travel' ? travel : folders.map(f => ({
    id: f.id, name: f.name, kind: 'folder', hue: f.hue, meta: plural(f.count, f.unit), tag: f.tag, state: f.state ?? 'local', fresh: fresh.includes(f.id),
  })))
  const path = $derived(open === 'travel' ? ['SixthSense', 'Travel'] : ['SixthSense'])

  const folder = (id: string) => folders.find(f => f.id === id)

  function file(d: Drop) {
    const inbox = folder('inbox')!
    inbox.count = 0
    inbox.state = 'local'
    fresh = []
    for (const f of d.filed) {
      if (f.create && !folder(f.into)) {
        folders.push({ id: f.into, name: f.create.name, hue: f.create.hue, count: 0, tag: 'New' })
        folders.sort((a, b) => a.name.localeCompare(b.name))
      }
      folder(f.into)!.count++
      fresh.push(f.into)
    }
  }

  async function scene(signal: AbortSignal) {
    folders = start()
    fresh = []; open = 'root'; selected = null; card = null; step = ''; status = 'Up to date'
    await wait(900, signal)
    for (const d of DROPS) {
      card = d
      step = ''
      await wait(700, signal)
      dropping = true
      await wait(1000, signal)
      dropping = false
      const inbox = folder('inbox')!
      inbox.count = d.filed.length
      inbox.state = 'sync'
      status = `Syncing ${plural(d.filed.length)}`
      for (const s of d.steps) { step = s; await wait(1350, signal) }
      step = d.done
      file(d)
      status = 'Up to date'
      await wait(1300, signal)
      card = null
      await wait(2200, signal)
    }
    // Open Travel: the new itinerary is there, and downloads when it's opened.
    fresh = []
    selected = 'travel'
    await wait(900, signal)
    travel = TRAVEL.map(r => ({ ...r }))
    open = 'travel'
    selected = null
    await wait(1400, signal)
    selected = 'it'
    await wait(700, signal)
    travel[0].state = 'sync'
    travel[0].fresh = false
    status = 'Downloading Lisbon itinerary.pdf'
    await wait(1500, signal)
    travel[0].state = 'local'
    status = 'Up to date'
    await wait(3000, signal)
  }

  if (reducedMotion) for (const d of DROPS) file(d)

  $effect(() => { if (active && !reducedMotion) return play(scene) })
</script>

<div class="stage" {@attach inView(v => (active = v))}>
  <div class="bar">
    <div class="seg" role="group" aria-label="Show it as on">
      <button class:active={os === 'windows'} aria-pressed={os === 'windows'} onclick={() => (os = 'windows')}>Windows Explorer</button>
      <button class:active={os === 'mac'} aria-pressed={os === 'mac'} onclick={() => (os = 'mac')}>Mac Finder</button>
    </div>
  </div>

  <div class="window-wrap">
    <FileWindow {os} {path} {status} height={392}>
      {#key open}
        <div in:fade={{ duration: 260 }}>
          <FileList {rows} {selected} />
        </div>
      {/key}
      {#if dropping}
        <div class="drop" transition:fade={{ duration: 220 }}><span>Drop into SixthSense</span></div>
      {/if}
    </FileWindow>

    {#if card}
      <div class="card" in:fly={{ x: 70, y: -50, duration: 800, easing: cubicOut }} out:scale={{ start: 0.9, duration: 300 }}>
        <span class="type" class:dir={card.kind === 'DIR'}>{card.kind === 'DIR' ? '' : card.kind}</span>
        <div class="meta">
          <strong>{card.name}</strong>
          {#key step}
            <span class="status" in:fade={{ duration: 220 }}>
              {#if step}<span class="orb" class:pulse={step !== card.done}></span>{step}{:else}{card.sub}{/if}
            </span>
          {/key}
        </div>
      </div>
    {/if}
  </div>
</div>

<style>
  .stage { position: relative; }
  .bar { display: flex; justify-content: center; margin-bottom: 18px; }
  .seg { padding: 4px; background: var(--panel); border: 1px solid var(--border); border-radius: var(--pill); box-shadow: var(--shadow-sm); }
  .seg button { font-size: 13px; padding: 6px 14px; }
  .window-wrap { position: relative; padding-top: 26px; }

  .drop { position: absolute; inset: 8px; border: 1.5px dashed var(--accent); border-radius: 10px; display: grid; place-items: center; background: color-mix(in srgb, var(--bg) 55%, transparent); }
  .drop span { background: var(--panel); border: 1px solid var(--border); border-radius: var(--pill); padding: 8px 18px; box-shadow: var(--shadow-md); font-size: 13px; font-weight: 600; }

  .card { position: absolute; top: 0; right: -22px; z-index: 2; display: flex; align-items: center; gap: 12px; width: 280px; padding: 12px 14px; background: var(--panel); border: 1px solid var(--border); border-radius: 14px; box-shadow: var(--shadow); text-align: left; }
  .type { flex-shrink: 0; width: 38px; height: 46px; display: grid; place-items: end center; padding-bottom: 6px; font-size: 9.5px; font-weight: 700; letter-spacing: .06em; color: var(--muted); border: 1px solid var(--border); border-radius: 4px 12px 4px 4px; background: linear-gradient(225deg, var(--panel-2) 0 10px, transparent 10px); }
  /* A dropped folder: a tab on top instead of a folded corner. */
  .type.dir { height: 34px; width: 44px; border-radius: 3px 6px 6px 6px; background: var(--panel-2); position: relative; }
  .type.dir::before { content: ''; position: absolute; left: -1px; top: -6px; width: 18px; height: 6px; border: 1px solid var(--border); border-bottom: none; border-radius: 3px 3px 0 0; background: var(--panel-2); }
  .meta { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
  .meta strong { font-size: 13.5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .status { display: flex; align-items: center; gap: 7px; font-size: 12px; color: var(--muted); white-space: nowrap; }
  .pulse { animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }

  @media (max-width: 760px) {
    .seg button { font-size: 12px; padding: 5px 10px; }
    .card { right: 8px; width: min(280px, calc(100% - 16px)); }
  }
</style>
