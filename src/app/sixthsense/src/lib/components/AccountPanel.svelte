<script lang="ts">
  import { api, type ApiKeyInfo } from '../api'
  import { app } from '../state.svelte'

  let { onclose }: { onclose: () => void } = $props()

  let keys = $state<ApiKeyInfo[]>([])
  let label = $state('')
  /** Plaintext of a just-created key; the server never shows it again. */
  let created = $state<string | null>(null)
  let busy = $state(false)

  const mcpUrl = `${location.origin}/mcp`
  const mcpConfig = $derived(JSON.stringify({
    mcpServers: { sixthsense: { type: 'http', url: mcpUrl, headers: { Authorization: `Bearer ${created ?? '<your API key>'}` } } },
  }, null, 2))

  $effect(() => { load() })

  async function load() {
    try { keys = await api.apiKeys() } catch (e) { app.notify(`Couldn't load API keys: ${(e as Error).message}`) }
  }

  async function create(e: SubmitEvent) {
    e.preventDefault()
    busy = true
    try {
      const result = await api.createApiKey(label.trim() || 'API key')
      created = result.apiKey
      label = ''
      await load()
    } catch (err) {
      app.notify(`Couldn't create key: ${(err as Error).message}`)
    } finally {
      busy = false
    }
  }

  async function revoke(key: ApiKeyInfo) {
    if (!confirm(`Revoke "${key.label}"? Agents using it will stop working.`)) return
    await api.revokeApiKey(key.id)
    await load()
  }

  async function copy(text: string) {
    try { await navigator.clipboard.writeText(text); app.notify('Copied') } catch { /* clipboard blocked */ }
  }

  const date = (iso: string | null) => (iso ? new Date(iso).toLocaleDateString() : 'never')
</script>

<svelte:window onkeydown={e => { if (e.key === 'Escape') onclose() }} />

<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div class="backdrop" onclick={onclose}>
  <div class="panel" onclick={e => e.stopPropagation()} role="dialog" aria-label="Account" tabindex="-1">
    <header>
      <div>
        <strong>Account</strong>
        <div class="muted small">{app.me?.email ?? app.me?.user}</div>
      </div>
      <div class="row">
        <button class="ghost" onclick={() => { onclose(); app.openWelcome() }} title="What SixthSense is for, and a quick tour">About SixthSense</button>
        <button class="ghost" onclick={() => app.signOut()}>Sign out</button>
      </div>
    </header>

    <section>
      <h2>API keys</h2>
      <p class="muted small">Let agents and MCP clients (Claude Code, Claude Desktop, Cursor…) read and write your knowledge.</p>

      {#if created}
        <div class="created">
          <div class="small">Copy your new key now. It won't be shown again.</div>
          <div class="row"><code>{created}</code><button onclick={() => copy(created!)}>Copy</button></div>
        </div>
      {/if}

      <form onsubmit={create} class="row">
        <input bind:value={label} placeholder="Label, e.g. Claude Code on laptop" maxlength="60" />
        <button class="primary" type="submit" disabled={busy}>Create key</button>
      </form>

      {#if keys.length}
        <ul>
          {#each keys as k (k.id)}
            <li>
              <div>
                <div>{k.label} <code class="muted">{k.hint}</code></div>
                <div class="muted small">Created {date(k.createdUtc)} · last used {date(k.lastUsedUtc)}</div>
              </div>
              <button class="ghost small" onclick={() => revoke(k)}>Revoke</button>
            </li>
          {/each}
        </ul>
      {:else}
        <p class="muted small">No keys yet.</p>
      {/if}
    </section>

    <section>
      <h2>Connect over MCP</h2>
      <p class="muted small">Endpoint <code>{mcpUrl}</code>. Example client config:</p>
      <div class="snippet"><pre>{mcpConfig}</pre><button class="small" onclick={() => copy(mcpConfig)}>Copy</button></div>
    </section>
  </div>
</div>

<style>
  .backdrop { position: fixed; inset: 0; background: rgb(0 0 0 / .35); backdrop-filter: blur(2px); display: flex; justify-content: center; align-items: flex-start; padding: 10vh 16px 16px; z-index: 50; }
  .panel { width: min(560px, 100%); max-height: 80vh; overflow: auto; background: var(--panel); border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow); padding: 20px; display: flex; flex-direction: column; gap: 20px; }
  header { display: flex; justify-content: space-between; align-items: center; gap: 12px; }
  h2 { font-size: 13px; margin: 0 0 4px; }
  section p { margin: 0 0 10px; }
  .small { font-size: 12px; }
  .row { display: flex; gap: 8px; align-items: center; }
  .row input, .row code { flex: 1; min-width: 0; }
  .created { border: 1px solid var(--text); border-radius: 8px; padding: 10px; margin-bottom: 10px; display: flex; flex-direction: column; gap: 6px; }
  .created code { font-family: var(--mono); overflow-wrap: anywhere; }
  ul { list-style: none; margin: 12px 0 0; padding: 0; display: flex; flex-direction: column; }
  li { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 8px 0; border-top: 1px solid var(--border); }
  code { font-family: var(--mono); font-size: 12px; }
  .snippet { position: relative; }
  .snippet pre { margin: 0; padding: 12px; background: var(--panel-2); border-radius: 8px; font-family: var(--mono); font-size: 12px; overflow: auto; }
  @media (max-width: 760px) {
    .backdrop { padding: max(8px, env(safe-area-inset-top)) 8px 8px; }
    .panel { max-height: calc(100dvh - 16px); padding: 16px; }
  }
  .snippet button { position: absolute; top: 8px; right: 8px; padding: 2px 10px; }
</style>
