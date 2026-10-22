// Typed client for the SixthSense REST API (/api/v1).

export type Guid = string

export interface CanvasPosition { x: number; y: number; w?: number | null; h?: number | null }

export interface Note {
  id: Guid
  title: string
  markdown: string
  folderPath: string | null
  tags: string[]
  canvas: CanvasPosition | null
  source: string
  createdUtc: string
  updatedUtc: string
  topicId: Guid | null
  ingestError: string | null
  /** The original file a note was imported from, if it is kept (not for markdown / text files). */
  file?: NoteFile | null
  /** The item in a connected service this note was saved from (an email, an event, a OneDrive file…). */
  origin?: NoteOrigin | null
}

export interface NoteOrigin {
  connector: string; source: string; sourceName: string; ref: string
  account: string | null; url: string | null; author: string | null; dateUtc: string | null; savedUtc: string
}

/** extractedBy: 'text', 'vision:<model>' or 'agent'. */
export interface NoteFile { name: string; contentType: string; size: number; extractionPending: boolean; extractedBy: string | null }

export interface NoteSummary { id: Guid; title: string; snippet: string; folderPath: string | null; topicId: Guid | null; updatedUtc: string; fileName?: string | null }

export interface NotePatch {
  title?: string
  markdown?: string
  folderPath?: string
  clearFolderPath?: boolean
  tags?: string[]
  canvas?: CanvasPosition
}

export interface Me { mode: 'local' | 'hosted'; user: string; email: string | null; file: string | null; chatModel: string | null; embeddingModel: string | null; visionModel: string | null }

export interface Status {
  notes: number; chunks: number; entities: number; topics: number; edges: number; ingestErrors: number
  ingest: { pending: number; reorganizing: boolean; lastCompletedUtc: string | null; lastError: string | null }
}

export interface TreeNode {
  id: string; name: string; kind: 'folder' | 'note'; path: string
  noteId: Guid | null; topicId: Guid | null; derived: boolean; children: TreeNode[]
}

export interface TopicTreeNode {
  id: Guid | null; name: string; summary: string; locked: boolean; noteCount: number
  children: TopicTreeNode[]; notes: { id: Guid; title: string }[]
}

export interface GraphNode { id: Guid; label: string; type: 'note' | 'entity' | 'topic'; subType: string | null; topicId: Guid | null; degree: number }
export interface GraphEdge { id: Guid; source: Guid; target: Guid; type: string; label: string | null }
export interface GraphView { nodes: GraphNode[]; edges: GraphEdge[] }

export interface CanvasCard { id: Guid; title: string; snippet: string; topicId: Guid | null; position: CanvasPosition | null }
export interface CanvasView { cards: CanvasCard[]; links: GraphEdge[]; topics: { id: Guid; title: string }[] }

export interface Topic { id: Guid; name: string; summary: string; level: number; locked: boolean; parentId: Guid | null }

export interface ChunkHit { noteId: Guid; noteTitle: string; headingPath: string; text: string; score: number }
export interface SearchResult {
  query: string
  chunks: ChunkHit[]
  entities: { id: Guid; name: string; type: string; description: string; relations: string[] }[]
  relatedNotes: { id: Guid; title: string; reason: string }[]
  topics: { id: Guid; name: string; summary: string; notes: { id: Guid; title: string }[] }[]
  markdown: string
}

export interface EntityDetail {
  entity: { id: Guid; name: string; type: string; description: string }
  aliases: string[]
  relations: GraphEdge[]
  notes: NoteSummary[]
}

export interface NoteContext {
  outgoing: { id: Guid; title: string }[]
  incoming: { id: Guid; title: string }[]
  entities: { id: Guid; name: string; type: string; description: string }[]
  topicPath: { id: Guid; title: string }[]
}

