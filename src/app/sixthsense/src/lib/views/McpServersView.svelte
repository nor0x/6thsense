<script lang="ts">
  import { onMount } from 'svelte'
  import { api, errorMessage, type McpAuth, type McpExposure, type McpServerInput, type McpServerView, type McpServersResponse, type McpTransport } from '../api'
  import { app } from '../state.svelte'

  type Row = { name: string; value: string; stored: boolean }
  type Preset = { label: string; hint: string; localOnly?: boolean; input: Partial<McpServerInput>; headers?: [string, string][] }

  // Examples that fill in the form; everything stays editable.
  const PRESETS: Preset[] = [
    {
      label: 'Microsoft 365', localOnly: true,
      hint: 'Softeria’s community ms-365-mcp-server (mail, calendar, OneDrive, OneNote, To Do, …), started on this computer with your Microsoft 365 connection. Needs Node.js.',
      input: { name: 'Microsoft 365', id: 'm365', transport: 'Stdio', command: 'npx', args: ['-y', '@softeria/ms-365-mcp-server'], auth: 'Microsoft', tokenEnvVar: 'MS365_MCP_OAUTH_TOKEN' },
    },
    {
      label: 'Microsoft 365 (HTTP)', localOnly: true,
      hint: 'The same server, run by you with `npx -y @softeria/ms-365-mcp-server --http 3000`; SixthSense passes it your Microsoft 365 connection.',
      input: { name: 'Microsoft 365', id: 'm365', transport: 'Http', url: 'http://localhost:3000/mcp', auth: 'Microsoft' },
    },
    {
      label: 'GitHub',
      hint: 'GitHub’s remote MCP server, with a personal access token (github.com → Settings → Developer settings).',
      input: { name: 'GitHub', id: 'github', transport: 'Http', url: 'https://api.githubcopilot.com/mcp/', auth: 'Headers' },
      headers: [['Authorization', 'Bearer ']],
    },
    {
      label: 'Notion',
      hint: 'Notion’s remote MCP server; you sign in to Notion.',
      input: { name: 'Notion', id: 'notion', transport: 'Http', url: 'https://mcp.notion.com/mcp', auth: 'OAuth' },
    },
  ]
  const AUTH_LABEL: Record<McpAuth, string> = { None: 'No sign-in', Headers: 'Headers (API key, token)', OAuth: 'Sign in (OAuth)', Microsoft: 'My Microsoft 365 connection' }
  const STATUS_LABEL: Record<McpServerView['status'], string> = { ready: 'ready', off: 'off', error: 'not working', signin: 'needs sign-in', new: 'connecting…' }
  const DEFAULT_TOKEN_VAR = 'MS365_MCP_OAUTH_TOKEN'

  let data = $state<McpServersResponse | null>(null)
  let selectedId = $state<string | null>(null)
  let mode = $state<'view' | 'add' | 'edit'>('view')
  let busy = $state<string | null>(null)
  let formError = $state<string | null>(null)
  let presetHint = $state<string | null>(null)

  // form
  let fName = $state('')
  let fId = $state('')
  let idTouched = false
  let fTransport = $state<McpTransport>('Http')
  let fUrl = $state('')
  let fCommand = $state('')
  let fArgs = $state('')
  let fCwd = $state('')
  let fAuth = $state<McpAuth>('None')
  let fHeaders = $state<Row[]>([])
  let fEnv = $state<Row[]>([])
  let fTokenVar = $state(DEFAULT_TOKEN_VAR)
  let fClientId = $state('')
  let fClientSecret = $state('')
  let fScopes = $state('')
  let fExposure = $state<McpExposure>('Tools')

  const servers = $derived(data?.servers ?? [])
  const selected = $derived(servers.find(s => s.id === selectedId) ?? null)
  const local = $derived(!!data?.localCommands)
  const presets = $derived(PRESETS.filter(p => local || !p.localOnly))
  const microsoftConnected = $derived(app.connectors.some(c => c.id === 'microsoft' && c.connection && !c.connection.lastError))

  onMount(async () => {
    await load()
    if (!selectedId && servers.length) selectedId = servers[0].id
  })

  async function load() {
    try { data = await api.mcpServers() } catch (e) { app.notify(`Couldn't load MCP servers: ${errorMessage(e)}`) }
  }

  function replace(server: McpServerView) {
    if (!data) return
    const i = data.servers.findIndex(s => s.id === server.id)
    data.servers = i < 0 ? [...data.servers, server] : data.servers.map(s => (s.id === server.id ? server : s))
  }

  function slug(name: string) {
    return name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 24).replace(/-+$/, '') || 'server'
  }

  function startAdd(preset?: Preset) {
    mode = 'add'
    formError = null
    presetHint = preset?.hint ?? null
    const p = preset?.input ?? {}
    fName = p.name ?? ''
    fId = p.id ?? ''
    idTouched = !!p.id
    fTransport = p.transport ?? 'Http'
    fUrl = p.url ?? ''
    fCommand = p.command ?? ''
    fArgs = (p.args ?? []).join('\n')
    fCwd = ''
    fAuth = p.auth ?? 'None'
    fHeaders = (preset?.headers ?? []).map(([name, value]) => ({ name, value, stored: false }))
    fEnv = []
    fTokenVar = p.tokenEnvVar ?? DEFAULT_TOKEN_VAR
    fClientId = fClientSecret = fScopes = ''
    fExposure = 'Tools'
  }

  function startEdit(s: McpServerView) {
    mode = 'edit'
    formError = null
    presetHint = null
    fName = s.name
    fId = s.id
    fTransport = s.transport
    fUrl = s.url ?? ''
    fCommand = s.command ?? ''
    fArgs = s.args.join('\n')
    fCwd = s.workingDirectory ?? ''
    fAuth = s.auth
    fHeaders = s.headerNames.map(name => ({ name, value: '', stored: true }))
    fEnv = s.envNames.map(name => ({ name, value: '', stored: true }))
    fTokenVar = s.tokenEnvVar ?? DEFAULT_TOKEN_VAR
    fClientId = s.oAuthClientId ?? ''
    fClientSecret = ''
    fScopes = s.oAuthScopes ?? ''
    fExposure = s.exposure
  }

  function onName() {
    if (mode === 'add' && !idTouched) fId = slug(fName)
  }

  const rows = (list: Row[]) => Object.fromEntries(list.filter(r => r.name.trim()).map(r => [r.name.trim(), r.value]))

  function formInput(): McpServerInput {
    const stdio = fTransport === 'Stdio'
    return {
      name: fName.trim(),
      id: mode === 'add' ? fId.trim() || null : undefined,
      transport: fTransport,
      url: stdio ? null : fUrl.trim(),
      command: stdio ? fCommand.trim() : null,
      args: stdio ? fArgs.split('\n').map(a => a.trim()).filter(Boolean) : [],
      workingDirectory: stdio ? fCwd.trim() || null : null,
      auth: fAuth,
      headers: !stdio && fAuth === 'Headers' ? rows(fHeaders) : {},
      env: stdio ? rows(fEnv) : {},
      tokenEnvVar: stdio && fAuth === 'Microsoft' ? fTokenVar.trim() || null : null,
      oAuthClientId: fAuth === 'OAuth' ? fClientId.trim() || null : null,
      // null keeps the stored secret
      oAuthClientSecret: fAuth === 'OAuth' && fClientSecret ? fClientSecret : null,
      oAuthScopes: fAuth === 'OAuth' ? fScopes.trim() || null : null,
      enabled: mode === 'edit' ? selected?.enabled ?? true : true,
      exposure: fExposure,
    }
  }

  /** The stored server as input, so a single setting can change; empty secret values keep the stored ones. */
  function inputOf(s: McpServerView, changes: Partial<McpServerInput>): McpServerInput {
    return {
      name: s.name, transport: s.transport, url: s.url, command: s.command, args: s.args, workingDirectory: s.workingDirectory,
      auth: s.auth, headers: Object.fromEntries(s.headerNames.map(n => [n, ''])), env: Object.fromEntries(s.envNames.map(n => [n, ''])),
      tokenEnvVar: s.tokenEnvVar, oAuthClientId: s.oAuthClientId, oAuthClientSecret: null, oAuthScopes: s.oAuthScopes,
      enabled: s.enabled, exposure: s.exposure, ...changes,
    }
  }

  async function submit(e: SubmitEvent) {
    e.preventDefault()
    formError = null
    busy = 'form'
    try {
      const server = mode === 'add' ? await api.addMcpServer(formInput()) : await api.updateMcpServer(fId, formInput())
      replace(server)
      selectedId = server.id
      mode = 'view'
      if (server.status === 'signin') await signIn(server)
      else if (server.status === 'ready') app.notify(`${server.name}: ${server.tools.length} tool${server.tools.length === 1 ? '' : 's'} available to your agents`)
    } catch (err) {
      formError = errorMessage(err)
    } finally {
      busy = null
    }
  }

  async function change(s: McpServerView, changes: Partial<McpServerInput>) {
    busy = s.id
    try { replace(await api.updateMcpServer(s.id, inputOf(s, changes))) }
    catch (e) { app.notify(errorMessage(e)) }
    finally { busy = null }
  }

  async function toggleTool(s: McpServerView, tool: string, enabled: boolean) {
    const disabled = s.tools.filter(t => (t.name === tool ? !enabled : !t.enabled)).map(t => t.name)
    try { replace(await api.setMcpTools(s.id, disabled)) } catch (e) { app.notify(errorMessage(e)) }
  }

  async function setAll(s: McpServerView, enabled: boolean) {
    try { replace(await api.setMcpTools(s.id, enabled ? [] : s.tools.map(t => t.name))) } catch (e) { app.notify(errorMessage(e)) }
  }

  async function refresh(s: McpServerView) {
    busy = s.id
    try {
      const server = await api.refreshMcpServer(s.id)
      replace(server)
      if (server.status === 'ready') app.notify(`${server.name}: ${server.tools.length} tools`)
    } catch (e) { app.notify(errorMessage(e)) }
    finally { busy = null }
  }

  async function signIn(s: McpServerView) {
    busy = s.id
    try {
      const { url } = await api.signInMcpServer(s.id)
      if (url) { location.href = url; return }
      app.notify(`Already signed in to ${s.name}`)
      await load()
    } catch (e) { app.notify(`Couldn't start the sign-in: ${errorMessage(e)}`) }
    busy = null
  }

  async function remove(s: McpServerView) {
    if (!confirm(`Remove ${s.name}? Agents lose its tools, and its stored credentials are deleted.`)) return
    await api.deleteMcpServer(s.id)
    if (data) data.servers = data.servers.filter(x => x.id !== s.id)
    selectedId = servers[0]?.id ?? null
  }

  async function copy(text: string) {
    try { await navigator.clipboard.writeText(text); app.notify('Copied') } catch { /* blocked */ }
  }

  const where = (s: McpServerView) => (s.transport === 'Stdio' ? [s.command, ...s.args].join(' ') : s.url ?? '')
  const enabledCount = (s: McpServerView) => s.tools.filter(t => t.enabled).length
