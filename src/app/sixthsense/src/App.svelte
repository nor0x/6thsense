<script lang="ts">
  import { onMount } from 'svelte'
  import { app, externalDragKind, VIEWS } from './lib/state.svelte'
  import Sidebar from './lib/components/Sidebar.svelte'
  import NotePanel from './lib/components/NotePanel.svelte'
  import CommandPalette from './lib/components/CommandPalette.svelte'
  import AskDrawer from './lib/components/AskDrawer.svelte'
  import Login from './lib/components/Login.svelte'
  import DesktopLink from './lib/components/DesktopLink.svelte'
  import WelcomeDialog from './lib/components/WelcomeDialog.svelte'
  import FolderView from './lib/views/FolderView.svelte'
  import TopicView from './lib/views/TopicView.svelte'
  import GraphView from './lib/views/GraphView.svelte'
  import CanvasView from './lib/views/CanvasView.svelte'
  import DevView from './lib/views/DevView.svelte'
  import ActivityView from './lib/views/ActivityView.svelte'
  import ConnectorsView from './lib/views/ConnectorsView.svelte'
  import SkillsView from './lib/views/SkillsView.svelte'
  import McpServersView from './lib/views/McpServersView.svelte'

  const WIDTH_KEY = 'sixthsense.panelWidth'
  let panelWidth = $state(readWidth())
  let resizing = false

  function readWidth() {
    try { return Number(localStorage.getItem(WIDTH_KEY)) || 560 } catch { return 560 }
  }

  onMount(() => { app.init() })

  const viewLabel = $derived(VIEWS.find(v => v.id === app.view)?.label ?? ({ dev: 'Developer', activity: 'Activity', skills: 'Skills', mcp: 'MCP servers', connectors: 'Connectors' } as Record<string, string>)[app.view])

  function onKey(e: KeyboardEvent) {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); app.paletteOpen = !app.paletteOpen }
    else if (e.altKey && e.key.toLowerCase() === 'n') { e.preventDefault(); app.createNote() }
  }

  // ---- drop anything from outside the app to add it to the knowledge base
  let dropping = $state(false)
  let dropTimer: ReturnType<typeof setTimeout> | undefined

  const onFolder = (e: DragEvent) => !!(e.target as Element | null)?.closest?.('[data-drop-folder]')
  const editable = (e: DragEvent) => !!(e.target as Element | null)?.closest?.('input, textarea, [contenteditable="true"]')

  // Capture phase, so file drops never reach the editor (which would swallow them); folder rows handle their own.
  // The Skills view takes dropped files itself (they become skills, not notes).
  function onFileDragOver(e: DragEvent) {
    if (app.needsLogin || app.view === 'skills' || externalDragKind(e) !== 'files') return
    dropping = true
    clearTimeout(dropTimer)
    dropTimer = setTimeout(() => (dropping = false), 150) // dragover repeats while hovering; dragleave is unreliable
    if (onFolder(e)) return
    e.preventDefault()
    e.stopPropagation()
    if (e.dataTransfer) e.dataTransfer.dropEffect = 'copy'
  }
  function onFileDrop(e: DragEvent) {
    if (app.needsLogin || app.view === 'skills' || externalDragKind(e) !== 'files') return
    dropping = false
    if (onFolder(e) || !e.dataTransfer) return
    e.preventDefault()
    e.stopPropagation()
    app.importDropped(e.dataTransfer)
  }

  // Bubble phase: dragged text / links become a note unless something (the editor, an input) took them.
  function onTextDragOver(e: DragEvent) {
    if (!app.needsLogin && app.view !== 'skills' && externalDragKind(e) === 'text' && !editable(e)) e.preventDefault()
  }
  function onTextDrop(e: DragEvent) {
    if (app.needsLogin || app.view === 'skills' || externalDragKind(e) !== 'text' || e.defaultPrevented || editable(e) || !e.dataTransfer) return
    e.preventDefault()
    app.importDropped(e.dataTransfer)
  }

  onMount(() => {
    window.addEventListener('dragover', onFileDragOver, true)
    window.addEventListener('drop', onFileDrop, true)
    return () => {
      window.removeEventListener('dragover', onFileDragOver, true)
      window.removeEventListener('drop', onFileDrop, true)
    }
  })

  function startResize(e: PointerEvent) {
    resizing = true
    ;(e.target as HTMLElement).setPointerCapture(e.pointerId)
  }
  function onResize(e: PointerEvent) {
    if (!resizing) return
    panelWidth = Math.min(Math.max(360, window.innerWidth - e.clientX), window.innerWidth - 480)
  }
  function endResize() {
    resizing = false
    try { localStorage.setItem(WIDTH_KEY, String(panelWidth)) } catch { /* ignore */ }
  }
