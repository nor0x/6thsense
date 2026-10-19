<script lang="ts">
  import { fade, fly } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import Logo from '../../lib/components/Logo.svelte'
  import { inView, play, reducedMotion, segmentLength, stream, streamed, wait, type Segment } from '../motion'

  interface Call { tool: string; arg: string; result: string; notes: string[] }
  interface Chat { app: string; ask: string; call: Call; answer: Segment[]; code?: string; save?: Call }

  // The same knowledge, three different assistants: each one looks it up through MCP.
  const CHATS: Chat[] = [
    {
      app: 'Claude',
      ask: 'Draft a short update for the team about the Atlas beta.',
      call: { tool: 'search_knowledge', arg: 'Atlas beta status', result: '3 notes', notes: ['Atlas launch plan', 'Weekly sync 14 Oct', 'Sync architecture decision'] },
      answer: [
        { text: 'Atlas beta update', bold: true },
        { text: ' — We’re on track for the public beta on 12 November, with 500 testers on TestFlight. Design is frozen; the last open risk is offline sync on Android, which Maya’s team is fixing this week.' },
      ],
      save: { tool: 'remember', arg: 'Atlas beta update', result: 'saved', notes: [] },
    },
    {
      app: 'ChatGPT',
      ask: 'Plan my Saturday in Lisbon.',
      call: { tool: 'search_knowledge', arg: 'Lisbon plans', result: '3 notes', notes: ['Lisbon itinerary', 'Lisbon restaurants', 'Notes from Ana'] },
      answer: [
        { text: 'Start with custard tarts at ' }, { text: 'Manteigaria', bold: true }, { text: ', as Ana suggested. For lunch, ' },
        { text: 'Taberna da Rua das Flores', bold: true }, { text: ' takes no reservations, so arrive before noon. Your itinerary has the Gulbenkian in the afternoon, then seafood at ' },
        { text: 'Cervejaria Ramiro', bold: true }, { text: '.' },
      ],
    },
    {
      app: 'Cursor',
      ask: 'Add retries to the sync client, the way we usually do it.',
      call: { tool: 'read_note', arg: 'API style guide', result: '1 note', notes: ['API style guide'] },
      answer: [{ text: 'Following your style guide: exponential backoff, at most 3 attempts, and errors wrapped in SyncError.' }],
      code: "await retry(() => client.push(changes), {\n  attempts: 3,\n  backoff: 'exponential',\n})",
    },
  ]

  let index = $state(0)
  let asked = $state(false)
  let calling = $state<'none' | 'pending' | 'done'>('none')
  let chars = $state(0)
  let code = $state(false)
  let saving = $state<'none' | 'pending' | 'done'>('none')
  let active = $state(false)
  let manual = $state(false)

  const chat = $derived(CHATS[index])
  const answer = $derived(streamed(chat.answer, chars))

  function finished(i: number) {
    index = i
    asked = true
    calling = 'done'
    chars = segmentLength(CHATS[i].answer)
    code = true
    saving = CHATS[i].save ? 'done' : 'none'
  }
  if (reducedMotion) finished(0)

  async function run(i: number, signal: AbortSignal) {
    index = i
    asked = false; calling = 'none'; chars = 0; code = false; saving = 'none'
    await wait(700, signal)
    asked = true
    await wait(900, signal)
    calling = 'pending'
    await wait(1300, signal)
    calling = 'done'
    await wait(1100, signal)
    await stream(CHATS[i].answer, n => (chars = n), signal)
    if (CHATS[i].code) { await wait(250, signal); code = true }
    if (CHATS[i].save) {
      await wait(700, signal)
      saving = 'pending'
      await wait(900, signal)
      saving = 'done'
    }
    await wait(3200, signal)
  }

  async function scene(signal: AbortSignal) {
    for (let i = 0; i < CHATS.length; i++) await run(i, signal)
  }

  // Picking a tab plays that conversation once and stops the tour.
  let userRun: AbortController | null = null
  function choose(i: number) {
    manual = true
    userRun?.abort()
    if (reducedMotion) return finished(i)
    userRun = new AbortController()
    const signal = userRun.signal
    run(i, signal).then(() => finished(i)).catch(() => {})
  }

  $effect(() => { if (active && !manual && !reducedMotion) return play(scene) })
</script>