export interface TableInfo { name: string; rowCount: number; columns: { name: string; type: string }[] }
export interface RawRows { columns: string[]; rows: unknown[][]; total: number; truncated: boolean; elapsedMs: number }
export interface RawNode { id: string; name: string | null; labels: string[]; data: unknown; createdUtc: string | null; lastUpdateUtc: string | null; vectorCount: number }
export interface RawEdge { id: string; from: string; to: string; name: string | null; cost: number; labels: string[]; data: unknown }
export interface RawGraph { nodes: RawNode[]; edges: RawEdge[] }

export type ActivityKind = 'mcp' | 'api' | 'ai'
/** One logged call by an agent (MCP tool, API key) or by SixthSense to the AI provider. */
export interface ActivityEntry {
  seq: number; id: string; parentId: string | null; timestampUtc: string; kind: ActivityKind; name: string
  client: string | null; transport: string | null; keyId: string | null; keyLabel: string | null
  durationMs: number; status: 'ok' | 'error'; error: string | null
  /** Redacted / truncated arguments as JSON text. */
  argsJson: string | null
  /** Agent calls: size of the result; AI calls: characters sent to the provider. */
  resultChars: number | null; resultPreview: string | null
  noteIds: Guid[]; model: string | null; inputTokens: number | null; outputTokens: number | null; childCount: number
}
export interface ActivityPage { items: ActivityEntry[]; next: number | null }
export interface ActivityCount { name: string; count: number; lastUtc: string }
export interface ActivitySummary {
  sinceUtc: string; agentCalls: number; aiCalls: number; errors: number; aiInputTokens: number; aiOutputTokens: number
  notesAccessed: number; clients: ActivityCount[]; tools: ActivityCount[]
}
export interface ActivityFilter { kind?: ActivityKind | null; client?: string | null; q?: string | null; before?: number | null; limit?: number }

/** An Agent Skill (agentskills.io): a folder with a SKILL.md and optional scripts, references and assets. */
export interface SkillSummary {
  name: string; description: string; license: string | null; compatibility: string | null; allowedTools: string | null
  metadata: Record<string, string>; fileCount: number; size: number; createdUtc: string; updatedUtc: string
  /** Changes whenever any file changes. */
  version: string
}
export interface SkillFile { path: string; size: number; isText: boolean; sha256: string; modifiedUtc: string }
export interface SkillDetail { skill: SkillSummary; skillMd: string; files: SkillFile[] }
export interface SkillFileInput { path: string; content?: string; contentBase64?: string }
/** name / description / instructions replace those parts of SKILL.md (a new name renames the skill); skillMd replaces all of it. */
export interface SkillWrite {
  name?: string; description?: string; instructions?: string; skillMd?: string
  files?: SkillFileInput[]; deleteFiles?: string[]
}
export interface SkillImportResult { folder: string; name: string | null; error: string | null; replaced: boolean }

// ---- connected services (Microsoft 365, …)
export interface ConnectorSource { id: string; name: string; hint: string }
export interface Connection { connector: string; account: string; displayName: string | null; createdUtc: string; updatedUtc: string; lastError: string | null }
export interface ConnectorStatus { id: string; name: string; description: string; configured: boolean; sources: ConnectorSource[]; connection: Connection | null }
/** One thing in a connected service; ref is how it is read and saved. noteId: the note it was saved as. */
export interface ExternalItem {
  ref: string; connector: string; source: string; title: string; snippet: string | null; author: string | null
  dateUtc: string | null; url: string | null; details: string | null; fileName: string | null; size: number | null; noteId: Guid | null
}
export interface ExternalPage { items: ExternalItem[]; next: string | null; warnings: string[] | null }
export interface ExternalItemContent { item: ExternalItem; markdown: string }
export interface SaveResult { ref: string; noteId: Guid | null; title: string | null; error: string | null; updated: boolean }
export interface ConnectorQuery { q?: string; source?: string | null; since?: string | null; until?: string | null; top?: number; cursor?: string | null }

