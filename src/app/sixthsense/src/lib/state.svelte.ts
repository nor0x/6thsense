import { api, ApiError, auth, importFiles, type ConnectorStatus, type Guid, type Me, type NoteSummary, type Status } from './api'

export type Theme = 'system' | 'light' | 'dark'
const THEME_KEY = 'sixthsense.theme'
const WELCOME_KEY = 'sixthsense.welcomeSeen'

/**
 * 'activity' (what agents did) and 'dev' (raw database contents) are reached from the sidebar footer, 'skills' (the user's
 * Agent Skills), 'mcp' (their MCP servers) and 'connectors' (connected services) from their own sidebar sections; none of
 * them are in the main views list.
 */
export type ViewName = 'folders' | 'topics' | 'graph' | 'canvas' | 'skills' | 'mcp' | 'connectors' | 'activity' | 'dev'
export const VIEWS: { id: ViewName; label: string; hint: string }[] = [
  { id: 'folders', label: 'Explorer', hint: 'Explorer tree that adapts to your topics' },
  { id: 'topics', label: 'Topics', hint: 'Nested topic clusters' },
  { id: 'graph', label: 'Graph', hint: 'Notes, entities and how they connect' },
  { id: 'canvas', label: 'Canvas', hint: 'Arrange notes spatially' },
]

class AppState {
  me = $state<Me | null>(null)
  needsLogin = $state(false)
  status = $state<Status | null>(null)
  notes = $state<NoteSummary[]>([])
  /** Services the user can connect (Microsoft 365, …), with their connection if any. */
  connectors = $state<ConnectorStatus[]>([])
  view = $state<ViewName>('folders')
  selectedNoteId = $state<Guid | null>(null)
  paletteOpen = $state(false)
  /** The sidebar drawer on narrow screens; picking a view or note closes it. */
  navOpen = $state(false)
  /** Bumped whenever knowledge changes; views re-fetch when it changes. */
  revision = $state(0)
  toast = $state<string | null>(null)
  /** True while dropped files are being uploaded and converted. */
  importing = $state(false)
  /** The welcome / about tour; shown once on first use, reopened from the sidebar or Account. */
  welcomeOpen = $state(false)
  /** Notes referenced by the latest answer; every view highlights them. */
  highlightedNoteIds = $state<Set<string>>(new Set())
  theme = $state<Theme>(readTheme())
  private systemDark = $state(typeof matchMedia !== 'undefined' && matchMedia('(prefers-color-scheme: dark)').matches)
  /** The theme actually shown; canvas-drawn views (graph, canvas) re-render when it changes. */
  resolvedTheme = $derived<'light' | 'dark'>(this.theme === 'system' ? (this.systemDark ? 'dark' : 'light') : this.theme)

  private pollTimer: ReturnType<typeof setTimeout> | null = null
  private lastIngestCompleted: string | null = null

  async init() {
    matchMedia('(prefers-color-scheme: dark)').addEventListener('change', e => (this.systemDark = e.matches))
    this.readConnectorReturn()
    this.readHash()
    window.addEventListener('hashchange', () => this.readHash())
    await this.load()
  }

  /** Loads the signed-in user and their knowledge; a 401 shows the sign-in screen. */
  async load() {
    try {
      this.me = await api.me()
      this.needsLogin = false
      // The website's sign-in buttons open /login; once signed in, the app lives at /.
      if (location.pathname === '/login') history.replaceState(null, '', '/' + location.search + location.hash)
      if (!welcomeSeen() && this.view !== 'connectors') this.welcomeOpen = true
      await Promise.all([this.refresh(), this.loadConnectors()])
    } catch (e) {
      if (e instanceof ApiError && e.status === 401) this.needsLogin = true
      else this.notify(`Cannot reach the SixthSense API: ${(e as Error).message}`)
    }
  }

  async signOut() {
    try { await auth.logout() } catch { /* the session is gone either way */ }
    if (this.pollTimer) clearTimeout(this.pollTimer)
    this.me = null
    this.status = null
    this.notes = []
    this.selectedNoteId = null
    this.needsLogin = true
  }

