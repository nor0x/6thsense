<script lang="ts">
  import type { Snippet } from 'svelte'
  import { fade } from 'svelte/transition'
  import Logo from '../../lib/components/Logo.svelte'
  import Icon from './Icon.svelte'

  /**
   * An Explorer (Windows) or Finder (Mac) window, open on the SixthSense folder: the sidebar entry the desktop app
   * adds, the path, the files (children) and a status bar.
   */
  let { os, path, status = '', sidebar = true, height, children }: {
    os: 'windows' | 'mac'
    path: string[]
    status?: string
    sidebar?: boolean
    height?: number
    children: Snippet
  } = $props()

  const PLACES = {
    windows: [{ head: '', items: ['Home', 'Desktop', 'Documents', 'Downloads'] }, { head: '', items: ['OneDrive', 'SixthSense', 'This PC'] }],
    mac: [{ head: 'Favorites', items: ['Desktop', 'Documents', 'Downloads'] }, { head: 'Locations', items: ['iCloud Drive', 'SixthSense'] }],
  }
</script>

<div class="fw {os}" style:height={height ? `${height}px` : null}>
  <div class="titlebar">
    {#if os === 'mac'}
      <span class="lights" aria-hidden="true"><i></i><i></i><i></i></span>
      <span class="crumbs mac-title">
        <span class="back" aria-hidden="true">‹</span>
        {#key path.at(-1)}<strong in:fade={{ duration: 200 }}>{path.at(-1)}</strong>{/key}
      </span>
    {:else}
      <span class="crumbs">
        {#each path as p, i (i)}
          {#if i}<span class="sep">›</span>{/if}<span in:fade={{ duration: 200 }} class:last={i === path.length - 1}>{p}</span>
        {/each}
      </span>
      <span class="controls" aria-hidden="true">–&nbsp;&nbsp;▢&nbsp;&nbsp;✕</span>
    {/if}
  </div>
  <div class="body">
    {#if sidebar}
      <nav class="side" aria-hidden="true">
        {#each PLACES[os] as group, g (g)}
          <div class="group">
            {#if group.head}<span class="head">{group.head}</span>{/if}
            {#each group.items as item (item)}
              <span class="place" class:here={item === 'SixthSense'}>
                {#if item === 'SixthSense'}<span class="mark"><Logo size={14} /></span>{:else}<span class="dot"></span>{/if}
                {item}
              </span>
            {/each}
          </div>
        {/each}
      </nav>
    {/if}
    <div class="main">
      <div class="content">{@render children()}</div>
      <div class="statusbar">
        {#key status}
          <span class="status" in:fade={{ duration: 220 }}>
            {#if status}<span class="sync"><Icon name={status.startsWith('Up to date') ? 'check' : 'sync'} size={13} /></span>{status}{/if}
          </span>
        {/key}
      </div>
    </div>
  </div>
</div>

<style>
  .fw { position: relative; display: flex; flex-direction: column; overflow: hidden; background: var(--panel); border: 1px solid var(--border); border-radius: 14px; box-shadow: var(--shadow); font-size: 13.5px; }
  .titlebar { display: flex; align-items: center; gap: 14px; height: 44px; flex-shrink: 0; padding: 0 16px; border-bottom: 1px solid var(--border); background: var(--panel-2); }
  .crumbs { display: flex; align-items: center; gap: 8px; min-width: 0; flex: 1; white-space: nowrap; overflow: hidden; color: var(--muted); }
  .crumbs .last { color: var(--text); font-weight: 550; }
  .sep { opacity: .6; }
  .controls { color: var(--muted); font-size: 12px; letter-spacing: .05em; }
  .lights { display: flex; gap: 7px; }
  .lights i { width: 11px; height: 11px; border-radius: 50%; background: color-mix(in oklab, var(--muted) 45%, var(--panel-2)); }
  .mac-title { gap: 10px; }
  .mac-title strong { color: var(--text); font-weight: 650; }
  .back { font-size: 18px; line-height: 1; }

  .body { flex: 1; min-height: 0; display: flex; }
  .side { width: 172px; flex-shrink: 0; padding: 10px 8px; border-right: 1px solid var(--border); display: flex; flex-direction: column; gap: 12px; }
  .mac .side { background: color-mix(in oklab, var(--panel-2) 55%, var(--panel)); }
  .group { display: flex; flex-direction: column; gap: 1px; }
  .head { padding: 0 10px 4px; font-size: 11px; font-weight: 600; color: var(--muted); }
  .place { display: flex; align-items: center; gap: 9px; height: 28px; padding: 0 10px; border-radius: 7px; color: var(--muted); white-space: nowrap; font-size: 13px; }
  .dot { width: 14px; height: 10px; border-radius: 2px; border: 1.2px solid currentColor; opacity: .55; }
  .mark { display: inline-flex; width: 14px; justify-content: center; }
  .here { color: var(--text); font-weight: 600; background: color-mix(in oklab, var(--accent) 13%, transparent); }

  .main { flex: 1; min-width: 0; display: flex; flex-direction: column; }
  .content { position: relative; flex: 1; min-height: 0; overflow: hidden; }
  .statusbar { height: 32px; flex-shrink: 0; display: flex; align-items: center; padding: 0 16px; border-top: 1px solid var(--border); font-size: 12px; color: var(--muted); }
  .status { display: flex; align-items: center; gap: 7px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .sync { display: grid; place-items: center; color: var(--accent); }

  @media (max-width: 760px) {
    .side { display: none; }
  }
</style>