// ---- the user's own MCP servers, behind SixthSense's MCP endpoint
export type McpTransport = 'Http' | 'Stdio'
export type McpAuth = 'None' | 'Headers' | 'OAuth' | 'Microsoft'
export type McpExposure = 'Tools' | 'OnDemand'
export interface McpToolView { name: string; exposedAs: string; title: string | null; description: string | null; enabled: boolean; readOnly: boolean | null; destructive: boolean | null }
/** status: ready, off, error, signin (needs an OAuth sign-in) or new (not listed yet). Header and env values are never sent back. */
export interface McpServerView {
  id: string; name: string; transport: McpTransport; url: string | null; command: string | null; args: string[]; workingDirectory: string | null
  auth: McpAuth; tokenEnvVar: string | null; oAuthClientId: string | null; oAuthScopes: string | null; hasOAuthClientSecret: boolean; signedIn: boolean
  enabled: boolean; exposure: McpExposure; headerNames: string[]; envNames: string[]
  tools: McpToolView[]; toolsUtc: string | null; status: 'ready' | 'off' | 'error' | 'signin' | 'new'; lastError: string | null; createdUtc: string; updatedUtc: string
}
export interface McpServersResponse { localCommands: boolean; servers: McpServerView[] }
/** On change, an empty header / env value keeps the stored one; names left out are removed. */
export interface McpServerInput {
  name: string; id?: string | null; transport: McpTransport; url?: string | null; command?: string | null; args?: string[]; workingDirectory?: string | null
  auth: McpAuth; headers?: Record<string, string>; env?: Record<string, string>; tokenEnvVar?: string | null
  oAuthClientId?: string | null; oAuthClientSecret?: string | null; oAuthScopes?: string | null
  enabled: boolean; exposure: McpExposure
}

export class ApiError extends Error {
  constructor(public status: number, message: string) { super(message) }
}

/**
 * The browser is authenticated by the session cookie (hosted) or not at all (local). The server requires this header on
 * state-changing cookie requests: cross-site forms can't set it, so it guards against CSRF.
 */
const BASE_HEADERS: Record<string, string> = { 'X-Requested-With': 'sixthsense' }

async function request<T>(method: string, path: string, body?: unknown, base = '/api/v1'): Promise<T> {
  const headers: Record<string, string> = { ...BASE_HEADERS }
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  const res = await fetch(`${base}${path}`, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) })
  if (!res.ok) throw new ApiError(res.status, problemDetail(await res.text()) || res.statusText)
  if (res.status === 204 || res.status === 202) return undefined as T
  const type = res.headers.get('content-type') ?? ''
  return (type.includes('json') ? res.json() : res.text()) as Promise<T>
}

/** The URL if it is a web link (http/https), so links from other services can't run script when clicked. */
export function webUrl(url: string | null | undefined): string | null {
  return url && /^https?:\/\//i.test(url) ? url : null
}

/** The message of an RFC 7807 problem response (its "detail"), or the body as is. */
function problemDetail(body: string) {
  try {
    const json = JSON.parse(body)
    if (json && typeof json.detail === 'string') return json.detail
  } catch { /* not JSON */ }
  return body
}

