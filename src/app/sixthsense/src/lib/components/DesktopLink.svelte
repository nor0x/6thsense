<script lang="ts">
  import { api } from '../api'
  import { app } from '../state.svelte'

  // The desktop app opens /?desktop_port=…&desktop_state=…&desktop_machine=… and listens on that loopback port.
  // The request survives the magic-link sign-in round trip in localStorage (10 minutes).
  interface Pending { port: number; state: string; machine: string | null; at: number }
  const KEY = 'sixthsense.desktopLink'
  const TTL = 10 * 60_000

  function capture(): Pending | null {
    const q = new URLSearchParams(location.search)
    const port = Number(q.get('desktop_port'))
    const state = q.get('desktop_state')
    if (port && state) {
      const pending = { port, state, machine: q.get('desktop_machine'), at: Date.now() }
      try { localStorage.setItem(KEY, JSON.stringify(pending)) } catch { /* ignore */ }
      const url = new URL(location.href)
      for (const k of ['desktop_port', 'desktop_state', 'desktop_machine']) url.searchParams.delete(k)
      history.replaceState(null, '', url)
      return pending
    }
    try {
      const saved = JSON.parse(localStorage.getItem(KEY) ?? 'null') as Pending | null
      return saved && Date.now() - saved.at < TTL ? saved : null
    } catch { return null }
  }

  let pending = $state(capture())
  let busy = $state(false)
  const visible = $derived(!!pending && !app.needsLogin && app.me?.mode === 'hosted')

  function clear() {
    pending = null
    try { localStorage.removeItem(KEY) } catch { /* ignore */ }
  }

  async function connect() {
    if (!pending) return
    busy = true
    try {
      const { redirect } = await api.linkDesktop(pending.port, pending.state, pending.machine)
      clear()
      location.href = redirect
    } catch (e) {
      app.notify(`Could not connect the desktop app: ${e}`)
      busy = false
    }
  }
</script>

{#if visible && pending}
  <div class="backdrop">
    <div class="panel" role="dialog" aria-label="Connect desktop app">
      <h2>Connect the desktop app?</h2>
      <p>
        The SixthSense desktop app on <strong>{pending.machine ?? 'this computer'}</strong> wants access to your knowledge,
        to show it as a folder in Explorer / Finder. It gets its own API key, which you can revoke under Account.
      </p>
      <div class="row">
        <button onclick={clear} disabled={busy}>Cancel</button>
        <button class="primary" onclick={connect} disabled={busy}>{busy ? 'Connecting…' : 'Connect'}</button>
      </div>
    </div>
  </div>
{/if}

<style>
  .backdrop { position: fixed; inset: 0; background: rgb(0 0 0 / .35); backdrop-filter: blur(2px); display: flex; justify-content: center; align-items: flex-start; padding: 10vh 16px 16px; z-index: 60; }
  .panel { width: min(460px, 100%); background: var(--panel); border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow); padding: 20px; display: flex; flex-direction: column; gap: 14px; }
  h2 { font-size: 15px; margin: 0; }
  p { margin: 0; line-height: 1.5; }
  .row { display: flex; justify-content: flex-end; gap: 8px; }
  @media (max-width: 760px) { .backdrop { padding-top: max(16px, env(safe-area-inset-top)); } }
</style>