</script>

{#snippet rowsEditor(list: Row[], kind: 'header' | 'variable', placeholder: string)}
  <div class="rows">
    {#each list as row, i (i)}
      <div class="kv">
        <input class="mono" bind:value={row.name} placeholder={kind === 'header' ? 'Header, e.g. Authorization' : 'NAME'} aria-label="{kind} name" />
        <input type="password" bind:value={row.value} placeholder={row.stored ? 'unchanged' : placeholder} aria-label="{kind} value" autocomplete="off" />
        <button type="button" class="ghost icon" aria-label="Remove" onclick={() => list.splice(i, 1)}>✕</button>
      </div>
    {/each}
    <button type="button" class="ghost small add" onclick={() => list.push({ name: '', value: '', stored: false })}>+ {kind === 'header' ? 'Header' : 'Variable'}</button>
  </div>
{/snippet}

{#snippet guide()}
  <ol class="guide">
    <li><b>Add a server</b> by its URL (or, on your computer, the command that starts it) with whatever it needs to sign in. The credentials stay encrypted in SixthSense.</li>
    <li><b>Connect your agents to SixthSense</b> once: <code>{location.origin}/mcp</code>{#if !local} with an API key from Account{/if}.</li>
    <li>They see the server's tools next to SixthSense's own, as <code>server__tool</code>, and every call shows up under Activity.</li>
  </ol>
{/snippet}

<section class="mcp" class:has-selection={mode !== 'view' || !!selected} aria-label="MCP servers">
  <header>
    <h2>MCP servers</h2>
    <span class="muted small sub">Your own MCP servers, passed on to every agent connected to SixthSense.</span>
    <div class="spacer"></div>
    <button class="primary small" onclick={() => startAdd()}>+ Add server</button>
  </header>

  {#if data && !servers.length && mode === 'view'}
    <div class="intro">
      <div class="intro-card">
        <h3>One connection for all your tools</h3>
        <p class="muted">
          Bring the MCP servers you use (GitHub, Notion, your own, or a Microsoft Graph server on top of your Microsoft 365 connection)
          to SixthSense, and every agent connected to it can use them, next to your knowledge. You set them up once, with their
          credentials kept here instead of in every agent.
        </p>
        {@render guide()}
        <div class="row">
          <button class="primary" onclick={() => startAdd()}>+ Add server</button>
          {#each presets as p (p.label)}<button onclick={() => startAdd(p)} title={p.hint}>{p.label}</button>{/each}
        </div>
      </div>
    </div>
  {:else if data}
    <div class="body">
      <aside class="list">
        {#each servers as s (s.id)}
          <button class="card ghost" class:selected={s.id === selectedId && mode === 'view'} onclick={() => { selectedId = s.id; mode = 'view' }}>
            <span class="name"><span class="dot {s.status}"></span>{s.name}</span>
            <span class="meta muted">{s.id} · {s.status === 'ready' ? `${enabledCount(s)} tool${enabledCount(s) === 1 ? '' : 's'}${s.exposure === 'OnDemand' ? ', on demand' : ''}` : STATUS_LABEL[s.status]}</span>
          </button>
        {/each}
      </aside>

      <div class="detail">
        {#if mode !== 'view'}
          <form class="form" onsubmit={submit}>
            <button type="button" class="ghost back" onclick={() => (mode = 'view')}>‹ Servers</button>
            <h3>{mode === 'add' ? 'Add an MCP server' : `Edit ${fName}`}</h3>
            {#if mode === 'add'}
              <div class="presets">
                <span class="muted small">Examples:</span>
                {#each presets as p (p.label)}<button type="button" class="ghost small" title={p.hint} onclick={() => startAdd(p)}>{p.label}</button>{/each}
              </div>
              {#if presetHint}<p class="small muted hint">{presetHint}</p>{/if}
            {/if}

            <div class="pair">
              <label>
                <span>Name</span>
                <input bind:value={fName} oninput={onName} placeholder="e.g. GitHub" maxlength="60" required />
              </label>
              <label>
                <span>Id</span>
                <input class="mono" bind:value={fId} oninput={() => (idTouched = true)} disabled={mode === 'edit'} maxlength="24" placeholder="github" />
                <small class="muted">Agents see its tools as <code>{fId || 'id'}__tool</code>.</small>
              </label>
            </div>

            <div class="field">
              <span>Where it runs</span>
              <div class="seg">
                <button type="button" class:active={fTransport === 'Http'} onclick={() => (fTransport = 'Http')}>Remote (URL)</button>
                <button type="button" class:active={fTransport === 'Stdio'} disabled={!local}
                  title={local ? 'A command SixthSense starts on this computer (stdio)' : 'Only when SixthSense runs on your computer'}
                  onclick={() => { fTransport = 'Stdio'; if (fAuth === 'Headers' || fAuth === 'OAuth') fAuth = 'None' }}>Local command</button>
              </div>
            </div>

            {#if fTransport === 'Http'}
              <label>
                <span>URL</span>
                <input class="mono" type="url" bind:value={fUrl} placeholder="https://example.com/mcp" required />
              </label>
            {:else}
              <div class="pair">
                <label>
                  <span>Command</span>
                  <input class="mono" bind:value={fCommand} placeholder="npx" required />
                </label>
                <label>
                  <span>Working directory <em class="muted">(optional)</em></span>
                  <input class="mono" bind:value={fCwd} placeholder="~/projects" />
                </label>
              </div>
              <label>
                <span>Arguments <em class="muted">(one per line)</em></span>
                <textarea class="mono" rows="3" bind:value={fArgs} placeholder={'-y\n@scope/some-mcp-server'}></textarea>
              </label>
            {/if}

            <label>
              <span>Sign-in</span>
              <select bind:value={fAuth}>
                {#each (fTransport === 'Http' ? ['None', 'Headers', 'OAuth', 'Microsoft'] : ['None', 'Microsoft']) as a (a)}
                  <option value={a}>{AUTH_LABEL[a as McpAuth]}</option>
                {/each}
              </select>
            </label>

            {#if fAuth === 'Headers'}
              <div class="field">
                <span>Headers <em class="muted">(sent with every request; stored encrypted, never shown again)</em></span>
                {@render rowsEditor(fHeaders, 'header', 'Bearer …')}
              </div>
            {:else if fAuth === 'OAuth'}
              <p class="small muted">After saving you sign in to the server in this browser. SixthSense registers itself with the server and keeps the sign-in.</p>
              <details>
                <summary class="small">Advanced: a pre-registered client</summary>
                <div class="pair">
                  <label><span>Client id</span><input class="mono" bind:value={fClientId} placeholder="registered automatically" /></label>
                  <label><span>Client secret</span><input type="password" bind:value={fClientSecret} placeholder={mode === 'edit' && selected?.hasOAuthClientSecret ? 'unchanged' : ''} autocomplete="off" /></label>
                </div>
                <label><span>Scopes</span><input class="mono" bind:value={fScopes} placeholder="as the server asks" /></label>
              </details>
            {:else if fAuth === 'Microsoft'}
              <div class="warn small">
                {#if fTransport === 'Http'}This server receives your Microsoft access token with every request{:else}The command gets your Microsoft access token in an environment variable{/if}
                and can read what your Microsoft 365 connection can (mail, calendar, files, OneNote, To Do). Only use servers you trust.
                {#if !microsoftConnected}<br /><b>Connect Microsoft 365 under Connectors first.</b>{/if}
              </div>
              {#if fTransport === 'Stdio'}
                <label>
                  <span>Environment variable for the token</span>
                  <input class="mono" bind:value={fTokenVar} placeholder={DEFAULT_TOKEN_VAR} />
                </label>
              {/if}
            {/if}

            {#if fTransport === 'Stdio'}
              <div class="field">
                <span>Environment variables <em class="muted">(stored encrypted)</em></span>
                {@render rowsEditor(fEnv, 'variable', 'value')}
              </div>
            {/if}

            <div class="field">
              <span>How agents see its tools</span>
              <div class="seg">
                <button type="button" class:active={fExposure === 'Tools'} onclick={() => (fExposure = 'Tools')}>In their tool list</button>
                <button type="button" class:active={fExposure === 'OnDemand'} onclick={() => (fExposure = 'OnDemand')}>On demand</button>
              </div>
              <small class="muted">{fExposure === 'Tools' ? 'Each tool is listed as server__tool.' : 'For servers with many tools: agents find them with list_mcp_servers and call them with call_mcp_tool, so they don’t fill the context.'}</small>
            </div>

            {#if formError}<div class="error-box">{formError}</div>{/if}
            <div class="row">
              <button class="primary" type="submit" disabled={busy === 'form'}>{busy === 'form' ? 'Connecting…' : mode === 'add' ? 'Add server' : 'Save'}</button>
              <button type="button" class="ghost" onclick={() => (mode = 'view')}>Cancel</button>
            </div>
          </form>
        {:else if selected}
          {@const s = selected}
          <div class="head">
            <button class="ghost back" onclick={() => (selectedId = null)}>‹ Servers</button>
            <div class="title">
              <h3>{s.name}</h3>
              <div class="chips">
                <span class="chip mono" title="Tool prefix">{s.id}</span>
                <span class="chip mono" title={where(s)}>{where(s)}</span>
                <span class="chip">{AUTH_LABEL[s.auth]}{s.auth === 'OAuth' ? (s.signedIn ? ' · signed in' : ' · not signed in') : ''}</span>
                {#each s.headerNames as h (h)}<span class="chip mono" title="Header (value stored encrypted)">{h}: •••</span>{/each}
                {#each s.envNames as v (v)}<span class="chip mono" title="Environment variable (value stored encrypted)">{v}=•••</span>{/each}
              </div>
            </div>
            <div class="actions">
              <label class="switch" title={s.enabled ? 'Agents can use it' : 'Turned off: agents don’t see it'}>
                <input type="checkbox" checked={s.enabled} disabled={busy === s.id} onchange={e => change(s, { enabled: (e.currentTarget as HTMLInputElement).checked })} />
                {s.enabled ? 'On' : 'Off'}
              </label>
              {#if s.auth === 'OAuth'}
                <button class:primary={s.status === 'signin'} class="small" disabled={busy === s.id} onclick={() => signIn(s)}>{s.signedIn ? 'Sign in again' : 'Sign in'}</button>
              {/if}
              <button class="ghost small" disabled={busy === s.id || !s.enabled} onclick={() => refresh(s)} title="Connect again and list its tools">{busy === s.id ? 'Connecting…' : 'Refresh'}</button>
              <button class="ghost small" onclick={() => startEdit(s)}>Edit</button>
              <button class="ghost small" onclick={() => remove(s)}>Remove</button>
            </div>
          </div>

          {#if s.status === 'signin'}
            <div class="notice">Sign in to {s.name} to let your agents use it.</div>
          {:else if s.lastError && s.enabled}
            <div class="error-box">{s.lastError}</div>
          {/if}

          <div class="tools-bar">
            <div class="seg" role="group" aria-label="How agents see its tools">
              <button class:active={s.exposure === 'Tools'} disabled={busy === s.id} onclick={() => s.exposure !== 'Tools' && change(s, { exposure: 'Tools' })} title="Each tool is in the agents' tool list">In tool list</button>
              <button class:active={s.exposure === 'OnDemand'} disabled={busy === s.id} onclick={() => s.exposure !== 'OnDemand' && change(s, { exposure: 'OnDemand' })} title="Agents find the tools with list_mcp_servers and call them with call_mcp_tool">On demand</button>
            </div>
            <span class="muted small">{enabledCount(s)} of {s.tools.length} tools on{s.toolsUtc ? ` · listed ${new Date(s.toolsUtc).toLocaleString()}` : ''}</span>
            <div class="spacer"></div>
            {#if s.tools.length}
              <button class="ghost small" onclick={() => setAll(s, true)}>All on</button>
              <button class="ghost small" onclick={() => setAll(s, false)}>All off</button>
            {/if}
          </div>

          <ul class="tools">
            {#each s.tools as t (t.name)}
              <li class:off={!t.enabled}>
                <input type="checkbox" checked={t.enabled} onchange={e => toggleTool(s, t.name, (e.currentTarget as HTMLInputElement).checked)} aria-label="Offer {t.name} to agents" />
                <div class="tool">
                  <div class="tool-name">
                    <button class="ghost mono name-btn" title="Copy the name agents use" onclick={() => copy(s.exposure === 'Tools' ? t.exposedAs : t.name)}>{s.exposure === 'Tools' ? t.exposedAs : t.name}</button>
                    {#if t.readOnly}<span class="badge">read-only</span>{/if}
                    {#if t.destructive}<span class="badge strong">changes data</span>{/if}
                  </div>
                  {#if t.description}<p class="muted">{t.description}</p>{/if}
                </div>
              </li>
            {:else}
              <li class="muted none">{s.status === 'ready' ? 'This server has no tools.' : 'Its tools show up once SixthSense can connect to it.'}</li>
            {/each}
          </ul>
          <details class="how">
            <summary class="small muted">How agents reach it</summary>
            {@render guide()}
          </details>
        {:else}
          <p class="muted pick">Pick a server.</p>
        {/if}
      </div>
    </div>
  {/if}
</section>

<style>
  .mcp { height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { display: flex; align-items: center; gap: 8px; padding: 12px 20px; border-bottom: 1px solid var(--border); flex-wrap: wrap; }
  h2 { margin: 0 8px 0 0; font-size: 16px; letter-spacing: -.01em; }
  .sub { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; min-width: 0; }
  .spacer { flex: 1; }
  .small { font-size: 12px; }
  button.small { padding: 4px 12px; }
  .mono { font-family: var(--mono); }
  code { font-family: var(--mono); font-size: 12px; }
  .row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }

  .body { flex: 1; min-height: 0; display: flex; }
  .list { width: 260px; flex-shrink: 0; border-right: 1px solid var(--border); overflow: auto; padding: 8px; display: flex; flex-direction: column; gap: 2px; }
  .card { display: flex; flex-direction: column; align-items: stretch; gap: 2px; text-align: left; border-radius: 10px; padding: 9px 12px; }
  .card .name { font-size: 13.5px; font-weight: 600; display: flex; align-items: center; gap: 8px; }
  .card .meta { font-size: 11.5px; padding-left: 15px; }
  .card.selected { background: var(--panel-2); }
  .dot { width: 7px; height: 7px; border-radius: 50%; flex-shrink: 0; border: 1px solid var(--muted); }
  .dot.ready { border: none; background: var(--glass); box-shadow: var(--glass-shadow); }
  .dot.error, .dot.signin { border: none; background: var(--text); }
  .dot.new { border-style: dashed; }

  .detail { flex: 1; min-width: 0; display: flex; flex-direction: column; min-height: 0; overflow: auto; }
  .head { display: flex; gap: 16px; align-items: flex-start; padding: 16px 20px 12px; border-bottom: 1px solid var(--border); flex-wrap: wrap; }
  .title { flex: 1; min-width: 240px; }
  .title h3 { margin: 0 0 8px; font-size: 17px; letter-spacing: -.01em; }
  .chips { display: flex; flex-wrap: wrap; gap: 4px 6px; }
  .chip { font-size: 11px; padding: 1px 9px; border: 1px solid var(--border); border-radius: var(--pill); max-width: 360px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .actions { display: flex; gap: 4px; align-items: center; flex-wrap: wrap; }
  .switch { display: inline-flex; align-items: center; gap: 6px; font-size: 12px; margin-right: 6px; cursor: pointer; }
  .back { display: none; }
  .notice, .error-box, .warn { margin: 12px 20px 0; padding: 10px 14px; border-radius: var(--radius); font-size: 12.5px; line-height: 1.5; }
  .notice { border: 1px dashed var(--text); }
  .error-box { border: 1px solid var(--text); white-space: pre-wrap; font-family: var(--mono); font-size: 12px; }
  .warn { margin: 0; border: 1px dashed var(--text); }

  .tools-bar { display: flex; align-items: center; gap: 12px; padding: 12px 20px 4px; flex-wrap: wrap; }
  .tools { list-style: none; margin: 0; padding: 4px 20px 12px; }
  .tools li { display: flex; gap: 10px; align-items: flex-start; padding: 8px 0; border-top: 1px solid var(--border); }
  .tools li:first-child { border-top: none; }
  .tools li.off .tool { opacity: .5; }
  .tools li input { margin-top: 4px; }
  .tool { min-width: 0; flex: 1; }
  .tool-name { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
  .name-btn { padding: 1px 6px; margin-left: -6px; font-size: 12.5px; font-weight: 600; border-radius: 6px; }
  .tool p { margin: 2px 0 0; font-size: 12.5px; line-height: 1.45; display: -webkit-box; -webkit-line-clamp: 3; line-clamp: 3; -webkit-box-orient: vertical; overflow: hidden; }
  .badge { font-size: 10.5px; padding: 0 7px; border: 1px solid var(--border); border-radius: var(--pill); color: var(--muted); }
  .badge.strong { border-color: var(--text); color: var(--text); }
  .none { font-size: 13px; }
  .how { border-top: 1px solid var(--border); padding: 8px 20px 16px; margin-top: auto; }
  .how summary { cursor: pointer; }
  .guide { margin: 12px 0 4px; padding-left: 20px; display: flex; flex-direction: column; gap: 8px; font-size: 13px; line-height: 1.5; }

  .form { padding: 20px; display: flex; flex-direction: column; gap: 14px; max-width: 760px; width: 100%; }
  .form h3 { margin: 0; font-size: 16px; }
  .form label, .field { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
  .form label > span, .field > span { font-size: 12px; font-weight: 600; }
  .form em { font-style: normal; font-weight: 400; }
  .form small { font-size: 11.5px; }
  .form textarea { resize: vertical; font-size: 13px; line-height: 1.5; }
  .form select { width: max-content; }
  .form .seg { align-self: flex-start; }
  .form .error-box { margin: 0; }
  .form details summary { cursor: pointer; margin-bottom: 8px; }
  .pair { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
  .presets { display: flex; align-items: center; gap: 4px; flex-wrap: wrap; margin-top: -6px; }
  .hint { margin: -8px 0 0; line-height: 1.5; }
  .rows { display: flex; flex-direction: column; gap: 6px; }
  .kv { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1.4fr) 30px; gap: 6px; }
  .kv input { font-size: 12.5px; padding: 5px 10px; }
  .icon { width: 30px; height: 30px; padding: 0; }
  .add { align-self: flex-start; }

  .pick { margin: auto; font-size: 13px; }
  .intro { flex: 1; overflow: auto; display: flex; justify-content: center; align-items: flex-start; padding: 8vh 20px 24px; }
  .intro-card { max-width: 640px; display: flex; flex-direction: column; gap: 6px; }
  .intro-card h3 { margin: 0; font-size: 22px; letter-spacing: -.02em; }
  .intro-card p { margin: 6px 0 0; font-size: 14px; line-height: 1.55; }
  .intro-card .row { margin-top: 10px; }

  @media (max-width: 760px) {
    header { padding: 10px 12px; }
    .sub { display: none; }
    .list { width: 100%; border-right: none; }
    .has-selection .list { display: none; }
    .mcp:not(.has-selection) .detail { display: none; }
    .back { display: inline-block; align-self: flex-start; padding: 4px 8px; }
    .head { padding: 12px; }
    .pair { grid-template-columns: 1fr; }
    .form { padding: 14px 12px; }
    .tools, .tools-bar { padding-left: 12px; padding-right: 12px; }
  }
</style>
