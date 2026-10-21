<script lang="ts">
  import { flip } from 'svelte/animate'
  import { fade, fly } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import { inView, play, reducedMotion, wait } from '../motion'

  interface Call { id: number; time: string; kind: 'MCP' | 'AI' | 'API'; tool: string; arg: string; client: string; ms: string; notes: string[] }

  const CALLS: Omit<Call, 'id' | 'time'>[] = [
    { kind: 'MCP', tool: 'search_knowledge', arg: 'Atlas beta date and open risks', client: 'Claude Code', ms: '340 ms', notes: ['Atlas launch plan', 'Weekly sync 14 Oct'] },
    { kind: 'MCP', tool: 'read_note', arg: 'API style guide', client: 'Cursor', ms: '45 ms', notes: ['API style guide'] },
    { kind: 'MCP', tool: 'remember', arg: 'Atlas beta update', client: 'Claude Desktop', ms: '88 ms', notes: ['Atlas beta update'] },
    { kind: 'AI', tool: 'Embeddings · chunks', arg: '', client: 'text-embedding-3-small', ms: '310 ms', notes: ['Atlas beta update'] },
    { kind: 'MCP', tool: 'search_knowledge', arg: 'Lisbon restaurants', client: 'ChatGPT', ms: '290 ms', notes: ['Lisbon restaurants', 'Notes from Ana'] },
    { kind: 'API', tool: 'GET /api/v1/context', arg: 'long run pace', client: 'n8n workflow', ms: '210 ms', notes: ['Half-marathon plan'] },
  ]
  const KEYS = ['Claude Desktop', 'Claude Code', 'Cursor', 'ChatGPT', 'n8n workflow']
  const VISIBLE = 4

  let rows = $state<Call[]>([])
  let calls = $state(138)
  let revoked = $state<string | null>(null)
  let pressing = $state<string | null>(null)
  let active = $state(false)
  let next = 0

  const clock = (i: number) => `10:${String(14 + i * 2).padStart(2, '0')}`

  function add(i: number) {
    rows = [{ ...CALLS[i % CALLS.length], id: next++, time: clock(i) }, ...rows].slice(0, VISIBLE)
    calls++
  }

  if (reducedMotion) for (let i = 0; i < VISIBLE; i++) add(i)

  async function scene(signal: AbortSignal) {
    rows = []; calls = 138; revoked = null; pressing = null
    await wait(500, signal)
    for (let i = 0; i < CALLS.length; i++) {
      add(i)
      await wait(2000, signal)
    }
    // The last call came from an automation: take its key back.
    pressing = 'n8n workflow'
    await wait(260, signal)
    pressing = null
    revoked = 'n8n workflow'
    await wait(3600, signal)
  }

  $effect(() => { if (active && !reducedMotion) return play(scene) })
</script>

<div class="stage" {@attach inView(v => (active = v))}>
  <div class="window">
    <header>
      <strong>Activity</strong>
      <div class="seg"><button class="active" tabindex="-1">All</button><button tabindex="-1">MCP</button><button tabindex="-1">API</button><button tabindex="-1">AI provider</button></div>
    </header>
    <div class="stats"><span class="muted">Last 7 days</span><span><b>{calls}</b> agent calls</span><span><b>5</b> clients</span><span class="wide"><b>23</b> notes touched</span></div>
    <ol>
      {#each rows as r (r.id)}
        <li class="row" animate:flip={{ duration: 600, easing: cubicOut }} in:fly={{ y: -14, duration: 600, easing: cubicOut }} out:fade={{ duration: 300 }}>
          <span class="time">{r.time}</span>
          <span class="badge">{r.kind}</span>
          <span class="what"><span class="tool">{r.tool}</span>{#if r.arg}<span class="arg muted">{r.arg}</span>{/if}</span>
          <span class="client">{r.client}</span>
          <span class="ms muted">{r.ms}</span>
          <span class="notes">{#each r.notes as n (n)}<span class="chip">{n}</span>{/each}</span>
        </li>
      {/each}
    </ol>
  </div>

  <div class="keys">
    <strong>API keys</strong>
    <ul>
      {#each KEYS as k (k)}
        <li class:revoked={revoked === k}>
          <span class="orb" class:off={revoked === k}></span><span class="name">{k}</span>
          {#if revoked === k}<span class="muted small" in:fade={{ duration: 250 }}>Revoked</span>{:else}<button class="small" class:pressed={pressing === k} tabindex="-1">Revoke</button>{/if}
        </li>
      {/each}
    </ul>
  </div>
</div>

<style>
  .stage { position: relative; padding-bottom: 96px; }
  .window { height: 400px; display: flex; flex-direction: column; }
  header { display: flex; align-items: center; gap: 16px; }
  .seg button { cursor: default; }
  .stats { display: flex; gap: 14px; padding: 10px 20px; border-bottom: 1px solid var(--border); font-size: 12.5px; white-space: nowrap; }
  .stats b { font-weight: 650; font-variant-numeric: tabular-nums; }
  ol { list-style: none; margin: 0; padding: 4px 20px; overflow: hidden; flex: 1; min-height: 0; }
  .row { display: grid; grid-template-columns: 42px 40px minmax(0, 1fr) auto 52px; column-gap: 10px; row-gap: 6px; align-items: center; padding: 11px 0; border-bottom: 1px solid var(--border); font-size: 13px; background: var(--panel); }
  .time { color: var(--muted); font-size: 12px; font-variant-numeric: tabular-nums; }
  .badge { justify-self: start; font-size: 9.5px; font-weight: 700; letter-spacing: .05em; color: var(--muted); border: 1px solid var(--border); border-radius: var(--pill); padding: 1px 6px; }
  .what { display: flex; gap: 10px; min-width: 0; overflow: hidden; white-space: nowrap; }
  .tool { font-family: var(--mono); font-size: 12.5px; }
  .arg { overflow: hidden; text-overflow: ellipsis; }
  .client { white-space: nowrap; }
  .ms { text-align: right; font-size: 12px; }
  .notes { grid-column: 3 / -1; display: flex; gap: 6px; flex-wrap: wrap; }
  .chip { padding: 0 9px; border: 1px solid var(--border); border-radius: var(--pill); font-size: 11.5px; }

  .keys { position: absolute; right: -18px; bottom: 0; width: 260px; padding: 14px 16px 10px; background: var(--panel); border: 1px solid var(--border); border-radius: 14px; box-shadow: var(--shadow); font-size: 13px; z-index: 1; }
  .keys ul { list-style: none; margin: 8px 0 0; padding: 0; }
  .keys li { display: flex; align-items: center; gap: 8px; height: 30px; }
  .keys .name { flex: 1; transition: color .3s; }
  .keys li.revoked .name { color: var(--muted); text-decoration: line-through; text-decoration-thickness: 1px; }
  .orb.off { background: var(--border); box-shadow: none; }
  button.small { padding: 1px 10px; font-size: 11.5px; cursor: default; }
  button.pressed { transform: scale(.92); background: var(--text); color: var(--bg); }
  .small { font-size: 11.5px; }

  @media (max-width: 760px) {
    .window { height: 400px; }
    .seg button:nth-child(n + 3) { display: none; }
    .stats .wide { display: none; }
    ol { padding: 4px 14px; }
    .row { grid-template-columns: 36px minmax(0, 1fr) auto; }
    .badge, .ms, .arg { display: none; }
    .notes { grid-column: 2 / -1; }
    .keys { right: 8px; width: min(240px, calc(100% - 16px)); }
  }
</style>
