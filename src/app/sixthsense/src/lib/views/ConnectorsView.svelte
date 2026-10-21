<script lang="ts">
  import { api, webUrl, type ConnectorStatus, type ExternalItem, type ExternalItemContent } from '../api'
  import { app } from '../state.svelte'
  import { createRenderer } from '../markdown'

  /** Services we plan to support next; shown so people see where this is going. */
  const PLANNED = [
    { name: 'Google', description: 'Gmail, Google Calendar and Drive' },
    { name: 'GitHub', description: 'Issues, pull requests, discussions and READMEs' },
    { name: 'Slack', description: 'Channels, threads and saved messages' },
    { name: 'Notion', description: 'Pages and databases' },
  ]
  const SOURCE_ICONS: Record<string, string> = { mail: '✉', calendar: '◷', files: '⧉', onenote: '✎', todo: '☑' }
  const WHEN = [
    { id: '', label: 'Any time' },
    { id: '7d', label: 'Past week' },
    { id: '1m', label: 'Past month' },
    { id: '1y', label: 'Past year' },
  ]

  let selectedId = $state<string | null>(null)
  let source = $state('')
  let search = $state('')
  let query = $state('')
  let since = $state('')
  let items = $state<ExternalItem[]>([])
  let next = $state<string | null>(null)
  let warnings = $state<string[]>([])
  let loading = $state(false)
  let error = $state<string | null>(null)
  let checked = $state<Set<string>>(new Set())
  let folder = $state('')
  let saving = $state(false)
  let previewRef = $state<string | null>(null)
  let preview = $state<ExternalItemContent | null>(null)
  let previewError = $state<string | null>(null)
  let busy = $state<string | null>(null)

  const render = createRenderer(() => app.notes)
  const local = $derived(app.me?.mode === 'local')
  const connected = $derived(app.connectors.filter(c => c.connection))
  // The service being browsed: the one picked, else the first connected one.
  const active = $derived(connected.find(c => c.id === selectedId) ?? connected[0] ?? null)
  const sourceName = (c: ConnectorStatus | null, id: string) => c?.sources.find(s => s.id === id)?.name ?? id
  const groups = $derived.by(() => {
    const out: { source: string; items: ExternalItem[] }[] = []
    for (const i of items) {
      if (out.at(-1)?.source !== i.source) out.push({ source: i.source, items: [] })
      out.at(-1)!.items.push(i)
    }
    return out
  })

  $effect(() => { app.loadConnectors() })

  // Search again whenever the service, source, keywords or dates change. Keyed by id: reloading the connector list
  // (e.g. after a failed search) must not search again by itself.
  const activeId = $derived(active && !active.connection?.lastError ? active.id : null)
  $effect(() => {
    const id = activeId
    const params = { source, q: query, since }
    if (id) load(id, params)
  })

  async function load(id: string, params: { source: string; q: string; since: string }) {
    loading = true
    error = null
    try {
      const page = await api.searchConnector(id, { q: params.q, source: params.source || null, since: params.since || null, top: params.source ? 25 : 8 })
      items = page.items
      next = page.next
      warnings = page.warnings ?? []
      checked = new Set()
    } catch (e) {
      items = []
      next = null
      error = (e as Error).message
      // A revoked sign-in shows up on the card.
      app.loadConnectors()
    } finally {
      loading = false
    }
  }

  async function more() {
    if (!active || !next) return
    loading = true
    try {
      const page = await api.searchConnector(active.id, { cursor: next })
      items = [...items, ...page.items]
      next = page.next
    } catch (e) {
      app.notify(`Couldn't load more: ${(e as Error).message}`)
    } finally {
      loading = false
    }
  }

  let searchTimer: ReturnType<typeof setTimeout> | undefined
  function onSearch() {
    clearTimeout(searchTimer)
    searchTimer = setTimeout(() => (query = search.trim()), 350)
  }

  async function connect(c: ConnectorStatus) {
    busy = c.id
    try { location.href = (await api.connect(c.id)).url }
    catch (e) { app.notify(`Couldn't start the sign-in: ${(e as Error).message}`); busy = null }
  }

  async function disconnect(c: ConnectorStatus) {
    if (!confirm(`Disconnect ${c.name}? Agents can no longer search it. Notes you saved from it stay.`)) return
    busy = c.id
    try {
      await api.disconnect(c.id)
      await app.loadConnectors()
      items = []
      preview = null
      previewRef = null
    } finally { busy = null }
  }

  async function open(item: ExternalItem) {
    previewRef = item.ref
    preview = null
    previewError = null
    try {
      const content = await api.connectorItem(item.ref)
      if (previewRef === item.ref) preview = content
    } catch (e) {
      if (previewRef === item.ref) previewError = (e as Error).message
    }
  }

  function toggle(ref: string) {
    const s = new Set(checked)
    if (s.has(ref)) s.delete(ref)
    else s.add(ref)
    checked = s
  }

  async function save(refs: string[]) {
    if (!refs.length) return
    saving = true
    try {
      const results = await api.saveConnectorItems(refs, folder.trim() || null)
      const ok = results.filter(r => r.noteId)
      const failed = results.filter(r => r.error)
      const byRef = new Map(ok.map(r => [r.ref, r.noteId]))
      items = items.map(i => (byRef.has(i.ref) ? { ...i, noteId: byRef.get(i.ref)! } : i))
      if (preview && byRef.has(preview.item.ref)) preview = { ...preview, item: { ...preview.item, noteId: byRef.get(preview.item.ref)! } }
      checked = new Set()
      await app.refresh()
      const parts = []
      if (ok.length) parts.push(ok.length === 1 ? `${ok[0].updated ? 'Updated' : 'Added'} “${ok[0].title}” — indexing…` : `Added ${ok.length} notes — indexing…`)
      if (failed.length) parts.push(`Failed: ${failed.map(f => f.error).join('; ')}`)
      app.notify(parts.join(' · '))
    } catch (e) {
      app.notify(`Couldn't add: ${(e as Error).message}`)
    } finally {
      saving = false
    }
  }

  function when(item: ExternalItem) {
    if (!item.dateUtc) return ''
    const d = new Date(item.dateUtc)
    const today = new Date()
    const time = item.source === 'mail' || item.source === 'calendar'
    if (d.toDateString() === today.toDateString()) return time ? d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : 'Today'
    return d.toLocaleDateString([], { day: 'numeric', month: 'short', year: d.getFullYear() === today.getFullYear() ? undefined : 'numeric' }) +
      (time && item.source === 'calendar' ? ' ' + d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '')
  }

  const openLabel = (s: string) => ({ mail: 'Open in Outlook', calendar: 'Open in Outlook', files: 'Open in OneDrive', onenote: 'Open in OneNote' } as Record<string, string>)[s] ?? 'Open'
  const html = $derived(preview ? render(preview.markdown) : '')
  const mcpTools = ['list_connections', 'search_connected', 'read_connected', 'save_connected', 'microsoft_graph_get']