</script>

<svelte:window onkeydown={onKey} ondragover={onTextDragOver} ondrop={onTextDrop} />

{#if app.needsLogin}
  <Login />
{:else}
  <div class="shell">
    <Sidebar />
    <header class="topbar">
      <button class="ghost tb" aria-label="Open menu" aria-expanded={app.navOpen} onclick={() => (app.navOpen = true)}>☰</button>
      <strong>{viewLabel}</strong>
      <button class="ghost tb" aria-label="Search knowledge" onclick={() => (app.paletteOpen = true)}>⌕</button>
      <button class="tb primary" aria-label="New note" onclick={() => app.createNote()}>+</button>
    </header>
    <main>
      <div class="view">
        {#if app.view === 'folders'}<FolderView />
        {:else if app.view === 'topics'}<TopicView />
        {:else if app.view === 'graph'}<GraphView />
        {:else if app.view === 'dev'}<DevView />
        {:else if app.view === 'activity'}<ActivityView />
        {:else if app.view === 'connectors'}<ConnectorsView />
        {:else if app.view === 'skills'}<SkillsView />
        {:else if app.view === 'mcp'}<McpServersView />
        {:else}<CanvasView />{/if}
      </div>
      <AskDrawer />
    </main>
    {#if app.selectedNoteId}
      <div class="resizer" role="separator" aria-orientation="vertical" onpointerdown={startResize} onpointermove={onResize} onpointerup={endResize}></div>
      <div class="note" style:width="{panelWidth}px"><NotePanel /></div>
    {/if}
  </div>
  <CommandPalette />
  {#if app.welcomeOpen}<WelcomeDialog />{/if}
{/if}

{#if dropping}
  <div class="drop" aria-hidden="true">
    <div class="drop-card">
      <strong>Drop to add to your knowledge</strong>
      <span class="muted">Markdown, text, code, PDF, Word, Excel, PowerPoint, HTML, EPUB…</span>
      <span class="muted">Drop on a folder to file it there.</span>
    </div>
  </div>
{/if}

<DesktopLink />

{#if app.toast}
  <div class="toast" role="status">{app.toast}</div>
{/if}

<style>
  .shell { display: flex; height: 100%; }
  main { flex: 1; min-width: 0; background: var(--bg); display: flex; flex-direction: column; }
  .view { flex: 1; min-height: 0; }
  .note { flex-shrink: 0; min-width: 0; }
  .resizer { width: 5px; margin-right: -5px; cursor: col-resize; z-index: 2; }
  .resizer:hover { background: var(--border); }
  .drop { position: fixed; inset: 12px; z-index: 90; pointer-events: none; border: 2px dashed var(--muted); border-radius: var(--radius); background: color-mix(in srgb, var(--bg) 55%, transparent); display: grid; place-items: center; }
  .drop-card { display: flex; flex-direction: column; align-items: center; gap: 6px; text-align: center; background: var(--panel); border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow); padding: 20px 28px; max-width: min(420px, calc(100vw - 56px)); font-size: 13px; }
  .drop-card strong { font-size: 15px; }
  .toast { position: fixed; bottom: 20px; left: 50%; transform: translateX(-50%); background: var(--text); color: var(--bg); padding: 8px 18px; border-radius: var(--pill); box-shadow: var(--shadow); z-index: 100; font-size: 13px; max-width: calc(100vw - 32px); }
  .topbar { display: none; }

  @media (max-width: 900px) {
    .note { position: fixed; inset: 0; width: auto !important; z-index: 20; }
    .resizer { display: none; }
  }

  @media (max-width: 760px) {
    .shell { flex-direction: column; }
    .topbar { display: flex; align-items: center; gap: 4px; padding: 8px 10px; padding-top: max(8px, env(safe-area-inset-top)); border-bottom: 1px solid var(--border); background: var(--panel); flex-shrink: 0; }
    .topbar strong { flex: 1; min-width: 0; padding-left: 4px; font-size: 15px; letter-spacing: -.01em; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .tb { width: 38px; height: 38px; padding: 0; display: grid; place-items: center; font-size: 18px; flex-shrink: 0; }
    main { min-height: 0; }
    .toast { bottom: 84px; }
  }
</style>