  async refresh() {
    const [notes, status] = await Promise.all([api.notes(), api.status()])
    this.notes = notes
    this.status = status
    this.lastIngestCompleted = status.ingest.lastCompletedUtc
    this.revision++
    this.schedulePoll()
  }

  /** Poll while background ingest / reorganization is running, then refresh views once it settles. */
  schedulePoll(delay = 1500) {
    if (this.pollTimer) clearTimeout(this.pollTimer)
    this.pollTimer = setTimeout(async () => {
      try {
        const status = await api.status()
        const busy = status.ingest.pending > 0 || status.ingest.reorganizing
        const changed = status.ingest.lastCompletedUtc !== this.lastIngestCompleted
        this.status = status
        this.lastIngestCompleted = status.ingest.lastCompletedUtc
        if (changed && !busy) {
          this.notes = await api.notes()
          this.revision++
        }
        this.schedulePoll(busy ? 1500 : 10000)
      } catch {
        this.schedulePoll(15000)
      }
    }, delay)
  }

  async loadConnectors() {
    try { this.connectors = await api.connectors() } catch { /* older server: no connectors */ }
  }

  /**
   * Back from a sign-in page: a connected service (/?connected=<id> or ?connector_error=<message>, #/connectors) or an MCP
   * server (/?mcp_signed_in=<id> or ?mcp_error=<message>, #/mcp).
   */
  private readConnectorReturn() {
    const params = new URLSearchParams(location.search)
    const [connected, error, signedIn, mcpError] = ['connected', 'connector_error', 'mcp_signed_in', 'mcp_error'].map(k => params.get(k))
    if (connected === null && error === null && signedIn === null && mcpError === null) return
    for (const k of ['connected', 'connector_error', 'mcp_signed_in', 'mcp_error']) params.delete(k)
    const search = params.toString()
    history.replaceState(null, '', location.pathname + (search ? `?${search}` : '') + location.hash)
    if (error) this.notify(`Couldn't connect: ${error}`)
    else if (connected !== null) this.notify('Connected. Search it below, or ask your agents to.')
    else if (mcpError) this.notify(`Couldn't sign in: ${mcpError}`)
    else this.notify('Signed in. Its tools are now available to your agents.')
  }

  setView(view: ViewName) {
    this.view = view
    this.navOpen = false
    this.writeHash()
  }

  openNote(id: Guid | null) {
    this.selectedNoteId = id
    this.navOpen = false
    this.writeHash()
  }

  async createNote(title = 'Untitled', markdown = '', folderPath?: string | null) {
    const note = await api.createNote(title, markdown, folderPath)
    await this.refresh()
    this.openNote(note.id)
    return note
  }

