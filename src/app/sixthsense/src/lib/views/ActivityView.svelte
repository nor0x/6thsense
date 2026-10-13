<script lang="ts">
  import { onDestroy } from 'svelte'
  import { api, type ActivityEntry, type ActivityKind, type ActivitySummary } from '../api'
  import { app } from '../state.svelte'

  type Filter = 'all' | ActivityKind
  const FILTERS: { id: Filter; label: string; hint: string }[] = [
    { id: 'all', label: 'All', hint: 'Every agent call, with the AI calls it caused nested inside' },
    { id: 'mcp', label: 'MCP', hint: 'Tool calls from MCP clients (Claude Code, Claude Desktop, Cursor…)' },
    { id: 'api', label: 'API', hint: 'REST calls made with an API key' },
    { id: 'ai', label: 'AI provider', hint: 'What SixthSense sent to your configured chat and embedding models' },
  ]
  const KIND_LABEL: Record<ActivityKind, string> = { mcp: 'MCP', api: 'API', ai: 'AI' }
  const PAGE = 50
  const POLL_MS = 10_000

  let filter = $state<Filter>('all')
  let client = $state('')
  let search = $state('')
  let query = $state('')
  let items = $state<ActivityEntry[]>([])
  let next = $state<number | null>(null)
  let summary = $state<ActivitySummary | null>(null)
  let loading = $state(false)
  let error = $state<string | null>(null)
  let expanded = $state<string | null>(null)
  let children = $state<Record<string, ActivityEntry[]>>({})

  const filters = $derived({ kind: filter === 'all' ? null : filter, client: client || null, q: query || null, limit: PAGE })
  const local = $derived(app.me?.mode === 'local')

  // Reload from the top whenever the filters (or the knowledge) change.
  $effect(() => {
    void app.revision
    const f = filters
    load(f)
  })

  async function load(f: typeof filters) {
    loading = true
    try {
      const [page, s] = await Promise.all([api.activity(f), api.activitySummary(7)])
      items = page.items
      next = page.next
      summary = s
      error = null
    } catch (e) {
      error = (e as Error).message
    } finally {
      loading = false
    }
  }

  async function more() {
    if (next === null) return
    loading = true
    try {
      const page = await api.activity({ ...filters, before: next })
      items = [...items, ...page.items]
      next = page.next
    } catch (e) {
      app.notify(`Couldn't load more: ${(e as Error).message}`)
    } finally {
      loading = false
    }
  }

  // New calls show up while the view is open; already loaded pages stay.
  const poll = setInterval(async () => {
    if (document.hidden || loading) return
    try {
      const [page, s] = await Promise.all([api.activity(filters), api.activitySummary(7)])
      const top = items[0]?.seq ?? 0
      const fresh = page.items.filter(i => i.seq > top)
      if (fresh.length) items = [...fresh, ...items]
      summary = s
    } catch { /* try again next tick */ }
  }, POLL_MS)
  onDestroy(() => clearInterval(poll))

  let searchTimer: ReturnType<typeof setTimeout> | undefined
  function onSearch() {
    clearTimeout(searchTimer)
    searchTimer = setTimeout(() => (query = search.trim()), 250)
  }

  async function toggle(e: ActivityEntry) {
    expanded = expanded === e.id ? null : e.id
    if (expanded && e.childCount > 0 && !children[e.id]) {
      try { children = { ...children, [e.id]: await api.activityChildren(e.id) } }
      catch (err) { app.notify(`Couldn't load AI calls: ${(err as Error).message}`) }
    }
  }

  async function clearLog() {
    if (!confirm('Delete the whole activity log? This cannot be undone.')) return
    try {
      await api.clearActivity()
      expanded = null
      children = {}
      await load(filters)
      app.notify('Activity log cleared')
    } catch (e) {
      app.notify(`Couldn't clear the log: ${(e as Error).message}`)
    }
  }

  // ---- formatting
  const who = (e: ActivityEntry) =>
    e.kind === 'ai' ? (e.model ?? '') : (e.keyLabel ?? e.client ?? (e.transport === 'stdio' ? 'stdio client' : 'unknown client'))

  function title(e: ActivityEntry) {
    if (e.kind !== 'ai') return e.name
    const [what, purpose] = e.name.split(':')
    return `${what === 'embed' ? 'Embeddings' : 'Chat'} · ${purpose ?? 'other'}`
  }

  function parseArgs(e: ActivityEntry): Record<string, unknown> | null {
    if (!e.argsJson) return null
    try { return JSON.parse(e.argsJson) } catch { return null }
  }

  /** The argument that says what was asked for, e.g. the search query or the note read. */
  function gist(e: ActivityEntry) {
    const a = parseArgs(e)
    if (!a) return ''
    for (const key of ['query', 'q', 'question', 'note', 'title', 'name', 'fileName', 'path', 'prompt', 'first'])
      if (typeof a[key] === 'string' && a[key]) return `${a[key]}`.replace(/\s+/g, ' ')
    return Object.entries(a).filter(([, v]) => v !== null && typeof v !== 'object').map(([k, v]) => `${k}=${v}`).join(' ')
  }

  const pretty = (json: string | null) => {
    if (!json) return ''
    try { return JSON.stringify(JSON.parse(json), null, 2) } catch { return json }
  }

  const noteTitle = (id: string) => app.notes.find(n => n.id === id)?.title
  const n = (v: number) => v.toLocaleString()
  const time = (iso: string) => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })
  const duration = (ms: number) => (ms < 1000 ? `${ms} ms` : `${(ms / 1000).toFixed(1)} s`)

  function day(iso: string) {
    const d = new Date(iso)
    const today = new Date()
    const yesterday = new Date(Date.now() - 86_400_000)
    if (d.toDateString() === today.toDateString()) return 'Today'
    if (d.toDateString() === yesterday.toDateString()) return 'Yesterday'
    return d.toLocaleDateString([], { weekday: 'long', day: 'numeric', month: 'long', year: d.getFullYear() === today.getFullYear() ? undefined : 'numeric' })
  }

  const groups = $derived.by(() => {
    const out: { day: string; items: ActivityEntry[] }[] = []
    for (const e of items) {
      const d = day(e.timestampUtc)
      if (out.at(-1)?.day !== d) out.push({ day: d, items: [] })
      out.at(-1)!.items.push(e)
    }
    return out
  })
