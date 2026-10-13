<script lang="ts">
  import { api, download, type Note, type NoteContext } from '../api'
  import { app, topicColor } from '../state.svelte'
  import { createRenderer } from '../markdown'
  import { askState } from '../ask.svelte'
  import Editor from './Editor.svelte'

  type Mode = 'edit' | 'preview' | 'split'
  const MODE_KEY = 'sixthsense.editorMode'

  let note = $state<Note | null>(null)
  let context = $state<NoteContext | null>(null)
  let markdown = $state('')
  const fileName = $derived(note?.source.startsWith('import:') ? note.source.slice('import:'.length) : null)
  let title = $state('')
  let folder = $state('')
  let saving = $state(false)
  let mode = $state<Mode>(readMode())
  // Side-by-side panes don't fit on a phone: split falls back to edit there (the saved choice is kept for wider screens).
  const narrowQuery = typeof matchMedia !== 'undefined' ? matchMedia('(max-width: 760px)') : null
  let narrow = $state(narrowQuery?.matches ?? false)
  narrowQuery?.addEventListener('change', e => (narrow = e.matches))
  const shownMode = $derived<Mode>(narrow && mode === 'split' ? 'edit' : mode)
  let saveTimer: ReturnType<typeof setTimeout> | null = null
  let loadedId: string | null = null

  const render = createRenderer(() => app.notes)
  const html = $derived(render(markdown))

  function readMode(): Mode {
    try { return (localStorage.getItem(MODE_KEY) as Mode) || 'edit' } catch { return 'edit' }
  }
  function setMode(m: Mode) {
    mode = m
    try { localStorage.setItem(MODE_KEY, m) } catch { /* ignore */ }
  }

  // Load whenever the selection changes; reload context when knowledge changes.
  $effect(() => {
    const id = app.selectedNoteId
    if (!id) { note = null; context = null; loadedId = null; return }
    if (id !== loadedId) {
      flush()
      loadedId = id
      api.note(id).then(n => {
        if (app.selectedNoteId !== id) return
        note = n
        markdown = n.markdown
        title = n.title
        folder = n.folderPath ?? ''
      }).catch(() => { app.notify('Note not found'); app.openNote(null) })
    }
  })

  $effect(() => {
    const id = app.selectedNoteId
    void app.revision
    if (id) api.noteContext(id).then(c => { if (app.selectedNoteId === id) context = c }).catch(() => {})
  })

  function onEdit(value: string) {
    markdown = value
    if (saveTimer) clearTimeout(saveTimer)
    saveTimer = setTimeout(save, 700)
  }

  async function save() {
    if (saveTimer) { clearTimeout(saveTimer); saveTimer = null }
    if (!note || markdown === note.markdown) return
    saving = true
    try { note = await api.updateNote(note.id, { markdown }) }
    finally { saving = false }
    app.schedulePoll(1000)
  }

  function flush() { if (saveTimer) save() }

  async function saveTitle() {
    if (!note || title.trim() === note.title) return
    note = await api.updateNote(note.id, { title: title.trim() })
    await app.refresh()
  }

  async function saveFolder() {
    if (!note || folder.trim() === (note.folderPath ?? '')) return
    note = await api.updateNote(note.id, folder.trim() ? { folderPath: folder.trim() } : { clearFolderPath: true })
    await app.refresh()
  }

  async function remove() {
    if (!note || !confirm(`Delete “${note.title}”? This cannot be undone.`)) return
    await api.deleteNote(note.id)
    app.openNote(null)
    await app.refresh()
  }

  async function onPreviewClick(e: MouseEvent) {
    const link = (e.target as HTMLElement).closest('a.wikilink') as HTMLAnchorElement | null
    if (!link) return
    e.preventDefault()
    await save()
    if (link.dataset.note) app.openNote(link.dataset.note)
    else await app.createNote(link.dataset.title ?? 'Untitled')
  }

  const topicPath = $derived(context?.topicPath ?? [])
</script>

