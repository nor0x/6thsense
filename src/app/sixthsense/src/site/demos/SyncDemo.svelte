<script lang="ts">
  import { fade, fly, slide } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import Logo from '../../lib/components/Logo.svelte'
  import { inView, play, reducedMotion, typeInto, wait } from '../motion'
  import { userOs } from '../downloads.svelte'
  import FileWindow from './FileWindow.svelte'
  import FileList, { type FileRow } from './FileList.svelte'

  // Both ways: a note an assistant saves shows up as a file; editing the file updates the note everywhere.
  const NOTE = '1:1 with Maya, 20 Oct'
  const LINES = ['Beta on track for 12 November', 'Android sync fix lands this week']
  const ADDED = 'Follow up on pricing by Friday'

  const start = (): FileRow[] => [
    { id: 'maya-6', name: '1:1 with Maya, 6 Oct.md', kind: 'file', meta: 'Note', state: 'cloud' },
    { id: 'retro', name: 'Retro notes.md', kind: 'file', meta: 'Note', state: 'local' },
    { id: 'weekly', name: 'Weekly sync 14 Oct.md', kind: 'file', meta: 'Note', state: 'cloud' },
  ]

  const os = userOs === 'mac' ? 'mac' : 'windows'
  let rows = $state(start())
  let selected = $state<string | null>(null)
  let status = $state('Up to date')
  let overlay = $state<'none' | 'chat' | 'editor' | 'web'>('none')
  let saved = $state<'none' | 'pending' | 'done'>('none')
  let typed = $state('')
  let dirty = $state(false)
  let active = $state(false)

  const row = (id: string) => rows.find(r => r.id === id)

  function finished() {
    rows = [{ id: 'new', name: `${NOTE}.md`, kind: 'file', meta: 'Note', state: 'local' }, ...start()]
    typed = ADDED
    overlay = 'web'
  }
  if (reducedMotion) finished()

  async function scene(signal: AbortSignal) {
    rows = start()
    selected = null; status = 'Up to date'; overlay = 'none'; saved = 'none'; typed = ''; dirty = false
    await wait(900, signal)
    // 1. An assistant saves a note through MCP …
    overlay = 'chat'
    await wait(1500, signal)
    saved = 'pending'
    await wait(1200, signal)
    saved = 'done'
    await wait(900, signal)
    // 2. … and it appears in the folder, not downloaded yet.
    status = 'Syncing 1 item'
    rows.unshift({ id: 'new', name: `${NOTE}.md`, kind: 'file', meta: 'Note', state: 'cloud', fresh: true })
    await wait(900, signal)
    status = 'Up to date'
    await wait(1400, signal)
    overlay = 'none'
    // 3. Opening it downloads it; editing it uploads the change.
    await wait(500, signal)
    selected = 'new'
    row('new')!.fresh = false
    await wait(700, signal)
    row('new')!.state = 'sync'
    status = `Downloading ${NOTE}.md`
    await wait(1100, signal)
    row('new')!.state = 'local'
    status = 'Up to date'
    overlay = 'editor'
    await wait(1300, signal)
    dirty = true
    await typeInto(ADDED, s => (typed = s), signal, 42)
    await wait(700, signal)
    dirty = false
    row('new')!.state = 'up'
    status = 'Uploading 1 change'
    await wait(1300, signal)
    row('new')!.state = 'local'
    status = 'Up to date'
    await wait(600, signal)
    // 4. The note is updated in the web app (and for every assistant).
    overlay = 'web'
    selected = null
    await wait(4200, signal)
    overlay = 'none'
    await wait(600, signal)
  }

  $effect(() => { if (active && !reducedMotion) return play(scene) })
</script>