</script>

{#snippet details(e: ActivityEntry)}
  <div class="details">
    <dl>
      <dt>When</dt><dd>{new Date(e.timestampUtc).toLocaleString()}</dd>
      {#if e.kind !== 'ai'}
        <dt>Client</dt><dd>{e.client ?? '—'}{e.transport ? ` · ${e.transport}` : ''}</dd>
        {#if e.keyLabel}<dt>API key</dt><dd>{e.keyLabel}</dd>{/if}
        {#if e.resultChars !== null}<dt>Returned</dt><dd>{n(e.resultChars)} {e.kind === 'api' ? 'bytes' : 'characters'}</dd>{/if}
      {:else}
        <dt>Model</dt><dd>{e.model ?? '—'}</dd>
        {#if e.resultChars !== null}<dt>Sent</dt><dd>{n(e.resultChars)} characters</dd>{/if}
        {#if e.inputTokens !== null || e.outputTokens !== null}<dt>Tokens</dt><dd>{n(e.inputTokens ?? 0)} in · {n(e.outputTokens ?? 0)} out</dd>{/if}
      {/if}
      <dt>Duration</dt><dd>{duration(e.durationMs)}</dd>
    </dl>
    {#if e.error}<div class="block"><h4>Error</h4><pre class="err">{e.error}</pre></div>{/if}
    {#if e.argsJson}<div class="block"><h4>{e.kind === 'ai' ? 'Request' : 'Arguments'}</h4><pre>{pretty(e.argsJson)}</pre></div>{/if}
    {#if e.resultPreview && e.status === 'ok'}<div class="block"><h4>Result (start)</h4><pre>{e.resultPreview}</pre></div>{/if}
  </div>
{/snippet}

{#snippet row(e: ActivityEntry, nested = false)}
  <li class="entry" class:nested class:open={expanded === e.id}>
    <button class="ghost line" onclick={() => (nested ? (expanded = expanded === e.id ? null : e.id) : toggle(e))} aria-expanded={expanded === e.id}>
      <span class="time muted">{time(e.timestampUtc)}</span>
      <span class="kind">{KIND_LABEL[e.kind]}</span>
      <span class="name">{title(e)}</span>
      <span class="gist muted">{gist(e)}</span>
      <span class="who">{who(e)}</span>
      <span class="dur muted">{duration(e.durationMs)}</span>
      <span class="status" class:error={e.status === 'error'} title={e.status === 'error' ? (e.error ?? 'Failed') : 'OK'}>{e.status === 'error' ? '✕' : ''}</span>
    </button>
    {#if (e.noteIds.length || e.childCount) && !nested}
      <div class="chips">
        {#each e.noteIds.slice(0, 8) as id (id)}
          {@const t = noteTitle(id)}
          <button class="chip" disabled={!t} title={t ? 'Open note' : 'This note no longer exists'} onclick={() => app.openNote(id)}>{t ?? 'deleted note'}</button>
        {/each}
        {#if e.noteIds.length > 8}<span class="muted small">+{e.noteIds.length - 8} more</span>{/if}
        {#if e.childCount}<span class="muted small">{e.childCount} AI call{e.childCount === 1 ? '' : 's'}</span>{/if}
      </div>
    {/if}
    {#if expanded === e.id}
      {@render details(e)}
      {#if children[e.id]?.length}
        <div class="block children">
          <h4>AI provider calls made for this</h4>
          <ul>{#each children[e.id] as c (c.id)}{@render row(c, true)}{/each}</ul>
        </div>
      {/if}
    {/if}
  </li>
{/snippet}

<section class="activity">
  <header>
    <h2>Activity</h2>
    <div class="seg">
      {#each FILTERS as f (f.id)}
        <button class:active={filter === f.id} title={f.hint} onclick={() => (filter = f.id)}>{f.label}</button>
      {/each}
    </div>
    {#if summary?.clients.length}
      <select bind:value={client} aria-label="Filter by client">
        <option value="">All clients</option>
        {#each summary.clients as c (c.name)}<option value={c.name}>{c.name}</option>{/each}
      </select>
    {/if}
    <input type="search" placeholder="Search calls…" bind:value={search} oninput={onSearch} />
    <button class="ghost small clear" onclick={clearLog} disabled={!items.length}>Clear log</button>
  </header>

  {#if summary}
    <div class="summary">
      <span class="muted">Last 7 days</span>
      <span><b>{n(summary.agentCalls)}</b> agent call{summary.agentCalls === 1 ? '' : 's'}</span>
      <span><b>{summary.clients.length}</b> client{summary.clients.length === 1 ? '' : 's'}</span>
      <span><b>{n(summary.notesAccessed)}</b> note{summary.notesAccessed === 1 ? '' : 's'} touched</span>
      <span><b>{n(summary.aiCalls)}</b> AI provider call{summary.aiCalls === 1 ? '' : 's'}{#if summary.aiInputTokens || summary.aiOutputTokens}<span class="muted"> · {n(summary.aiInputTokens)} / {n(summary.aiOutputTokens)} tokens</span>{/if}</span>
      {#if summary.errors}<span><b>{summary.errors}</b> failed</span>{/if}
      {#if summary.tools.length}<span class="muted tools">Top: {summary.tools.slice(0, 3).map(t => `${t.name} ×${t.count}`).join(', ')}</span>{/if}
    </div>
  {/if}

  <div class="body">
    {#if error}
      <div class="error-box">{error}</div>
    {:else if !items.length && !loading}
      <div class="empty">
        <strong>{query || client || filter !== 'all' ? 'Nothing matches these filters.' : 'No activity yet.'}</strong>
        {#if !query && !client && filter === 'all'}
          <p class="muted">When an agent reads or writes your knowledge, every call shows up here: which tool it used, with what arguments, which notes it touched, and what was sent to your AI provider.</p>
          <p class="muted">
            {#if local}Connect an agent to <code>{location.origin}/mcp</code>, or run <code>sixthsense mcp {app.me?.file ?? 'knowledge.db'}</code> as a stdio server.
            {:else}Create an API key under <b>Account</b> and connect an MCP client to <code>{location.origin}/mcp</code>.{/if}
          </p>
        {/if}
      </div>
    {:else}
      {#each groups as g (g.day)}
        <h3 class="day">{g.day}</h3>
        <ul>{#each g.items as e (e.id)}{@render row(e)}{/each}</ul>
      {/each}
      {#if next !== null}
        <div class="more"><button onclick={more} disabled={loading}>{loading ? 'Loading…' : 'Load older'}</button></div>
      {/if}
    {/if}
  </div>
</section>

<style>
  .activity { height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { display: flex; align-items: center; gap: 12px; padding: 12px 20px; border-bottom: 1px solid var(--border); flex-wrap: wrap; }
  h2 { margin: 0; font-size: 16px; letter-spacing: -.01em; }
  header select { width: auto; max-width: 200px; padding: 4px 8px; font-size: 12px; }
  header input { width: 200px; padding: 4px 10px; font-size: 12px; }
  .clear { margin-left: auto; padding: 3px 10px; color: var(--muted); }
  .clear:hover { color: var(--text); }
  .small { font-size: 12px; }
  .summary { display: flex; gap: 6px 16px; flex-wrap: wrap; align-items: baseline; padding: 10px 20px; border-bottom: 1px solid var(--border); font-size: 12px; }
  .summary b { font-weight: 600; }
  .summary .tools { margin-left: auto; }
  .body { flex: 1; min-height: 0; overflow: auto; padding: 4px 20px 24px; }
  .day { font-size: 10.5px; text-transform: uppercase; letter-spacing: .08em; color: var(--muted); margin: 18px 0 6px; font-weight: 500; }
  ul { list-style: none; margin: 0; padding: 0; }
  .entry { border-top: 1px solid var(--border); }
  .entry.open { background: var(--panel-2); border-radius: 10px; border-top-color: transparent; }
  .entry.open + .entry { border-top-color: transparent; }
  .line { width: 100%; display: grid; grid-template-columns: 70px 34px minmax(110px, auto) minmax(0, 1fr) minmax(0, 200px) 56px 14px; gap: 12px; align-items: center; text-align: left; padding: 7px 8px; font-size: 13px; border-radius: 10px; }
  .time, .dur { font-variant-numeric: tabular-nums; font-size: 12px; }
  .dur { text-align: right; }
  .kind { font-size: 10px; font-weight: 600; letter-spacing: .04em; border: 1px solid var(--border); border-radius: var(--pill); text-align: center; padding: 1px 0; color: var(--muted); }
  .name { font-family: var(--mono); font-size: 12.5px; white-space: nowrap; }
  .gist, .who { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .who { font-size: 12px; text-align: right; }
  .status { font-size: 12px; text-align: center; }
  .chips { display: flex; flex-wrap: wrap; gap: 4px 6px; align-items: center; padding: 0 8px 8px calc(70px + 34px + 32px); }
  .chip { font-size: 11.5px; padding: 1px 9px; border-radius: var(--pill); max-width: 240px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .chip:disabled { color: var(--muted); text-decoration: line-through; }
  .details { padding: 4px 16px 12px calc(70px + 34px + 32px); display: flex; flex-direction: column; gap: 10px; }
  dl { display: grid; grid-template-columns: max-content 1fr; gap: 3px 16px; margin: 0; font-size: 12px; }
  dt { color: var(--muted); }
  dd { margin: 0; overflow-wrap: anywhere; }
  .block h4 { margin: 0 0 4px; font-size: 11px; font-weight: 500; color: var(--muted); text-transform: uppercase; letter-spacing: .06em; }
  pre { margin: 0; padding: 10px 12px; background: var(--bg); border: 1px solid var(--border); border-radius: 8px; font-family: var(--mono); font-size: 12px; white-space: pre-wrap; overflow-wrap: anywhere; max-height: 280px; overflow: auto; }
  pre.err { border-color: var(--text); }
  .children { padding: 0 16px 12px calc(70px + 34px + 32px); }
  .nested .line { grid-template-columns: 70px 34px minmax(110px, auto) minmax(0, 1fr) minmax(0, 160px) 56px 14px; }
  .nested .details { padding-left: 8px; }
  .empty { max-width: 560px; margin: 48px auto; text-align: center; font-size: 13px; }
  .empty p { margin: 10px 0 0; line-height: 1.5; }
  .empty code { font-family: var(--mono); font-size: 12px; }
  .error-box { margin: 16px 0; padding: 10px 14px; border: 1px solid var(--text); border-radius: var(--radius); font-family: var(--mono); font-size: 12px; white-space: pre-wrap; }
  .more { display: flex; justify-content: center; padding: 16px 0; }

  @media (max-width: 760px) {
    header, .summary { padding-left: 12px; padding-right: 12px; }
    header h2 { display: none; }
    .body { padding: 4px 12px 24px; }
    header input { flex: 1; width: auto; min-width: 120px; }
    .summary .tools { margin-left: 0; }
    .line { grid-template-columns: 62px 30px minmax(0, 1fr) 50px 14px; gap: 8px; }
    .line .gist, .line .who { display: none; }
    .chips, .details, .children { padding-left: 8px; }
  }
</style>
