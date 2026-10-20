<script lang="ts" module>
  /** A row in a file manager. `state` is the sync status Explorer and Finder show next to it. */
  export interface FileRow {
    id: string
    name: string
    kind: 'folder' | 'file'
    /** Topic hue: folders are topics, tinted as in the app. */
    hue?: number
    meta?: string
    state?: 'cloud' | 'local' | 'sync' | 'up'
    tag?: string
    fresh?: boolean
  }
</script>

<script lang="ts">
  import { flip } from 'svelte/animate'
  import { fade, slide } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import Icon from './Icon.svelte'

  // The file list of the download page's Explorer / Finder windows.
  let { rows, selected = null }: { rows: FileRow[]; selected?: string | null } = $props()

  const STATE_LABEL = { cloud: 'Available when online', local: 'On this device', sync: 'Syncing', up: 'Uploading' }
</script>

<ul class="files">
  {#each rows as r (r.id)}
    <li class="file" class:fresh={r.fresh} class:selected={selected === r.id}
      animate:flip={{ duration: 450, easing: cubicOut }} in:slide={{ duration: 380 }} out:fade={{ duration: 260 }}>
      <span class="kind" style:color={r.hue != null ? `hsl(${r.hue} 58% 56%)` : null}><Icon name={r.kind} /></span>
      <span class="label">
        <span class="name">{r.name}</span>
        {#if r.tag}<span class="tag" in:fade={{ duration: 250 }}>{r.tag}</span>{/if}
      </span>
      <span class="meta">{r.meta ?? ''}</span>
      <span class="state" title={r.state ? STATE_LABEL[r.state] : undefined}>
        {#if r.state}{#key r.state}<span class="state-icon {r.state}" in:fade={{ duration: 200 }}><Icon name={r.state === 'local' ? 'check' : r.state} size={14} /></span>{/key}{/if}
      </span>
    </li>
  {/each}
</ul>

<style>
  .files { list-style: none; margin: 0; padding: 6px 8px; }
  .file { display: grid; grid-template-columns: 18px minmax(0, 1fr) auto 18px; align-items: center; gap: 10px; height: 34px; padding: 0 10px; border-radius: 8px; font-size: 13.5px; white-space: nowrap; }
  .kind { display: grid; place-items: center; color: var(--muted); }
  .label { display: flex; align-items: center; gap: 10px; min-width: 0; }
  .name { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .meta { justify-self: end; padding-left: 12px; font-size: 12px; color: var(--muted); font-variant-numeric: tabular-nums; }
  .tag { flex-shrink: 0; padding: 1px 8px; font-size: 11px; font-weight: 600; border: 1px solid var(--border); border-radius: var(--pill); color: var(--muted); }
  .state { display: grid; place-items: center; color: var(--muted); }
  .state-icon { display: grid; place-items: center; }
  .state-icon.local { color: var(--accent); }
  .selected { background: color-mix(in oklab, var(--accent) 14%, transparent); }
  .fresh { font-weight: 600; animation: arrive 2.6s ease-out; }
  @keyframes arrive { 0%, 30% { background: color-mix(in oklab, var(--accent) 12%, transparent); } 100% { background: transparent; } }
  .selected.fresh { animation: none; }
</style>