export const api = {
  me: () => request<Me>('GET', '/me'),
  status: () => request<Status>('GET', '/status'),

  notes: () => request<NoteSummary[]>('GET', '/notes'),
  note: (id: Guid) => request<Note>('GET', `/notes/${id}`),
  noteContext: (id: Guid) => request<NoteContext>('GET', `/notes/${id}/context`),
  createNote: (title: string, markdown = '', folderPath?: string | null) =>
    request<Note>('POST', '/notes', { title, markdown, folderPath: folderPath || null }),
  updateNote: (id: Guid, patch: NotePatch) => request<Note>('PATCH', `/notes/${id}`, patch),
  deleteNote: (id: Guid) => request<void>('DELETE', `/notes/${id}`),
  /** Have the vision model describe the file's images (again); replaces the note's text. */
  describeFile: (id: Guid) => request<Note>('POST', `/notes/${id}/describe`),
  /** URL of the original file for display in the page (served inline; HTML only runs sandboxed). */
  fileUrl: (n: Note) => `/api/v1/notes/${n.id}/file?inline=true&v=${encodeURIComponent(n.updatedUtc)}`,

  search: (q: string, mode: 'Local' | 'Global' = 'Local', topK = 8) =>
    request<SearchResult>('GET', `/search?q=${encodeURIComponent(q)}&mode=${mode}&topK=${topK}`),

  tree: () => request<TreeNode>('GET', '/views/tree'),
  topicTree: () => request<TopicTreeNode>('GET', '/views/topics'),
  graph: (opts: { notes: boolean; entities: boolean; topics: boolean }) =>
    request<GraphView>('GET', `/views/graph?notes=${opts.notes}&entities=${opts.entities}&topics=${opts.topics}`),
  canvas: () => request<CanvasView>('GET', '/views/canvas'),
  saveCanvas: (positions: Record<Guid, CanvasPosition>) => request<void>('PUT', '/views/canvas', { positions }),

  topics: () => request<Topic[]>('GET', '/topics'),
  updateTopic: (id: Guid, patch: { name?: string; parentId?: Guid; clearParent?: boolean; locked?: boolean }) =>
    request<Topic>('PATCH', `/topics/${id}`, patch),
  reorganize: () => request<void>('POST', '/topics/reorganize'),
  reindex: (force = false) => request<void>('POST', `/reindex?force=${force}`),
  entity: (id: Guid) => request<EntityDetail>('GET', `/entities/${id}`),

  devTables: () => request<TableInfo[]>('GET', '/dev/tables'),
  devTable: (name: string, offset = 0, limit = 100) =>
    request<RawRows>('GET', `/dev/tables/${encodeURIComponent(name)}?offset=${offset}&limit=${limit}`),
  devGraph: () => request<RawGraph>('GET', '/dev/graph'),
  devQuery: (sql: string) => request<RawRows>('POST', '/dev/query', { sql }),

  activity: (f: ActivityFilter = {}) => {
    const p = new URLSearchParams()
    for (const [k, v] of Object.entries(f)) if (v !== null && v !== undefined && v !== '') p.set(k, String(v))
    return request<ActivityPage>('GET', `/activity?${p}`)
  },
  activityChildren: (id: string) => request<ActivityEntry[]>('GET', `/activity/${encodeURIComponent(id)}/children`),
  activitySummary: (days = 7) => request<ActivitySummary>('GET', `/activity/summary?days=${days}`),
  clearActivity: () => request<void>('DELETE', '/activity'),

  skills: () => request<SkillSummary[]>('GET', '/skills'),
  skill: (name: string) => request<SkillDetail>('GET', `/skills/${encodeURIComponent(name)}`),
  createSkill: (w: SkillWrite) => request<SkillDetail>('POST', '/skills', w),
  updateSkill: (name: string, w: SkillWrite) => request<SkillDetail>('PUT', `/skills/${encodeURIComponent(name)}`, w),
  deleteSkill: (name: string) => request<void>('DELETE', `/skills/${encodeURIComponent(name)}`),
  /** URL of one file of a skill; inline serves text and images for display. */
  skillFileUrl: (name: string, path: string, inline = true) =>
    `/api/v1/skills/${encodeURIComponent(name)}/files/${path.split('/').map(encodeURIComponent).join('/')}${inline ? '?inline=true' : ''}`,

  connectors: () => request<ConnectorStatus[]>('GET', '/connectors'),
  /** Starts signing in to a service; the browser then goes to the returned URL and comes back to /#/connectors. */
  connect: (id: string) => request<{ url: string }>('POST', `/connectors/${id}/connect`),
  disconnect: (id: string) => request<void>('DELETE', `/connectors/${id}`),
  searchConnector: (id: string, query: ConnectorQuery) => {
    const p = new URLSearchParams()
    for (const [k, v] of Object.entries(query)) if (v !== null && v !== undefined && v !== '') p.set(k, String(v))
    return request<ExternalPage>('GET', `/connectors/${id}/search?${p}`)
  },
  connectorItem: (ref: string) => request<ExternalItemContent>('GET', `/connectors/item?ref=${encodeURIComponent(ref)}`),
  saveConnectorItems: (refs: string[], folderPath?: string | null) =>
    request<SaveResult[]>('POST', '/connectors/save', { refs, folderPath: folderPath || null }),
  /** Replaces a saved note's text with the current version from its source. */
  refreshFromSource: (id: Guid) => request<Note>('POST', `/notes/${id}/refresh`),

  mcpServers: () => request<McpServersResponse>('GET', '/mcp-servers'),
  addMcpServer: (input: McpServerInput) => request<McpServerView>('POST', '/mcp-servers', input),
  updateMcpServer: (id: string, input: McpServerInput) => request<McpServerView>('PUT', `/mcp-servers/${id}`, input),
  setMcpTools: (id: string, disabled: string[]) => request<McpServerView>('PUT', `/mcp-servers/${id}/tools`, { disabled }),
  refreshMcpServer: (id: string) => request<McpServerView>('POST', `/mcp-servers/${id}/refresh`),
  deleteMcpServer: (id: string) => request<void>('DELETE', `/mcp-servers/${id}`),
  /** Starts the server's OAuth sign-in; null url: the stored sign-in still works. */
  signInMcpServer: (id: string) => request<{ url: string | null }>('POST', `/mcp-servers/${id}/sign-in`),

  // hosted mode: API keys for agents / MCP clients
  apiKeys: () => request<ApiKeyInfo[]>('GET', '/keys'),
  createApiKey: (label: string) => request<CreatedKey>('POST', '/keys', { label }),
  revokeApiKey: (id: string) => request<void>('DELETE', `/keys/${id}`),
  // hosted mode: hand a new API key to the desktop app listening on a loopback port
  linkDesktop: (port: number, state: string, machine: string | null) =>
    request<{ redirect: string }>('POST', '/keys/desktop', { port, state, machine }),
}

