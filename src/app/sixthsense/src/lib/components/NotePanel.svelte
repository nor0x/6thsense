<script lang="ts">
  import { untrack } from 'svelte'
  import { api, download, webUrl, type Note, type NoteContext, type NoteFile } from '../api'
  import { app, topicColor } from '../state.svelte'
  import { createRenderer } from '../markdown'
  import { askState } from '../ask.svelte'
  import Editor from './Editor.svelte'

  type Mode = 'edit' | 'preview' | 'split' | 'original'
  type Viewer = 'image' | 'pdf' | 'html' | 'audio' | 'video'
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
  // Imported files can also be shown as they are (image, PDF, HTML page, audio, video), next to their extracted text.
  const file = $derived(note?.file ?? null)
  const viewer = $derived(viewerFor(file))
  const modes = $derived<Mode[]>([...(narrow ? ['edit', 'preview'] : ['edit', 'split', 'preview']) as Mode[], ...(viewer ? ['original'] as Mode[] : [])])
  const shownMode = $derived<Mode>(narrow && mode === 'split' ? 'edit' : mode === 'original' && !viewer ? 'edit' : mode)
  const describable = $derived(!!file && !/^(audio|video)\//.test(file.contentType) &&
    !['application/zip', 'application/octet-stream', 'image/svg+xml', 'application/json'].includes(baseType(file.contentType)))
  const extraction = $derived(
    !file ? null
    : file.extractionPending ? (app.me?.visionModel ? 'describing its images…' : 'images not described (no vision model)')
    : file.extractedBy?.startsWith('vision:') ? `images described by ${file.extractedBy.slice('vision:'.length)}`
    : file.extractedBy === 'agent' ? 'described by an agent'
    : null)

  function baseType(contentType: string) { return contentType.split(';')[0].trim().toLowerCase() }

  function viewerFor(f: NoteFile | null): Viewer | null {
    if (!f) return null
    const t = baseType(f.contentType)
    if (t.startsWith('image/') && t !== 'image/tiff') return 'image'
    if (t === 'application/pdf') return 'pdf'
    if (t === 'text/html') return 'html'
    if (t.startsWith('audio/')) return 'audio'
    if (t.startsWith('video/')) return 'video'
    return null
  }

  function modeLabel(m: Mode) { return m === 'edit' && file ? 'Text' : m[0].toUpperCase() + m.slice(1) }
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

  // A file whose images are being described gets new text once ingest is done: show it unless the user is editing.
  $effect(() => {
    void app.revision
    const current = untrack(() => note)
    if (!current?.file?.extractionPending) return
    api.note(current.id).then(n => {
      if (app.selectedNoteId !== n.id || !note) return
      const untouched = markdown === note.markdown && title === note.title
      note = n
      if (untouched) { markdown = n.markdown; title = n.title }
    }).catch(() => {})
  })

  let refreshing = $state(false)
  async function refreshOrigin() {
    if (!note?.origin) return
    if (markdown !== note.markdown && !confirm(`Replace this note's text with the current version from ${note.origin.sourceName}? Your edits will be lost.`)) return
    if (saveTimer) { clearTimeout(saveTimer); saveTimer = null }
    refreshing = true
    try {
      const n = await api.refreshFromSource(note.id)
      note = n
      markdown = n.markdown
      title = n.title
      app.notify(`Updated from ${n.origin?.sourceName ?? 'its source'}`)
      app.schedulePoll(1000)
    } catch (e) {
      app.notify(`Couldn't refresh: ${(e as Error).message}`)
    } finally {
      refreshing = false
    }
  }

  async function describe() {
    if (!note) return
    const again = !!note.file?.extractedBy?.startsWith('vision:')
    if (!confirm(`${again ? 'Describe the file again' : 'Describe the images in this file'} with the vision model? It replaces the text of this note, including your edits.`)) return
    await save()
    try {
      note = await api.describeFile(note.id)
      app.schedulePoll(1000)
    } catch (e) { app.notify(String(e)) }
  }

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
          {#each modes as m}
            <button class:active={shownMode === m} onclick={() => setMode(m)}
              title={m === 'original' ? 'Show the file itself' : m === 'edit' && file ? 'Edit the text taken from the file' : undefined}>{modeLabel(m)}</button>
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
      {#if note.origin && !saving}
        {@const o = note.origin}
        <span class="muted state origin" title="Saved from {o.sourceName}{o.account ? ` (${o.account})` : ''} on {new Date(o.savedUtc).toLocaleString()}">
          From {#if webUrl(o.url)}<a href={webUrl(o.url)} target="_blank" rel="noopener noreferrer">{o.sourceName} ↗</a>{:else}{o.sourceName}{/if}{o.author ? ` · ${o.author}` : ''}{o.dateUtc ? ` · ${new Date(o.dateUtc).toLocaleDateString()}` : ''}
        </span>
        <button class="ghost describe" onclick={refreshOrigin} disabled={refreshing} title="Fetch the current version from {o.sourceName}; replaces this note's text">{refreshing ? 'Refreshing…' : 'Refresh'}</button>
      {:else}
        <span class="muted state">{saving ? 'Saving…' : fileName ? `Imported from ${fileName}${extraction ? ` · ${extraction}` : ''}` : note.source === 'agent' ? 'Written by an agent' : 'Saved'}</span>
      {/if}
      {#if describable && !file?.extractionPending}
        <button class="ghost describe" onclick={describe} title="Have the vision model describe the photos, scanned pages and figures in this file">
          {file?.extractedBy?.startsWith('vision:') ? 'Describe again' : 'Describe images'}
        </button>
      {/if}
    </div>

    {#if note.ingestError}
      <div class="error">● Indexing failed: {note.ingestError}</div>
    {/if}

    <div class="body" class:split={shownMode === 'split'}>
      {#if shownMode === 'original' && note.file}
        {@const src = api.fileUrl(note)}
        <div class="pane original" class:framed={viewer === 'pdf' || viewer === 'html'}>
          {#if viewer === 'image'}
            <img {src} alt={note.title} />
          {:else if viewer === 'pdf'}
            <iframe {src} title={note.file.name}></iframe>
          {:else if viewer === 'html'}
            <!-- Its scripts run, but in an opaque origin: no access to the app, its cookies or its API. -->
            <iframe {src} title={note.file.name} sandbox="allow-scripts"></iframe>
          {:else if viewer === 'audio'}
            <audio {src} controls></audio>
          {:else if viewer === 'video'}
            <video {src} controls><track kind="captions" /></video>
          {/if}
        </div>
      {:else if shownMode !== 'preview'}
        <div class="pane editor-pane"><Editor value={markdown} onchange={onEdit} /></div>
      {/if}
      {#if shownMode === 'preview' || shownMode === 'split'}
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
  .origin a { color: inherit; text-underline-offset: 3px; text-decoration-thickness: 1px; }
  .origin a:hover { color: var(--text); }
  .error { margin: 0 16px 8px; padding: 6px 12px; border-radius: var(--radius); border: 1px dashed var(--text); font-size: 12px; }
  .body { flex: 1; display: grid; grid-template-columns: 1fr; min-height: 0; border-top: 1px solid var(--border); }
  .body.split { grid-template-columns: 1fr 1fr; }
  .pane { min-height: 0; overflow: auto; padding: 0 20px; }
  .body.split .editor-pane { border-right: 1px solid var(--border); }
  /* Reading, not editing: the preview is set in a serif (code keeps the mono font). */
  .preview { padding: 16px 24px; font-family: var(--serif); font-size: 15.5px; line-height: 1.6; }
  .original { padding: 16px; display: grid; place-items: center; background: var(--panel-2); }
  .original.framed { padding: 0; place-items: stretch; }
  .original img { max-width: 100%; max-height: 100%; object-fit: contain; border-radius: var(--radius); }
  .original iframe { width: 100%; height: 100%; border: 0; background: #fff; }
  .original video { max-width: 100%; max-height: 100%; }
  .original audio { width: min(100%, 480px); }
  .describe { height: 24px; padding: 0 10px; font-size: 12px; border-radius: var(--pill); }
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
