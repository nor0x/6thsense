<script lang="ts">
  import { fade, fly, scale } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import Logo from '../../lib/components/Logo.svelte'
  import { inView, play, reducedMotion, typeInto, wait } from '../motion'
  import { userOs } from '../downloads.svelte'
  import FileWindow from './FileWindow.svelte'
  import FileList, { type FileRow } from './FileList.svelte'

  // The Skills folder: a dropped skill folder is a draft until its SKILL.md is valid, then a skill every connected
  // assistant can install.
  const DESCRIPTION = 'Writes release notes from merged pull requests.'

  const start = (): FileRow[] => [
    { id: 'api', name: 'api-style', kind: 'folder', meta: 'Skill · 2 files', state: 'local' },
    { id: 'weekly', name: 'weekly-report', kind: 'folder', meta: 'Skill · 1 file', state: 'cloud' },
    { id: 'voice', name: 'writing-voice', kind: 'folder', meta: 'Skill · 3 files', state: 'cloud' },
  ]

  const os = userOs === 'mac' ? 'mac' : 'windows'
  let rows = $state(start())
  let status = $state('Up to date')
  let card = $state(false)
  let overlay = $state<'none' | 'editor' | 'agent'>('none')
  let typed = $state('')
  let installed = $state<'none' | 'pending' | 'done'>('none')
  let active = $state(false)

  const skill = () => rows.find(r => r.id === 'changelog')

  function finished() {
    rows = [{ id: 'changelog', name: 'changelog', kind: 'folder', meta: 'Skill · 2 files', state: 'local' }, ...start()]
    typed = DESCRIPTION
    installed = 'done'
    overlay = 'agent'
  }
  if (reducedMotion) finished()

  async function scene(signal: AbortSignal) {
    rows = start()
    status = 'Up to date'; card = false; overlay = 'none'; typed = ''; installed = 'none'
    await wait(900, signal)
    // A skill folder is dropped in; its SKILL.md has no description yet, so it stays a draft.
    card = true
    await wait(1500, signal)
    card = false
    rows.unshift({ id: 'changelog', name: 'changelog', kind: 'folder', meta: 'Checking SKILL.md…', state: 'sync', tag: 'Draft' })
    status = 'Syncing 2 items'
    await wait(1500, signal)
    skill()!.meta = 'SKILL.md needs a description'
    skill()!.state = 'local'
    status = 'Up to date'
    await wait(1600, signal)
    // Fix it in any editor …
    overlay = 'editor'
    await wait(900, signal)
    await typeInto(DESCRIPTION, s => (typed = s), signal, 36)
    await wait(600, signal)
    overlay = 'none'
    skill()!.state = 'up'
    status = 'Uploading 1 change'
    await wait(1200, signal)
    // … and it becomes a skill in place.
    Object.assign(skill()!, { state: 'local', tag: undefined, meta: 'Skill · 2 files', fresh: true })
    status = 'Up to date'
    await wait(1500, signal)
    // Any connected assistant can install it.
    overlay = 'agent'
    await wait(900, signal)
    installed = 'pending'
    await wait(1200, signal)
    installed = 'done'
    await wait(3600, signal)
    overlay = 'none'
    await wait(500, signal)
  }

  $effect(() => { if (active && !reducedMotion) return play(scene) })
</script>