{#if note}
  <aside class="panel">
    <header>
      <input class="title" bind:value={title} onblur={saveTitle} onkeydown={e => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} aria-label="Title" />
      <div class="actions">
        <div class="seg" role="group" aria-label="Editor mode">
          {#each (narrow ? ['edit', 'preview'] : ['edit', 'split', 'preview']) as Mode[] as m}
            <button class:active={shownMode === m} onclick={() => setMode(m)}>{m[0].toUpperCase() + m.slice(1)}</button>
          {/each}
        </div>
        <button class="ask-this" title="Ask questions about this {fileName ? 'file' : 'note'} (Ctrl J)" onclick={() => note && askState.askAbout({ id: note.id, title: note.title, fileName })}>{narrow ? 'Ask' : 'Ask about this'}</button>
        {#if fileName}
          <button class="icon" title="Download original file" aria-label="Download original file"
            onclick={() => note && download(`/notes/${note.id}/file`, fileName ?? 'file').catch(e => app.notify(String(e)))}>⤓</button>
        {/if}
        <button class="icon" title="Delete note" aria-label="Delete note" onclick={remove}>⌫</button>
        <button class="icon" title="Close" aria-label="Close" onclick={() => { flush(); app.openNote(null) }}>✕</button>
      </div>
    </header>

    <div class="meta">
      {#if topicPath.length}
        <span class="topic" style:--c={topicColor(topicPath[topicPath.length - 1].id)}>
          <span class="topic-dot"></span>{topicPath.map(t => t.title).join(' › ')}
        </span>
      {/if}
      <label class="folder">
        <span class="muted">Folder</span>
        <input bind:value={folder} placeholder="auto (by topic)" onblur={saveFolder} onkeydown={e => e.key === 'Enter' && (e.currentTarget as HTMLInputElement).blur()} />
      </label>
      <span class="muted state">{saving ? 'Saving…' : fileName ? `Imported from ${fileName}` : note.source === 'agent' ? 'Written by an agent' : 'Saved'}</span>
    </div>

    {#if note.ingestError}
      <div class="error">● Indexing failed: {note.ingestError}</div>
    {/if}

    <div class="body" class:split={shownMode === 'split'}>
      {#if shownMode !== 'preview'}
        <div class="pane editor-pane"><Editor value={markdown} onchange={onEdit} /></div>
      {/if}
      {#if shownMode !== 'edit'}
        <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
        <div class="pane prose preview" onclick={onPreviewClick}>{@html html}</div>
      {/if}
    </div>

    {#if context && (context.outgoing.length || context.incoming.length || context.entities.length)}
      <footer>
        {#if context.incoming.length}
          <div class="row"><span class="muted">Backlinks</span>
            {#each context.incoming as l (l.id)}<button class="chip" onclick={() => app.openNote(l.id)}>{l.title}</button>{/each}
          </div>
        {/if}
        {#if context.outgoing.length}
          <div class="row"><span class="muted">Links</span>
            {#each context.outgoing as l (l.id)}<button class="chip" onclick={() => app.openNote(l.id)}>{l.title}</button>{/each}
          </div>
        {/if}
        {#if context.entities.length}
          <div class="row"><span class="muted">Entities</span>
            {#each context.entities as e (e.id)}<span class="chip entity" title={e.description}>{e.name}<small>{e.type}</small></span>{/each}
          </div>
        {/if}
      </footer>
    {/if}
  </aside>
{/if}

<style>
  .panel { display: flex; flex-direction: column; height: 100%; background: var(--panel); border-left: 1px solid var(--border); min-width: 0; }
  header { display: flex; align-items: center; gap: 8px; padding: 12px 16px 4px; }
  .title { flex: 1; font-size: 20px; font-weight: 650; border: none; background: transparent; padding: 4px 0; min-width: 0; }
  .actions { display: flex; align-items: center; gap: 6px; }
  .icon { width: 30px; height: 30px; padding: 0; display: grid; place-items: center; font-size: 13px; }
  .ask-this { height: 30px; padding: 0 10px; font-size: 12px; white-space: nowrap; }
  .meta { display: flex; align-items: center; gap: 12px; padding: 0 16px 8px; flex-wrap: wrap; font-size: 12px; }
  .topic { display: inline-flex; align-items: center; gap: 6px; padding: 2px 10px 2px 8px; border-radius: var(--pill); border: 1px solid var(--border); }
  .folder { display: flex; align-items: center; gap: 6px; }
  .folder input { padding: 2px 10px; font-size: 12px; width: 180px; border-radius: var(--pill); }
  .state { margin-left: auto; }
  .error { margin: 0 16px 8px; padding: 6px 12px; border-radius: var(--radius); border: 1px dashed var(--text); font-size: 12px; }
  .body { flex: 1; display: grid; grid-template-columns: 1fr; min-height: 0; border-top: 1px solid var(--border); }
  .body.split { grid-template-columns: 1fr 1fr; }
  .pane { min-height: 0; overflow: auto; padding: 0 20px; }
  .body.split .editor-pane { border-right: 1px solid var(--border); }
  .preview { padding: 16px 24px; }
  footer { border-top: 1px solid var(--border); padding: 8px 16px 12px; display: flex; flex-direction: column; gap: 6px; max-height: 30%; overflow: auto; }
  .row { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; font-size: 12px; }
  .row > .muted { width: 70px; flex-shrink: 0; }
  .chip { padding: 2px 10px; border-radius: var(--pill); font-size: 12px; background: var(--panel); border: 1px solid var(--border); }
  span.chip { box-shadow: none; }
  .chip.entity small { margin-left: 4px; color: var(--muted); }

  @media (max-width: 760px) {
    header { flex-wrap: wrap; padding: max(10px, env(safe-area-inset-top)) 12px 4px; row-gap: 4px; }
    .title { flex-basis: 100%; font-size: 18px; }
    .actions { flex: 1; }
    .actions .seg { margin-right: auto; }
    .icon, .ask-this { height: 36px; }
    .icon { width: 36px; }
    .meta { padding: 0 12px 8px; gap: 8px 12px; }
    .folder { flex: 1; min-width: 0; }
    .folder input { flex: 1; width: auto; min-width: 0; }
    .state { margin-left: 0; }
    .error { margin: 0 12px 8px; }
    .pane { padding: 0 8px; }
    .preview { padding: 12px 16px; }
    footer { padding: 8px 12px max(12px, env(safe-area-inset-bottom)); }
  }
</style>
