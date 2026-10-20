<script lang="ts">
  import { fade } from 'svelte/transition'
  import { downloads, formatDate, formatSize, userOs, type Kind, type Os } from './downloads.svelte'
  import Icon from './demos/Icon.svelte'

  // Every build of the latest release, by app and platform. Platforms without a build say so instead of disappearing.
  interface Slot { kind: Kind; os: Os; name: string; requires?: string; missing: string }

  const GROUPS: { title: string; text: string; slots: Slot[] }[] = [
    {
      title: 'Desktop app',
      text: 'The SixthSense folder in Explorer or Finder, with an icon in the taskbar or menu bar. It includes the command-line app, which it runs for knowledge kept on your computer.',
      slots: [
        { kind: 'desktop', os: 'windows', name: 'Windows', requires: 'Windows 10 (1809 or later) or 11', missing: 'Not in this release' },
        { kind: 'desktop', os: 'mac', name: 'Mac', requires: 'macOS 14 or later', missing: 'Coming soon' },
      ],
    },
    {
      title: 'Command-line app',
      text: 'One file, nothing to install: the web app on your own computer (sixthsense serve), an MCP server for your agents (sixthsense mcp), or a server for your team (sixthsense host).',
      slots: [
        { kind: 'cli', os: 'windows', name: 'Windows', missing: 'Not in this release' },
        { kind: 'cli', os: 'mac', name: 'Mac', missing: 'Not in this release' },
        { kind: 'cli', os: 'linux', name: 'Linux', missing: 'Not in this release' },
      ],
    },
  ]

  let copied = $state<string | null>(null)
  async function copy(sha: string) {
    try {
      await navigator.clipboard.writeText(sha)
      copied = sha
      setTimeout(() => { if (copied === sha) copied = null }, 1600)
    } catch { /* no clipboard: the full hash is in the title */ }
  }
</script>

<div class="list">
  <p class="release muted">
    {#if downloads.status === 'ready' && downloads.release}
      <span class="version" in:fade={{ duration: 250 }}><span class="orb"></span>Version {downloads.release.version}{#if downloads.release.published}, released {formatDate(downloads.release.published)}{/if}</span>
    {:else if downloads.status === 'none'}
      <span in:fade={{ duration: 250 }}>The first release hasn’t been published yet. Check back soon, or use SixthSense <a href="/login">in the browser</a> in the meantime.</span>
    {:else}
      &nbsp;
    {/if}
  </p>

  {#each GROUPS as g (g.title)}
    <section class="group">
      <div class="intro">
        <h3>{g.title}</h3>
        <p>{g.text}</p>
      </div>
      <ul>
        {#each g.slots as s (s.kind + s.os)}
          {@const b = downloads.find(s.kind, s.os)}
          <li class:mine={s.os === userOs} class:missing={downloads.status !== 'loading' && !b}>
            <span class="os"><Icon name={s.os} size={20} /></span>
            <div class="what">
              <strong>{s.name}{#if b}<span class="arch">{b.arch}</span>{/if}{#if s.os === userOs}<span class="you">Your computer</span>{/if}</strong>
              <span class="muted">{[s.requires ?? b?.file, b && formatSize(b.size)].filter(Boolean).join(' · ')}</span>
              {#if b?.sha256}
                <button class="sha" title="SHA-256: {b.sha256} (click to copy)" onclick={() => copy(b.sha256)}>
                  <Icon name="copy" size={12} />{copied === b.sha256 ? 'Copied' : `SHA-256 ${b.sha256.slice(0, 10)}…`}
                </button>
              {/if}
            </div>
            {#if b}
              <a class="button {s.os === userOs ? 'primary' : ''}" href={b.url} download={b.file}><Icon name="download" />Download</a>
            {:else if downloads.status !== 'loading'}
              <span class="soon">{downloads.status === 'none' ? 'Coming soon' : s.missing}</span>
            {/if}
          </li>
        {/each}
      </ul>
    </section>
  {/each}
</div>

<style>
  .list { display: flex; flex-direction: column; gap: 36px; }
  .release { margin: 0; text-align: center; font-size: 14px; min-height: 1.5em; }
  .version { display: inline-flex; align-items: center; gap: 9px; }
  .release a { color: inherit; }
  .group { display: grid; grid-template-columns: minmax(0, 4fr) minmax(0, 7fr); gap: clamp(24px, 4vw, 64px); padding-top: 32px; border-top: 1px solid var(--border); }
  h3 { margin: 0 0 10px; font-size: 22px; letter-spacing: -.02em; }
  .intro p { margin: 0; font-size: 15px; line-height: 1.6; color: var(--ink-2); }
  ul { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 10px; }
  li { display: flex; align-items: center; gap: 16px; padding: 16px 18px; background: var(--panel); border: 1px solid var(--border); border-radius: 16px; box-shadow: var(--shadow-sm); transition: box-shadow .2s; }
  li.mine { box-shadow: var(--shadow-md), 0 10px 32px var(--accent-glow); }
  li.missing { box-shadow: none; background: transparent; border-style: dashed; }
  .os { display: grid; place-items: center; width: 42px; height: 42px; flex-shrink: 0; border-radius: 12px; background: var(--panel-2); }
  .what { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: 3px; }
  .what strong { display: flex; align-items: center; gap: 8px; font-size: 15.5px; }
  .what .muted { font-size: 13px; }
  .arch { font-weight: 450; color: var(--muted); }
  .you { padding: 1px 9px; font-size: 11px; font-weight: 600; border-radius: var(--pill); color: var(--accent); background: color-mix(in oklab, var(--accent) 12%, transparent); }
  .sha { align-self: flex-start; display: inline-flex; align-items: center; gap: 6px; margin-top: 2px; padding: 1px 0; border: none; background: none; box-shadow: none; font-family: var(--mono); font-size: 11px; color: var(--muted); cursor: copy; }
  .sha:hover { color: var(--text); box-shadow: none; }
  a.button { gap: 8px; }
  .soon { font-size: 13px; color: var(--muted); white-space: nowrap; }

  @media (max-width: 960px) {
    .group { grid-template-columns: minmax(0, 1fr); gap: 20px; }
  }
  @media (max-width: 520px) {
    li { flex-wrap: wrap; padding: 14px; }
    li a.button { width: 100%; }
  }
</style>