<div class="stage" {@attach inView(v => (active = v))}>
  <FileWindow {os} path={['SixthSense', 'Skills']} {status} sidebar={false} height={300}>
    <FileList {rows} />
  </FileWindow>

  {#if card}
    <div class="card" in:fly={{ x: 60, y: -40, duration: 750, easing: cubicOut }} out:scale={{ start: 0.9, duration: 280 }}>
      <span class="dir"></span>
      <div><strong>changelog</strong><span class="muted">SKILL.md, scripts/collect_prs.py</span></div>
    </div>
  {/if}

  {#key overlay}
    {#if overlay === 'editor'}
      <div class="float" in:fly={{ y: 16, duration: 450, easing: cubicOut }} out:fade={{ duration: 250 }}>
        <header><strong>changelog/SKILL.md</strong></header>
        <pre>---
name: changelog
description: {typed}<span class="caret"></span>
---
Collect the pull requests merged since the last tag…</pre>
      </div>
    {:else if overlay === 'agent'}
      <div class="float" in:fly={{ y: 16, duration: 450, easing: cubicOut }} out:fade={{ duration: 250 }}>
        <header><strong>Claude Code</strong><span class="muted">SixthSense connected</span></header>
        <div class="call">
          <Logo size={15} />
          <span class="tool">download_skills</span>
          <span class="arg muted">“changelog”</span>
          <span class="state muted">
            {#if installed === 'pending'}<span class="orb pulse"></span>Installing…{:else if installed === 'done'}<span in:fade={{ duration: 200 }}>2 files</span>{/if}
          </span>
        </div>
        {#if installed === 'done'}
          <p class="said" in:fly={{ y: 6, duration: 350, easing: cubicOut }}>Installed <code>changelog</code> in <code>.claude/skills/</code>. I’ll use it the next time you ask for release notes.</p>
        {/if}
      </div>
    {/if}
  {/key}
</div>

<style>
  .stage { position: relative; padding: 26px 0 112px; }
  .card { position: absolute; top: 0; right: -18px; z-index: 2; display: flex; align-items: center; gap: 12px; padding: 12px 14px; background: var(--panel); border: 1px solid var(--border); border-radius: 14px; box-shadow: var(--shadow); font-size: 13px; }
  .card div { display: flex; flex-direction: column; gap: 1px; }
  .card .muted { font-size: 11.5px; font-family: var(--mono); }
  .dir { position: relative; width: 38px; height: 28px; border: 1px solid var(--border); border-radius: 3px 6px 6px 6px; background: var(--panel-2); }
  .dir::before { content: ''; position: absolute; left: -1px; top: -6px; width: 16px; height: 6px; border: 1px solid var(--border); border-bottom: none; border-radius: 3px 3px 0 0; background: var(--panel-2); }

  .float { position: absolute; z-index: 2; right: -18px; bottom: 0; width: min(340px, 88%); background: var(--panel); border: 1px solid var(--border); border-radius: 14px; box-shadow: var(--shadow); font-size: 13px; overflow: hidden; }
  .float header { display: flex; align-items: center; gap: 8px; padding: 10px 14px; border-bottom: 1px solid var(--border); white-space: nowrap; }
  .float header .muted { margin-left: auto; font-size: 11.5px; }
  pre { margin: 0; padding: 12px 14px 14px; font-family: var(--mono); font-size: 11.5px; line-height: 1.7; white-space: pre-wrap; }
  .caret { display: inline-block; width: 1.5px; height: 1.1em; margin-left: 1px; vertical-align: -2px; background: var(--accent); animation: blink 1s steps(1) infinite; }
  @keyframes blink { 50% { opacity: 0; } }

  .call { display: flex; align-items: center; gap: 8px; margin: 12px 14px 0; padding: 8px 10px; border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow-sm); font-size: 12px; white-space: nowrap; }
  .tool { font-family: var(--mono); font-size: 11.5px; }
  .arg { overflow: hidden; text-overflow: ellipsis; min-width: 0; }
  .state { margin-left: auto; display: flex; align-items: center; gap: 6px; }
  .pulse { animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }
  .said { margin: 10px 14px 14px; line-height: 1.55; }
  .said code { font-family: var(--mono); font-size: 11.5px; background: var(--panel-2); padding: 1px 5px; border-radius: 5px; }
  .float:not(:has(.said)) { padding-bottom: 12px; }

  @media (max-width: 760px) {
    .stage { padding-bottom: 150px; }
    .card { right: 8px; }
    .float { right: 8px; width: calc(100% - 16px); }
  }
  @media (prefers-reduced-motion: reduce) { .caret { animation: none; } }
</style>