  /**
   * Turns dropped files (or a dragged text snippet / link) into notes; the server converts documents to
   * markdown and ingests them in the background. DataTransfer is only readable synchronously, so read it first.
   */
  async importDropped(dt: DataTransfer, folderPath?: string | null) {
    const files = Array.from(dt.files)
    const uri = dt.getData('text/uri-list').split('\n').find(l => l && !l.startsWith('#'))?.trim()
    const text = dt.getData('text/plain').trim()
    if (!files.length && !uri && !text) return

    this.importing = true
    try {
      if (!files.length) {
        const title = (uri ?? text.split('\n').find(l => l.trim()) ?? 'Dropped text').replace(/^#+\s*/, '').trim().slice(0, 80)
        await this.createNote(title, uri ? `<${uri}>\n` : text + '\n', folderPath)
        this.notify('Added 1 note — indexing…')
        return
      }
      this.notify(`Importing ${files.length} file${files.length === 1 ? '' : 's'}…`)
      const results = await importFiles(files, folderPath)
      const added = results.filter(r => r.noteId)
      const failed = results.filter(r => r.error)
      await this.refresh()
      if (added.length === 1) this.openNote(added[0].noteId)
      const parts = []
      if (added.length) parts.push(`Added ${added.length} note${added.length === 1 ? '' : 's'} — indexing…`)
      if (failed.length) parts.push(`Skipped ${failed.map(f => `${f.fileName} (${f.error})`).join(', ')}`)
      this.notify(parts.join(' · '))
    } catch (e) {
      this.notify(`Import failed: ${(e as Error).message}`)
    } finally {
      this.importing = false
    }
  }

  setTheme(theme: Theme) {
    this.theme = theme
    applyTheme(theme)
    try { localStorage.setItem(THEME_KEY, theme) } catch { /* ignore */ }
  }

  cycleTheme() {
    this.setTheme(this.theme === 'system' ? 'light' : this.theme === 'light' ? 'dark' : 'system')
  }

  openWelcome() {
    this.navOpen = false
    this.welcomeOpen = true
  }

  closeWelcome() {
    this.welcomeOpen = false
    try { localStorage.setItem(WELCOME_KEY, '1') } catch { /* ignore */ }
  }

  notify(message: string) {
    this.toast = message
    setTimeout(() => { if (this.toast === message) this.toast = null }, 4000)
  }

  private readHash() {
    const [, view, note] = location.hash.split('/')
    if (view === 'dev' || view === 'activity' || view === 'skills' || view === 'mcp' || view === 'connectors' || VIEWS.some(v => v.id === view)) this.view = view as ViewName
    this.selectedNoteId = note || null
  }

  private writeHash() {
    const hash = `#/${this.view}${this.selectedNoteId ? '/' + this.selectedNoteId : ''}`
    if (location.hash !== hash) history.replaceState(null, '', hash)
  }
}

export const app = new AppState()

// Drags that start inside the page (moving notes, dragging editor text) never count as imports.
let internalDrag = false
if (typeof window !== 'undefined') {
  window.addEventListener('dragstart', () => (internalDrag = true), true)
  window.addEventListener('dragend', () => (internalDrag = false), true)
}

/** 'files' / 'text' for a drag coming from outside the app (desktop, another tab), otherwise null. */
export function externalDragKind(e: DragEvent): 'files' | 'text' | null {
  const types = e.dataTransfer?.types ?? []
  if (internalDrag) return null
  if (types.includes('Files')) return 'files'
  if (types.includes('text/uri-list') || types.includes('text/plain')) return 'text'
  return null
}

function readTheme(): Theme {
  try {
    const t = localStorage.getItem(THEME_KEY)
    return t === 'light' || t === 'dark' ? t : 'system'
  } catch { return 'system' }
}

function welcomeSeen() {
  try { return !!localStorage.getItem(WELCOME_KEY) } catch { return true }
}

function applyTheme(theme: Theme) {
  if (theme === 'system') delete document.documentElement.dataset.theme
  else document.documentElement.dataset.theme = theme
}

/**
 * Topics are the only colour in the UI: a curated set of hues at one saturation / lightness
 * that reads on both white and black. Picked deterministically by id, so a topic has the same
 * colour in every view.
 */
const TOPIC_HUES = [4, 24, 42, 88, 148, 172, 196, 216, 238, 266, 292, 328]
const TOPIC_S = 58
const TOPIC_L = 56

/** The topic's hue (0–360), for renderers that build their own shades of it (the glass orbs in Topics). */
export function topicHue(id: string) {
  let h = 0
  for (let i = 0; i < id.length; i++) h = (h * 31 + id.charCodeAt(i)) >>> 0
  return TOPIC_HUES[h % TOPIC_HUES.length]
}

export function topicColor(id: string | null | undefined): string {
  if (!id) return 'var(--muted)'
  return `hsl(${topicHue(id)} ${TOPIC_S}% ${TOPIC_L}%)`
}

/** Same colour as topicColor(), as hex, for canvas renderers that can't use CSS colours. */
export function topicColorHex(id: string): string {
  const s = TOPIC_S / 100, l = TOPIC_L / 100, h = topicHue(id)
  const f = (n: number) => {
    const k = (n + h / 30) % 12
    const c = l - s * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1))
    return Math.round(255 * c).toString(16).padStart(2, '0')
  }
  return `#${f(0)}${f(8)}${f(4)}`
}