<div class="window" {@attach inView(v => (active = v))}>
  <header>
    <div class="seg" role="group" aria-label="AI assistant">
      {#each CHATS as c, i (c.app)}
        <button class:active={i === index} aria-pressed={i === index} onclick={() => choose(i)}>{c.app}</button>
      {/each}
    </div>
    <span class="spacer"></span>
    <span class="connected muted"><span class="orb"></span>SixthSense connected</span>
  </header>
  {#key index}
    <div class="convo" in:fade={{ duration: 300 }}>
      {#if asked}
        <div class="question" in:fly={{ y: 12, duration: 400, easing: cubicOut }}>{chat.ask}</div>
      {/if}
      {#if calling !== 'none'}
        {@render call(chat.call, calling)}
      {/if}
      {#if chars > 0}
        <p class="answer">{#each answer as s, i (i)}{#if 'text' in s}{#if s.bold}<strong>{s.text}</strong>{:else}{s.text}{/if}{/if}{/each}</p>
      {/if}
      {#if code && chat.code}
        <pre in:fly={{ y: 8, duration: 450, easing: cubicOut }}><code>{chat.code}</code></pre>
      {/if}
      {#if saving !== 'none' && chat.save}
        {@render call(chat.save, saving)}
      {/if}
    </div>
  {/key}
  <div class="bar"><span class="muted">Message {chat.app}…</span></div>
</div>

{#snippet call(c: Call, state: 'pending' | 'done')}
  <div class="call" in:fly={{ y: 8, duration: 400, easing: cubicOut }}>
    <div class="call-head">
      <Logo size={16} />
      <span class="tool">{c.tool}</span>
      <span class="arg muted">“{c.arg}”</span>
      <span class="spacer"></span>
      {#if state === 'pending'}
        <span class="state muted"><span class="orb pulse"></span>{c.tool === 'remember' ? 'Saving…' : 'Looking up…'}</span>
      {:else}
        <span class="state muted" in:fade={{ duration: 200 }}>{c.result}</span>
      {/if}
    </div>
    {#if state === 'done' && c.notes.length}
      <div class="chips">
        {#each c.notes as n, i (n)}<span class="chip" in:fly={{ y: 6, duration: 350, delay: i * 110, easing: cubicOut }}>{n}</span>{/each}
      </div>
    {/if}
  </div>
{/snippet}

<style>
  .window { height: 460px; display: flex; flex-direction: column; }
  header { display: flex; align-items: center; gap: 12px; padding-top: 10px; padding-bottom: 10px; }
  .seg button { font-size: 13px; padding: 5px 10px; }
  .spacer { flex: 1; }
  .connected { display: flex; align-items: center; gap: 7px; font-size: 12px; white-space: nowrap; }
  .convo { flex: 1; min-height: 0; overflow: hidden; padding: 18px 20px; display: flex; flex-direction: column; gap: 12px; }
  .question { align-self: flex-end; max-width: 85%; background: var(--panel-2); padding: 8px 14px; border-radius: 16px 16px 4px 16px; font-size: 14px; }
  .answer { margin: 0; font-size: 14.5px; line-height: 1.6; }

  /* A tool call, as an assistant shows it: what was asked of SixthSense, and which notes came back. */
  .call { align-self: flex-start; max-width: 100%; display: flex; flex-direction: column; gap: 8px; padding: 9px 12px; border: 1px solid var(--border); border-radius: var(--radius); background: var(--panel); box-shadow: var(--shadow-sm); font-size: 12.5px; }
  .call-head { display: flex; align-items: center; gap: 8px; min-width: 0; white-space: nowrap; }
  .tool { font-family: var(--mono); font-size: 12px; }
  .arg { overflow: hidden; text-overflow: ellipsis; min-width: 0; }
  .state { display: flex; align-items: center; gap: 6px; padding-left: 8px; }
  .pulse { animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }
  .chips { display: flex; flex-wrap: wrap; gap: 6px; }
  .chip { padding: 1px 10px; border: 1px solid var(--border); border-radius: var(--pill); font-size: 12px; }

  pre { margin: 0; padding: 12px 14px; background: var(--panel-2); border-radius: var(--radius); font-family: var(--mono); font-size: 12.5px; line-height: 1.55; overflow: hidden; }
  .bar { margin: 0 16px 14px; height: 40px; display: flex; align-items: center; padding: 0 16px; border: 1px solid var(--border); border-radius: 20px; font-size: 14px; }

  @media (max-width: 760px) {
    .window { height: 480px; }
    .connected { display: none; }
    .convo { padding: 14px; }
    .arg { display: none; }
  }
</style>