export interface ApiKeyInfo { id: string; label: string; hint: string; createdUtc: string; lastUsedUtc: string | null }
export interface CreatedKey { apiKey: string; info: ApiKeyInfo }

/** Hosted mode: passwordless sign-in. The emailed link opens the app with ?login=<token>. */
export const auth = {
  requestLink: (email: string) => request<void>('POST', '/link', { email }, '/api/auth'),
  verify: (token: string) => request<void>('POST', '/verify', { token }, '/api/auth'),
  logout: () => request<void>('POST', '/logout', undefined, '/api/auth'),
}

export type AskMode = 'Local' | 'Global'
export interface AnswerSource { n: number; kind: 'note' | 'topic'; id: Guid; noteId: Guid | null; title: string; headingPath: string | null; excerpt: string }
export interface AskEvent { type: 'sources' | 'delta' | 'done' | 'error'; sources?: AnswerSource[] | null; text?: string | null }
export interface AskBody { question: string; history: { role: 'user' | 'assistant'; content: string }[]; mode: AskMode; topK?: number; noteIds?: Guid[] }

/** POST /ask and parse the server-sent event stream (EventSource can't POST). */
export async function ask(body: AskBody, onEvent: (e: AskEvent) => void, signal?: AbortSignal) {
  const headers: Record<string, string> = { ...BASE_HEADERS, 'Content-Type': 'application/json', Accept: 'text/event-stream' }
  const res = await fetch('/api/v1/ask', { method: 'POST', headers, body: JSON.stringify(body), signal })
  if (!res.ok || !res.body) throw new ApiError(res.status, (await res.text()) || res.statusText)

  const reader = res.body.pipeThrough(new TextDecoderStream()).getReader()
  let buffer = ''
  for (;;) {
    const { value, done } = await reader.read()
    if (done) break
    buffer += value.replace(/\r\n/g, '\n')
    let split: number
    while ((split = buffer.indexOf('\n\n')) >= 0) {
      const block = buffer.slice(0, split)
      buffer = buffer.slice(split + 2)
      const data = block.split('\n').filter(l => l.startsWith('data:')).map(l => l.slice(5).replace(/^ /, '')).join('\n')
      if (data) onEvent(JSON.parse(data) as AskEvent)
    }
  }
}

