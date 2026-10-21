<script lang="ts">
  import Logo from './Logo.svelte'
  import { ApiError, auth } from '../api'
  import { app } from '../state.svelte'

  // The emailed link opens the app with ?login=<token>. We verify on a click, not on load:
  // mail scanners prefetch links, and a GET that signed in would burn the token.
  let token = $state(new URLSearchParams(location.search).get('login'))
  let email = $state('')
  let sent = $state(false)
  let busy = $state(false)
  let error = $state<string | null>(null)

  function clearToken() {
    const url = new URL(location.href)
    url.searchParams.delete('login')
    history.replaceState(null, '', url)
    token = null
  }

  async function sendLink(e: SubmitEvent) {
    e.preventDefault()
    busy = true
    error = null
    try {
      await auth.requestLink(email.trim())
      sent = true
    } catch (err) {
      error = err instanceof ApiError && err.status === 429 ? 'Too many attempts, try again in a minute.'
        : err instanceof ApiError && err.status === 400 ? err.message
        : "We couldn't send the email. Try again in a moment."
    } finally {
      busy = false
    }
  }

  async function verify() {
    if (!token) return
    busy = true
    error = null
    try {
      await auth.verify(token)
      clearToken()
      await app.load()
    } catch (err) {
      clearToken()
      error = err instanceof ApiError && err.status === 400 ? 'That sign-in link is invalid, expired or already used. Request a new one.' : (err as Error).message
    } finally {
      busy = false
    }
  }
</script>

<div class="login">
  <div class="card">
    <Logo size={72} />
    <h1>SixthSense</h1>
    <p class="muted">Your knowledge. Any model.</p>

    {#if token}
      <button class="primary" onclick={verify} disabled={busy}>{busy ? 'Signing in…' : 'Continue signing in'}</button>
    {:else if sent}
      <p class="sent">Check your inbox. We sent a sign-in link to <strong>{email.trim()}</strong>.</p>
      <p class="muted small">The link works once and expires in 15 minutes.</p>
      <button class="ghost" onclick={() => { sent = false }}>Use a different email</button>
    {:else}
      <form onsubmit={sendLink}>
        <input type="email" bind:value={email} placeholder="you@example.com" autocomplete="email" required />
        <button class="primary" type="submit" disabled={busy}>{busy ? 'Sending…' : 'Email me a sign-in link'}</button>
      </form>
      <p class="muted small">No password needed. New here? The same link creates your account.</p>
    {/if}

    {#if error}<p class="error small" role="alert">{error}</p>{/if}
    <a class="about small muted" href="/">What is SixthSense?</a>
  </div>
</div>

<style>
  .login { height: 100%; display: grid; place-items: center; padding: 16px; }
  .card, form { display: flex; flex-direction: column; gap: 10px; width: min(360px, 100%); text-align: center; align-items: stretch; }
  .card > :global(.logo) { align-self: center; }
  h1 { margin: 4px 0 0; }
  p { margin: 0 0 8px; }
  .sent { margin-top: 8px; }
  .small { font-size: 12px; margin-top: 8px; }
  .error { color: var(--text); font-weight: 550; }
  .about { margin-top: 16px; text-decoration: none; }
  .about:hover { color: var(--text); }
</style>
