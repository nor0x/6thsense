<script lang="ts">
  import { api, type SearchResult } from '../api'
  import { app } from '../state.svelte'

  let query = $state('')
  let result = $state<SearchResult | null>(null)
  let loading = $state(false)
  let selected = $state(0)
  let showContext = $state(false)
  let timer: ReturnType<typeof setTimeout> | null = null
  let input: HTMLInputElement | undefined = $state()

  // Instant title matches, then hybrid (semantic + keyword + graph) results.
  const titleMatches = $derived(
    query.trim()
      ? app.notes.filter(n => n.title.toLowerCase().includes(query.trim().toLowerCase())).slice(0, 5)
      : app.notes.slice(0, 6))

  const items = $derived.by(() => {
    const seen = new Set<string>()
    const list: { id: string; title: string; detail: string; kind: string }[] = []
    for (const n of titleMatches) { seen.add(n.id); list.push({ id: n.id, title: n.title, detail: n.snippet, kind: 'note' }) }
    for (const c of result?.chunks ?? []) {
      if (seen.has(c.noteId)) continue
      seen.add(c.noteId)
      list.push({ id: c.noteId, title: c.noteTitle, detail: c.text.slice(0, 160), kind: 'match' })
    }
    for (const r of result?.relatedNotes ?? []) {
      if (seen.has(r.id)) continue
      seen.add(r.id)
      list.push({ id: r.id, title: r.title, detail: r.reason, kind: 'related' })
    }
    return list
  })

  $effect(() => { if (app.paletteOpen) { query = ''; result = null; selected = 0; showContext = false; setTimeout(() => input?.focus()) } })

  function onInput() {
    selected = 0
    if (timer) clearTimeout(timer)
    const q = query.trim()
    if (!q) { result = null; return }
    timer = setTimeout(async () => {
      loading = true
      try { result = await api.search(q) } finally { loading = false }
    }, 220)
  }

  function choose(id: string) {
    app.paletteOpen = false
    app.openNote(id)
  }

  async function createFromQuery() {
    app.paletteOpen = false
    await app.createNote(query.trim() || 'Untitled')
  }

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Escape') app.paletteOpen = false
    else if (e.key === 'ArrowDown') { selected = Math.min(selected + 1, items.length - 1); e.preventDefault() }
    else if (e.key === 'ArrowUp') { selected = Math.max(selected - 1, 0); e.preventDefault() }
    else if (e.key === 'Enter') {
      if (e.ctrlKey || e.metaKey || items.length === 0) createFromQuery()
      else if (items[selected]) choose(items[selected].id)
    }
  }
</script>

{#if app.paletteOpen}
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
  <div class="backdrop" onclick={() => (app.paletteOpen = false)}>
    <div class="palette" onclick={e => e.stopPropagation()} role="dialog" aria-label="Search" tabindex="-1">
      <input bind:this={input} bind:value={query} oninput={onInput} onkeydown={onKey} placeholder="Search or ask your knowledge…" />
      <div class="results">
        {#each items as item, i (item.id)}
          <button class="item" class:sel={i === selected} onmouseenter={() => (selected = i)} onclick={() => choose(item.id)}>
            <div class="row"><strong>{item.title}</strong><span class="kind">{item.kind}</span></div>
            <div class="detail muted">{item.detail}</div>
          </button>
        {/each}
        {#if loading}<div class="muted hint">Searching…</div>{/if}
        {#if result?.entities.length}
          <div class="entities">
            {#each result.entities.slice(0, 6) as e (e.id)}<span class="chip" title={e.description}>{e.name}</span>{/each}
          </div>
        {/if}
      </div>
      <div class="bar muted">
        <span><kbd>↵</kbd> open · <kbd>Ctrl ↵</kbd> create “{query.trim() || 'Untitled'}”</span>
        {#if result}<button class="ghost" onclick={() => (showContext = !showContext)}>{showContext ? 'Hide' : 'Show'} AI context</button>{/if}
      </div>
      {#if showContext && result}
        <pre class="context">{result.markdown}</pre>
      {/if}
    </div>
  </div>
{/if}

<style>
  .backdrop { position: fixed; inset: 0; background: rgb(0 0 0 / .35); backdrop-filter: blur(2px); display: flex; justify-content: center; align-items: flex-start; padding-top: 12vh; z-index: 50; }
  .palette { width: min(680px, calc(100vw - 32px)); background: var(--panel); border: 1px solid var(--border); border-radius: 18px; box-shadow: var(--shadow); overflow: hidden; display: flex; flex-direction: column; max-height: 76vh; }
  input { border: none; border-bottom: 1px solid var(--border); border-radius: 0; font-size: 17px; padding: 16px 18px; background: transparent; }
  .results { overflow: auto; padding: 6px; }
  .item { display: block; width: 100%; text-align: left; border: none; background: transparent; box-shadow: none; padding: 8px 12px 8px 22px; border-radius: var(--radius); position: relative; }
  .item:hover { box-shadow: none; }
  .item.sel::before { content: ''; position: absolute; left: 9px; top: 16px; width: 5px; height: 5px; border-radius: 50%; background: var(--text); }
  .item.sel strong { text-decoration: underline; text-decoration-thickness: 1.5px; text-underline-offset: 4px; }
  .row { display: flex; justify-content: space-between; gap: 8px; }
  .kind { font-size: 11px; color: var(--muted); text-transform: uppercase; letter-spacing: .05em; }
  .detail { font-size: 12px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .hint { padding: 8px 12px; font-size: 12px; }
  .entities { display: flex; flex-wrap: wrap; gap: 4px; padding: 6px 12px; }
  .chip { font-size: 12px; padding: 1px 10px; border-radius: var(--pill); border: 1px solid var(--border); }
  .bar { display: flex; justify-content: space-between; align-items: center; font-size: 12px; padding: 6px 12px; border-top: 1px solid var(--border); }
  @media (max-width: 760px) {
    .backdrop { padding: max(8px, env(safe-area-inset-top)) 8px 8px; }
    .palette { width: 100%; max-height: calc(100dvh - 16px); }
  }
  .context { margin: 0; max-height: 30vh; overflow: auto; padding: 12px 16px; font-family: var(--mono); font-size: 12px; background: var(--panel-2); border-top: 1px solid var(--border); white-space: pre-wrap; }
</style>