export interface ImportResult { fileName: string; noteId: Guid | null; title: string | null; error: string | null }

/** Extensions the server converts to notes (keep in sync with DocumentImporter). */
export const IMPORT_EXTENSIONS = [
  '.md', '.markdown', '.mdx', '.txt', '.text', '.log',
  '.pdf', '.docx', '.xlsx', '.pptx', '.doc', '.xls', '.ppt', '.odt', '.ods', '.odp', '.rtf', '.epub', '.html', '.htm', '.csv',
  '.png', '.jpg', '.jpeg', '.gif', '.webp', '.bmp', '.tif', '.tiff',
  '.cs', '.fs', '.ts', '.tsx', '.js', '.jsx', '.mjs', '.py', '.go', '.rs', '.java', '.kt', '.swift', '.rb', '.php',
  '.c', '.h', '.cpp', '.hpp', '.sh', '.ps1', '.sql', '.json', '.yaml', '.yml', '.toml', '.xml', '.css', '.scss', '.svelte', '.vue',
]

/** Upload files as multipart form data; each becomes a note (converted to markdown) and is ingested in the background. */
export async function importFiles(files: File[], folderPath?: string | null): Promise<ImportResult[]> {
  const form = new FormData()
  for (const f of files) form.append('files', f, f.name)
  if (folderPath) form.append('folderPath', folderPath)
  const res = await fetch('/api/v1/notes/import', { method: 'POST', headers: BASE_HEADERS, body: form })
  if (!res.ok) throw new ApiError(res.status, (await res.text()) || res.statusText)
  return res.json()
}

/** The readable part of an API error: a problem response's detail, or the text as is. */
export function errorMessage(e: unknown): string {
  const text = (e as Error)?.message ?? String(e)
  try { return JSON.parse(text).detail ?? text } catch { return text }
}

/** Text of a skill file (fetched raw, so JSON files stay text). */
export async function skillFileText(name: string, path: string): Promise<string> {
  const res = await fetch(api.skillFileUrl(name, path), { headers: BASE_HEADERS })
  if (!res.ok) throw new ApiError(res.status, (await res.text()) || res.statusText)
  return res.text()
}

/** Uploads zips, SKILL.md files or a folder's files (with their relative paths); every folder with a SKILL.md becomes a skill. */
export async function importSkills(files: { file: File; path: string }[], replace = false): Promise<SkillImportResult[]> {
  const form = new FormData()
  for (const f of files) {
    form.append('files', f.file, f.file.name)
    form.append('paths', f.path)
  }
  const res = await fetch(`/api/v1/skills/import?replace=${replace}`, { method: 'POST', headers: BASE_HEADERS, body: form })
  if (!res.ok) throw new ApiError(res.status, (await res.text()) || res.statusText)
  return res.json()
}

/** Download via fetch so errors surface as a toast instead of a broken page. */
export async function download(path: string, fallbackName: string) {
  const res = await fetch(`/api/v1${path}`, { headers: BASE_HEADERS })
  if (!res.ok) throw new ApiError(res.status, res.statusText)
  const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(res.headers.get('content-disposition') ?? '')?.[1] ?? fallbackName
  const url = URL.createObjectURL(await res.blob())
  const a = Object.assign(document.createElement('a'), { href: url, download: decodeURIComponent(name) })
  a.click()
  URL.revokeObjectURL(url)
}