<div class="stage" {@attach inView(v => (active = v))}>
  <FileWindow {os} path={['SixthSense', 'Work', 'Meetings']} {status} sidebar={false} height={330}>
    <FileList {rows} {selected} />
  </FileWindow>

  {#key overlay}
    {#if overlay === 'chat'}
      <div class="float chat" in:fly={{ y: 16, duration: 450, easing: cubicOut }} out:fade={{ duration: 250 }}>
        <header><strong>Claude</strong><span class="muted">SixthSense connected</span></header>
        <div class="question">Save the notes from today’s call with Maya.</div>
        {#if saved !== 'none'}
          <div class="call" in:fly={{ y: 8, duration: 350, easing: cubicOut }}>
            <Logo size={15} />
            <span class="tool">remember</span>
            <span class="arg muted">“{NOTE}”</span>
            <span class="state muted">
              {#if saved === 'pending'}<span class="orb pulse"></span>Saving…{:else}<span in:fade={{ duration: 200 }}>saved</span>{/if}
            </span>
          </div>
        {/if}
      </div>
    {:else if overlay === 'editor'}
      <div class="float editor" in:fly={{ y: 16, duration: 450, easing: cubicOut }} out:fade={{ duration: 250 }}>
        <header><strong>{NOTE}.md</strong>{#if dirty}<span class="dirty" in:fade={{ duration: 150 }}>Edited</span>{/if}<span class="muted app">{os === 'mac' ? 'TextEdit' : 'Notepad'}</span></header>
        <pre><span class="h"># {NOTE}</span>
{#each LINES as l (l)}- {l}
{/each}{#if typed}- {typed}{/if}<span class="caret"></span></pre>
      </div>
    {:else if overlay === 'web'}
      <div class="float web" in:fly={{ y: 16, duration: 450, easing: cubicOut }} out:fade={{ duration: 250 }}>
        <header><Logo size={15} /><strong>6thsen.se</strong><span class="muted">Updated just now, from your computer</span></header>
        <div class="note">
          <h4>{NOTE}</h4>
          <ul>
            {#each LINES as l (l)}<li>{l}</li>{/each}
            <li class="added" in:slide={{ duration: 400, delay: 300 }}>{ADDED}</li>
          </ul>
        </div>
      </div>
    {/if}
  {/key}
</div>

<style>
  .stage { position: relative; padding-bottom: 120px; }
  .float { position: absolute; z-index: 2; right: -18px; bottom: 0; width: min(330px, 86%); background: var(--panel); border: 1px solid var(--border); border-radius: 14px; box-shadow: var(--shadow); font-size: 13px; overflow: hidden; }
  .float header { display: flex; align-items: center; gap: 8px; padding: 10px 14px; border-bottom: 1px solid var(--border); white-space: nowrap; }
  .float header strong { font-size: 13px; }
  .float header .muted { margin-left: auto; font-size: 11.5px; overflow: hidden; text-overflow: ellipsis; }

  .chat { padding-bottom: 12px; }
  .question { margin: 12px 14px 10px auto; width: fit-content; max-width: 85%; background: var(--panel-2); padding: 7px 12px; border-radius: 14px 14px 4px 14px; }
  .call { display: flex; align-items: center; gap: 8px; margin: 0 14px; padding: 8px 10px; border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow-sm); font-size: 12px; white-space: nowrap; }
  .tool { font-family: var(--mono); font-size: 11.5px; }
  .arg { overflow: hidden; text-overflow: ellipsis; min-width: 0; }
  .state { margin-left: auto; display: flex; align-items: center; gap: 6px; }
  .pulse { animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }

  .dirty { padding: 0 7px; font-size: 10.5px; font-weight: 600; border-radius: var(--pill); background: var(--panel-2); color: var(--muted); }
  .editor .app { margin-left: auto; }
  pre { margin: 0; padding: 12px 14px 16px; font-family: var(--mono); font-size: 12px; line-height: 1.7; white-space: pre-wrap; }
  .h { font-weight: 700; }
  .caret { display: inline-block; width: 1.5px; height: 1.1em; margin-left: 1px; vertical-align: -2px; background: var(--accent); animation: blink 1s steps(1) infinite; }
  @keyframes blink { 50% { opacity: 0; } }

  .note { padding: 12px 16px 14px; }
  h4 { margin: 0 0 8px; font-family: var(--serif); font-size: 17px; font-weight: 600; letter-spacing: -.01em; }
  .note ul { margin: 0; padding-left: 18px; line-height: 1.7; }
  .added { background: color-mix(in oklab, var(--accent) 14%, transparent); border-radius: 4px; padding: 0 4px; margin-left: -4px; }

  @media (max-width: 760px) {
    .stage { padding-bottom: 150px; }
    .float { right: 8px; width: calc(100% - 16px); }
  }
  @media (prefers-reduced-motion: reduce) { .caret { animation: none; } }
</style>