</script>

{#snippet microsoftLogo()}
  <svg viewBox="0 0 20 20" width="22" height="22" aria-hidden="true">
    <rect x="1" y="1" width="8.5" height="8.5" rx="1.2" fill="currentColor" />
    <rect x="10.5" y="1" width="8.5" height="8.5" rx="1.2" fill="currentColor" opacity=".55" />
    <rect x="1" y="10.5" width="8.5" height="8.5" rx="1.2" fill="currentColor" opacity=".55" />
    <rect x="10.5" y="10.5" width="8.5" height="8.5" rx="1.2" fill="currentColor" opacity=".3" />
  </svg>
{/snippet}

<section class="connectors">
  <header>
    <h2>Connectors</h2>
    <p class="muted">Your mail, calendar and files in other services, one search away for you and your agents. Anything you add becomes a note that remembers where it came from.</p>
  </header>

  <div class="body">
    {#if connected.length}
      <!-- Connected: one compact bar per service, so the browser below gets the room. -->
      <div class="bars">
        {#each connected as c (c.id)}
          {@const conn = c.connection!}
          <div class="bar" class:selected={active?.id === c.id && connected.length > 1}>
            <span class="logo small-logo">{#if c.id === 'microsoft'}{@render microsoftLogo()}{:else}{c.name[0]}{/if}</span>
            <strong>{c.name}</strong>
            <span class="small status"><span class="orb" class:warn={!!conn.lastError}></span>{conn.account}</span>
            {#if conn.lastError}
              <span class="small problem">{conn.lastError}</span>
            {/if}
            <span class="bar-actions">
              {#if conn.lastError}
                <button class="primary" disabled={busy === c.id} onclick={() => connect(c)}>Reconnect</button>
              {:else if connected.length > 1 && active?.id !== c.id}
                <button onclick={() => (selectedId = c.id)}>Browse</button>
              {/if}
              <button class="ghost small" disabled={busy === c.id} onclick={() => disconnect(c)}>Disconnect</button>
            </span>
          </div>
        {/each}
        <div class="small muted later">
          {#each app.connectors.filter(c => !c.connection) as c (c.id)}
            <button class="ghost small" disabled={!c.configured || busy === c.id} onclick={() => connect(c)}>+ {c.name}</button>
          {/each}
          Coming soon: {PLANNED.map(p => p.name).join(' · ')}
        </div>
      </div>
    {:else}
      <div class="cards">
        {#each app.connectors as c (c.id)}
          <article class="card">
            <div class="card-head">
              <span class="logo">{#if c.id === 'microsoft'}{@render microsoftLogo()}{:else}{c.name[0]}{/if}</span>
              <div class="card-title">
                <strong>{c.name}</strong>
                <span class="small muted">{c.description}</span>
              </div>
            </div>
            {#if !c.configured}
              <p class="small muted setup">
                Not set up on this server.
                {#if local}Register an app in Microsoft Entra ID and add its client id to <code>~/.sixthsense/config.json</code>:
                  <code class="block">{`{ "Connectors": { "Microsoft": { "ClientId": "…" } } }`}</code>
                  See <em>docs/configuration.md → Connectors</em>.
                {:else}Ask whoever runs it to set <code>Connectors:Microsoft:ClientId</code>.{/if}
              </p>
            {/if}
            <div class="card-actions">
              <button class="primary" disabled={!c.configured || busy === c.id} onclick={() => connect(c)}>{busy === c.id ? 'Opening sign-in…' : 'Connect'}</button>
            </div>
          </article>
        {/each}
        {#each PLANNED as p (p.name)}
          <article class="card planned">
            <div class="card-head">
              <span class="logo">{p.name[0]}</span>
              <div class="card-title"><strong>{p.name}</strong><span class="small muted">{p.description}</span></div>
            </div>
            <div class="card-actions"><span class="small muted soon">Coming soon</span></div>
          </article>
        {/each}
      </div>
    {/if}

    {#if active && !active.connection?.lastError}
      <div class="browser">
        <div class="toolbar">
          <div class="seg" role="tablist" aria-label="Source">
            <button class:active={source === ''} onclick={() => (source = '')}>All</button>
            {#each active.sources as s (s.id)}
              <button class:active={source === s.id} title={s.hint} onclick={() => (source = s.id)}><span class="glyph">{SOURCE_ICONS[s.id] ?? '•'}</span>{s.name}</button>
            {/each}
          </div>
          <input type="search" placeholder="Search {source ? sourceName(active, source) : active.name}…" bind:value={search} oninput={onSearch} />
          <select bind:value={since} aria-label="Date range">
            {#each WHEN as w (w.id)}<option value={w.id}>{w.label}</option>{/each}
          </select>
        </div>

        {#if checked.size}
          <div class="selection">
            <span><b>{checked.size}</b> selected</span>
            <input bind:value={folder} placeholder="Folder (optional, e.g. Projects/Alpha)" aria-label="Folder" />
            <button class="primary" disabled={saving} onclick={() => save([...checked])}>{saving ? 'Adding…' : 'Add to knowledge'}</button>
            <button class="ghost small" onclick={() => (checked = new Set())}>Clear</button>
          </div>
        {/if}

        <div class="split">
          <div class="results" aria-busy={loading}>
            {#if error}
              <div class="error-box">{error}</div>
            {:else if !items.length && !loading}
              <div class="empty">{query ? `Nothing in ${source ? sourceName(active, source) : active.name} matches “${query}”.` : 'Nothing here yet.'}</div>
            {/if}
            {#each groups as g (g.source)}
              {#if !source}<h3 class="group"><span class="glyph">{SOURCE_ICONS[g.source] ?? '•'}</span>{sourceName(active, g.source)}</h3>{/if}
              <ul>
                {#each g.items as item (item.ref)}
                  <li class="item" class:open={previewRef === item.ref}>
                    <input type="checkbox" checked={checked.has(item.ref)} onchange={() => toggle(item.ref)} aria-label="Select {item.title}" />
                    <button class="ghost line" onclick={() => open(item)}>
                      <span class="top">
                        <span class="title">{item.title}</span>
                        <span class="date muted">{when(item)}</span>
                      </span>
                      {#if item.author || item.details}
                        <span class="meta muted">{[item.author, item.details].filter(Boolean).join(' · ')}</span>
                      {/if}
                      {#if item.snippet}<span class="snippet muted">{item.snippet}</span>{/if}
                    </button>
                    {#if item.noteId}
                      <button class="chip saved" title="Open the note saved from this" onclick={() => app.openNote(item.noteId)}><span class="orb"></span>In knowledge</button>
                    {/if}
                  </li>
                {/each}
              </ul>
            {/each}
            {#if warnings.length}
              <div class="warnings small muted">{#each warnings as w}<div>Skipped {w}</div>{/each}</div>
            {/if}
            {#if next}
              <div class="more"><button onclick={more} disabled={loading}>{loading ? 'Loading…' : 'Load more'}</button></div>
            {:else if loading && !items.length}
              <div class="empty">Searching {active.name}…</div>
            {/if}
          </div>

          <aside class="preview" class:empty-preview={!previewRef}>
            {#if !previewRef}
              <div class="hint">
                <strong>Pick something to read it here.</strong>
                <p class="muted">Tick items and <b>Add to knowledge</b> to keep them: they are indexed with your notes, organized into topics and cited in answers, and each note links back to where it came from.</p>
                <p class="muted">Agents connected to SixthSense can search {active.name} too, with
                  {#each mcpTools as t, i}<code>{t}</code>{i < mcpTools.length - 1 ? ', ' : ''}{/each}.</p>
              </div>
            {:else if previewError}
              <div class="error-box">{previewError}</div>
            {:else if !preview}
              <div class="hint muted">Loading…</div>
            {:else}
              <div class="preview-head">
                <span class="muted small"><span class="glyph">{SOURCE_ICONS[preview.item.source] ?? '•'}</span>{sourceName(active, preview.item.source)}</span>
                <div class="preview-actions">
                  {#if webUrl(preview.item.url)}<a class="button ghost small" href={webUrl(preview.item.url)} target="_blank" rel="noopener noreferrer">{openLabel(preview.item.source)} ↗</a>{/if}
                  {#if preview.item.noteId}
                    <button class="small" onclick={() => app.openNote(preview!.item.noteId)}>Open note</button>
                    <button class="ghost small" disabled={saving} onclick={() => save([preview!.item.ref])} title="Replace the note's text with this version">Update note</button>
                  {:else}
                    <button class="primary small" disabled={saving} onclick={() => save([preview!.item.ref])}>{saving ? 'Adding…' : 'Add to knowledge'}</button>
                  {/if}
                </div>
              </div>
              <div class="prose doc">{@html html}</div>
            {/if}
          </aside>
        </div>
      </div>
    {:else if !connected.length && app.connectors.length}
      <div class="intro muted">
        <p>Connect a service and its content becomes part of what SixthSense can reach: search it here, add what matters to your knowledge, and let your agents look things up through the same MCP connection they already use.</p>
      </div>
    {/if}
  </div>
</section>

<style>
  .connectors { height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { padding: 14px 20px 12px; border-bottom: 1px solid var(--border); display: flex; align-items: baseline; gap: 16px; flex-wrap: wrap; }
  h2 { margin: 0; font-size: 16px; letter-spacing: -.01em; }
  header p { margin: 0; font-size: 12.5px; max-width: 720px; }
  .small { font-size: 12px; }
  .body { flex: 1; min-height: 0; display: flex; flex-direction: column; overflow: auto; }
  .cards { display: grid; grid-template-columns: repeat(auto-fill, minmax(230px, 1fr)); gap: 10px; padding: 14px 20px; }
  .card { border: 1px solid var(--border); border-radius: var(--radius); padding: 12px 14px; display: flex; flex-direction: column; gap: 8px; background: var(--panel); min-width: 0; }
  .card.planned { background: transparent; border-style: dashed; }
  .card.planned .logo, .card.planned strong { color: var(--muted); }
  .card-head { display: flex; gap: 10px; align-items: center; min-width: 0; }
  .logo { width: 34px; height: 34px; border-radius: 10px; border: 1px solid var(--border); display: grid; place-items: center; flex-shrink: 0; font-weight: 650; }
  .card-title { display: flex; flex-direction: column; min-width: 0; }
  .card-title > span { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .status { display: inline-flex; align-items: center; gap: 6px; }
  .orb.warn { background: var(--muted); box-shadow: none; }
  .problem { padding: 3px 10px; border: 1px dashed var(--text); border-radius: var(--pill); }
  .bars { display: flex; flex-direction: column; gap: 6px; padding: 12px 20px; }
  .bar { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; padding: 8px 10px 8px 12px; border: 1px solid var(--border); border-radius: var(--radius); }
  .bar.selected { border-color: var(--text); }
  .small-logo { width: 28px; height: 28px; border-radius: 8px; }
  .small-logo :global(svg) { width: 18px; height: 18px; }
  .bar-actions { margin-left: auto; display: flex; gap: 6px; align-items: center; }
  .bar-actions .primary { padding: 4px 14px; }
  .later { display: flex; align-items: center; gap: 4px 10px; flex-wrap: wrap; padding: 0 2px; }
  .later button { padding: 2px 10px; }
  .setup { margin: 0; line-height: 1.5; }
  .setup code { font-family: var(--mono); font-size: 11px; }
  .setup code.block { display: block; margin: 4px 0; padding: 6px 8px; background: var(--panel-2); border-radius: 6px; overflow-x: auto; white-space: nowrap; }
  .card-actions { display: flex; gap: 6px; align-items: center; margin-top: auto; }
  .card-actions .primary { padding: 5px 16px; }
  .soon { padding: 3px 0; }
  .intro { max-width: 620px; margin: 8px auto 32px; padding: 0 20px; text-align: center; font-size: 13px; line-height: 1.55; }

  .browser { flex: 1; min-height: 420px; display: flex; flex-direction: column; border-top: 1px solid var(--border); }
  .toolbar { display: flex; align-items: center; gap: 10px; padding: 10px 20px; border-bottom: 1px solid var(--border); flex-wrap: wrap; }
  .toolbar .seg { flex-wrap: nowrap; overflow-x: auto; max-width: 100%; scrollbar-width: none; }
  .toolbar .seg button { white-space: nowrap; flex-shrink: 0; }
  .toolbar input { flex: 1; min-width: 160px; max-width: 360px; padding: 5px 12px; font-size: 13px; border-radius: var(--pill); }
  .toolbar select { padding: 4px 8px; font-size: 12px; width: auto; }
  .glyph { display: inline-block; width: 1.2em; text-align: center; margin-right: 3px; color: var(--muted); }
  .seg .active .glyph { color: var(--text); }
  .selection { display: flex; align-items: center; gap: 10px; padding: 8px 20px; border-bottom: 1px solid var(--border); background: var(--panel-2); font-size: 13px; flex-wrap: wrap; }
  .selection input { width: 260px; padding: 4px 12px; font-size: 12px; border-radius: var(--pill); }
  .selection .primary { padding: 5px 16px; }
  .split { flex: 1; min-height: 0; display: grid; grid-template-columns: minmax(320px, 1fr) minmax(0, 1.15fr); }
  .results { overflow: auto; padding: 4px 12px 20px 20px; border-right: 1px solid var(--border); }
  .group { font-size: 10.5px; text-transform: uppercase; letter-spacing: .08em; color: var(--muted); margin: 16px 0 4px; font-weight: 500; display: flex; align-items: center; }
  ul { list-style: none; margin: 0; padding: 0; }
  .item { display: grid; grid-template-columns: 18px minmax(0, 1fr); align-items: start; gap: 4px 8px; padding: 2px 0; border-top: 1px solid var(--border); position: relative; }
  .item:first-child { border-top: none; }
  .item.open { background: var(--panel-2); border-radius: 10px; border-top-color: transparent; }
  .item.open + .item { border-top-color: transparent; }
  .item input { margin: 12px 0 0 6px; }
  .line { display: flex; flex-direction: column; align-items: stretch; gap: 2px; text-align: left; padding: 8px 8px 8px 4px; border-radius: 10px; min-width: 0; }
  .line:hover { background: transparent; }
  .top { display: flex; gap: 10px; align-items: baseline; min-width: 0; }
  .title { flex: 1; min-width: 0; font-weight: 550; font-size: 13.5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .date { font-size: 12px; white-space: nowrap; font-variant-numeric: tabular-nums; }
  .meta, .snippet { font-size: 12px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .chip.saved { grid-column: 2; justify-self: start; margin: -4px 0 8px 4px; font-size: 11.5px; padding: 1px 10px 1px 8px; display: inline-flex; align-items: center; gap: 6px; }
  .warnings { padding: 12px 4px 0; line-height: 1.5; }
  .more { display: flex; justify-content: center; padding: 14px 0; }
  .empty { padding: 32px 12px; }
  .error-box { margin: 16px 0; padding: 10px 14px; border: 1px solid var(--text); border-radius: var(--radius); font-size: 12.5px; }

  .preview { overflow: auto; min-width: 0; display: flex; flex-direction: column; }
  .hint { max-width: 440px; margin: 48px auto; padding: 0 24px; font-size: 13px; line-height: 1.55; text-align: center; }
  .hint p { margin: 10px 0 0; }
  .hint code { font-family: var(--mono); font-size: 11.5px; }
  .preview-head { position: sticky; top: 0; display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 10px 20px; border-bottom: 1px solid var(--border); background: var(--panel); flex-wrap: wrap; z-index: 1; }
  .preview-actions { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; }
  .preview-actions .small, .preview-actions a { font-size: 12px; padding: 4px 12px; text-decoration: none; }
  .doc { padding: 4px 24px 24px; font-family: var(--serif); font-size: 15px; line-height: 1.6; }

  @media (max-width: 1100px) {
    .split { grid-template-columns: 1fr; }
    .results { border-right: none; }
    .preview { border-top: 1px solid var(--border); min-height: 360px; }
    .preview.empty-preview { display: none; }
  }

  @media (max-width: 760px) {
    header { padding: 10px 12px; }
    header h2 { display: none; }
    .cards { padding: 12px; grid-template-columns: 1fr; }
    .bars { padding: 10px 12px; }
    .toolbar, .selection { padding-left: 12px; padding-right: 12px; }
    .toolbar input { max-width: none; }
    .selection input { flex: 1; width: auto; min-width: 140px; }
    .results { padding: 4px 8px 20px 12px; }
    .doc { padding: 4px 14px 20px; }
  }
</style>
