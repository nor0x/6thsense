<script lang="ts">
  import Logo from './Logo.svelte'
  import { api, download } from '../api'
  import { app, VIEWS } from '../state.svelte'
  import AccountPanel from './AccountPanel.svelte'

  let accountOpen = $state(false)

  const icons: Record<string, string> = { folders: '▤', topics: '◎', graph: '⋰', canvas: '▦' }
  const themeIcon = { system: '◐', light: '○', dark: '●' } as const
  const connectedCount = $derived(app.connectors.filter(c => c.connection).length)
  const busy = $derived(!!app.status && (app.status.ingest.pending > 0 || app.status.ingest.reorganizing))

  async function reorganize() {
    await api.reorganize()
    app.notify('Reorganizing topics…')
    app.schedulePoll(500)
  }

  async function exportAs(kind: 'db' | 'markdown') {
    try { await download(`/export/${kind}`, kind === 'db' ? 'knowledge.db' : 'knowledge-markdown.zip') }
    catch (e) { app.notify(`Export failed: ${(e as Error).message}`) }
  }
</script>

<svelte:window onkeydown={e => { if (e.key === 'Escape' && app.navOpen) app.navOpen = false }} />

{#if app.navOpen}
  <button class="scrim" aria-label="Close menu" tabindex="-1" onclick={() => (app.navOpen = false)}></button>
{/if}

<nav class="sidebar" class:open={app.navOpen}>
  <div class="brand">
    <Logo size={36} />
    <div>
      <strong>SixthSense</strong>
      <div class="muted small">{app.me?.mode === 'local' ? app.me.file : app.me?.user}</div>
    </div>
    <button class="theme" title="Theme: {app.theme} (click to change)" aria-label="Theme: {app.theme}" onclick={() => app.cycleTheme()}>{themeIcon[app.theme]}</button>
  </div>

  <button class="search" onclick={() => { app.navOpen = false; app.paletteOpen = true }}>
    <span>Search knowledge…</span><kbd>Ctrl K</kbd>
  </button>
  <button class="primary new" onclick={() => app.createNote()}>+ New note</button>

  <div class="section muted small">Views</div>
  {#each VIEWS as v (v.id)}
    <button class="nav ghost" class:is-active={app.view === v.id} title={v.hint} onclick={() => app.setView(v.id)}>
      <span class="icon">{icons[v.id]}</span>{v.label}
    </button>
  {/each}

  <div class="section muted small">Sources</div>
  <button class="nav ghost" class:is-active={app.view === 'connectors'} title="Connect Microsoft 365 and other services; search them and add what matters" onclick={() => app.setView('connectors')}>
    <span class="icon">⇄</span>Connectors
    {#if connectedCount}<span class="count" title="{connectedCount} connected">{connectedCount}</span>{/if}
  </button>

  <div class="section muted small">Agents</div>
  <button class="nav ghost" class:is-active={app.view === 'skills'} title="Agent Skills your agents can install from here" onclick={() => app.setView('skills')}>
    <span class="icon">✦</span>Skills
  </button>
  <button class="nav ghost" class:is-active={app.view === 'mcp'} title="Your own MCP servers: SixthSense passes them on to your agents" onclick={() => app.setView('mcp')}>
    <span class="icon">⌘</span>MCP servers
  </button>

  <div class="section muted small">Recent</div>
  <div class="recent">
    {#each app.notes.slice(0, 8) as n (n.id)}
      <button class="nav ghost recent-item" class:is-active={app.selectedNoteId === n.id} onclick={() => app.openNote(n.id)}><span class="label">{n.title}</span></button>
    {/each}
  </div>

  <div class="footer">
    {#if app.status}
      <div class="stats small">
        <span><b>{app.status.notes}</b> notes</span>
        <span><b>{app.status.entities}</b> entities</span>
        <span><b>{app.status.topics}</b> topics</span>
      </div>
      <div class="small indexing" class:busy><span class="pulse"></span>
        {#if app.status.ingest.reorganizing}Reorganizing topics…
        {:else if app.status.ingest.pending > 0}Indexing {app.status.ingest.pending}…
        {:else}Up to date{/if}
      </div>
      {#if !app.me?.embeddingModel}
        <div class="small warn" title="Configure Ai:Embeddings in ~/.sixthsense/config.json">● No embedding model — keyword search only</div>
      {/if}
    {/if}
    <div class="tools">
      <button class="ghost small" onclick={reorganize} disabled={busy || !app.me?.embeddingModel} title="Recluster notes into topics">Reorganize</button>
      <button class="ghost small" onclick={() => exportAs('markdown')} title="Download all notes as markdown">Export .md</button>
      <button class="ghost small" onclick={() => exportAs('db')} title="Download the knowledge file">Export .db</button>
      <button class="ghost small" class:dev-active={app.view === 'activity'} onclick={() => app.setView('activity')} title="What agents and AI models did with your knowledge">Activity</button>
      <button class="ghost small" class:dev-active={app.view === 'dev'} onclick={() => app.setView('dev')} title="Raw tables, graph and SQL as stored in the knowledge file">Developer</button>
      {#if app.me?.mode === 'hosted'}
        <button class="ghost small" onclick={() => { app.navOpen = false; accountOpen = true }} title="Your account, API keys and MCP setup">Account</button>
      {/if}
      <button class="ghost small" onclick={() => app.openWelcome()} title="What SixthSense is for, and a quick tour">About</button>
    </div>
  </div>
</nav>

{#if accountOpen}
  <AccountPanel onclose={() => (accountOpen = false)} />
{/if}

<style>
  .sidebar { width: 240px; flex-shrink: 0; display: flex; flex-direction: column; gap: 2px; padding: 16px 12px; border-right: 1px solid var(--border); background: var(--panel); min-height: 0; }
  .brand { display: flex; gap: 10px; align-items: center; padding: 0 4px 12px; }
  .brand > div { flex: 1; min-width: 0; }
  .brand .small { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .brand strong { font-size: 15px; letter-spacing: -.01em; }
  .theme { width: 30px; height: 30px; padding: 0; display: grid; place-items: center; font-size: 14px; flex-shrink: 0; }
  .small { font-size: 12px; }
  .search { display: flex; justify-content: space-between; align-items: center; color: var(--muted); text-align: left; }
  .new { margin: 8px 0 6px; }
  .section { padding: 14px 10px 4px; text-transform: uppercase; letter-spacing: .08em; font-size: 10.5px; }
  .nav { display: flex; align-items: center; gap: 10px; text-align: left; padding: 5px 10px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; color: var(--muted); }
  .nav:hover, .nav.is-active { color: var(--text); }
  .nav.is-active { background: transparent; }
  .icon { width: 16px; text-align: center; }
  .count { margin-left: auto; font-size: 11px; min-width: 18px; padding: 0 6px; border: 1px solid var(--border); border-radius: var(--pill); text-align: center; color: var(--muted); font-weight: 400; }
  .recent { display: flex; flex-direction: column; gap: 1px; overflow: auto; min-height: 0; flex: 1; }
  .recent-item { font-size: 13px; }
  .label { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .footer { border-top: 1px solid var(--border); padding-top: 12px; display: flex; flex-direction: column; gap: 6px; }
  .stats { display: flex; gap: 10px; color: var(--muted); }
  .stats b { color: var(--text); font-weight: 600; }
  .indexing { display: flex; align-items: center; gap: 6px; color: var(--muted); }
  .pulse { width: 7px; height: 7px; border-radius: 50%; background: var(--glass); box-shadow: var(--glass-shadow); }
  .indexing.busy { color: var(--text); }
  .indexing.busy .pulse { animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }
  .warn { color: var(--muted); }
  .tools { display: flex; flex-wrap: wrap; gap: 2px; }
  .tools button { position: relative; padding: 3px 10px; color: var(--muted); }
  .tools button:hover, .tools button.dev-active { color: var(--text); }
  .tools button.dev-active::after { content: ''; position: absolute; height: 3px; border-radius: 2px; background: var(--rod); box-shadow: var(--rod-shadow); left: 10px; right: 10px; bottom: -1px; }
  .scrim { display: none; }

  /* Phones: the sidebar becomes a drawer, opened from the top bar in App.svelte. */
  @media (max-width: 760px) {
    .sidebar { position: fixed; inset: 0 auto 0 0; z-index: 40; width: min(300px, 85vw); padding-top: max(16px, env(safe-area-inset-top)); padding-bottom: max(16px, env(safe-area-inset-bottom)); transform: translateX(-100%); visibility: hidden; transition: transform .2s ease, visibility 0s .2s; box-shadow: none; }
    .sidebar.open { transform: none; visibility: visible; transition: transform .2s ease; box-shadow: var(--shadow); }
    .scrim { display: block; position: fixed; inset: 0; z-index: 39; border: 0; border-radius: 0; padding: 0; background: rgb(0 0 0 / .35); box-shadow: none; cursor: default; }
    .scrim:hover { box-shadow: none; }
    .nav { padding: 9px 10px; font-size: 15px; }
    .recent-item { font-size: 14px; }
    .tools { gap: 4px; }
    .tools button { padding: 7px 12px; }
  }
</style>
