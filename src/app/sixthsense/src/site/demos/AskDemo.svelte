<script lang="ts">
  import { fade, fly } from 'svelte/transition'
  import { cubicOut } from 'svelte/easing'
  import { inView, play, reducedMotion, segmentLength, stream, streamed, typeInto, wait, type Segment } from '../motion'

  interface Exchange { q: string; a: Segment[]; sources: { n: number; title: string; excerpt: string }[] }

  const EXCHANGES: Exchange[] = [
    {
      q: 'When is the Atlas beta, and what could delay it?',
      a: [
        { text: 'The public beta is planned for ' }, { text: '12 November', bold: true }, { text: ', going out to 500 people via TestFlight ' }, { cite: 1 },
        { text: '. The main risk is offline sync on Android, which was still the blocker in the last weekly sync ' }, { cite: 2 },
        { text: '. App Store review can take 3–5 days, so submit early ' }, { cite: 1 }, { text: '.' },
      ],
      sources: [
        { n: 1, title: 'Atlas launch plan', excerpt: 'Beta to 500 users via TestFlight — 12 Nov' },
        { n: 2, title: 'Weekly sync 14 Oct', excerpt: 'Android sync bug is still the blocker' },
      ],
    },
    {
      q: 'Where did we want to eat in Lisbon?',
      a: [
        { text: 'You saved three places: ' }, { text: 'Taberna da Rua das Flores', bold: true }, { text: ' for small plates (no reservations, so go early) ' }, { cite: 1 },
        { text: ', ' }, { text: 'Cervejaria Ramiro', bold: true }, { text: ' for seafood ' }, { cite: 1 },
        { text: ', and the custard tarts at ' }, { text: 'Manteigaria', bold: true }, { text: ' that Ana recommended ' }, { cite: 2 }, { text: '.' },
      ],
      sources: [
        { n: 1, title: 'Lisbon restaurants', excerpt: 'No reservations — arrive before 7' },
        { n: 2, title: 'Notes from Ana', excerpt: 'Manteigaria beats Belém, trust me' },
      ],
    },
  ]

  let index = $state(0)
  let input = $state('')
  let asked = $state<string | null>(null)
  let thinking = $state(false)
  let chars = $state(0)
  let showSources = $state(false)
  let pressed = $state(false)
  let lit = $state<number | null>(null)
  let active = $state(false)

  const ex = $derived(EXCHANGES[index])
  const answer = $derived(streamed(ex.a, chars))

  function finished(i: number) {
    index = i
    asked = EXCHANGES[i].q
    chars = segmentLength(EXCHANGES[i].a)
    showSources = true
  }
  if (reducedMotion) finished(0)

  async function scene(signal: AbortSignal) {
    for (let i = 0; i < EXCHANGES.length; i++) {
      index = i
      asked = null; chars = 0; showSources = false; thinking = false; lit = null; input = ''
      await wait(900, signal)
      await typeInto(EXCHANGES[i].q, s => (input = s), signal)
      await wait(350, signal)
      pressed = true
      await wait(160, signal)
      pressed = false
      asked = input
      input = ''
      thinking = true
      await wait(1300, signal)
      thinking = false
      await stream(EXCHANGES[i].a, n => (chars = n), signal)
      await wait(300, signal)
      showSources = true
      await wait(1400, signal)
      // Point at each citation in turn, as if checking it.
      for (const s of EXCHANGES[i].sources) { lit = s.n; await wait(1100, signal) }
      lit = null
      await wait(2200, signal)
    }
  }

  $effect(() => { if (active && !reducedMotion) return play(scene) })
</script>

<div class="window" {@attach inView(v => (active = v))}>
  <header><strong>Ask your knowledge</strong><span class="muted">this session only</span></header>
  <div class="convo">
    {#if asked}
      <div class="question" in:fly={{ y: 12, duration: 400, easing: cubicOut }}>{asked}</div>
    {/if}
    {#if thinking}
      <div class="thinking muted" transition:fade={{ duration: 200 }}>Searching your notes…</div>
    {/if}
    {#if asked && chars > 0}
      <div class="answer">
        <p>
          {#each answer as s, i (i)}
            {#if 'cite' in s}<span class="cite" class:lit={lit === s.cite} in:fade={{ duration: 200 }}>{s.cite}</span>{:else if s.bold}<strong>{s.text}</strong>{:else}{s.text}{/if}
          {/each}
        </p>
        {#if showSources}
          <div class="sources">
            {#each ex.sources as s, i (s.n)}
              <div class="source" class:lit={lit === s.n} in:fly={{ y: 8, duration: 450, delay: i * 120, easing: cubicOut }}>
                <span class="n">{s.n}</span>
                <span class="src-body"><span class="src-title">{s.title}</span><span class="src-excerpt muted">{s.excerpt}</span></span>
              </div>
            {/each}
          </div>
          <footer in:fade={{ duration: 300, delay: 300 }}><span class="muted">Local</span><span class="spacer"></span><span class="muted">Copy</span><span class="muted">Save as note</span></footer>
        {/if}
      </div>
    {/if}
  </div>
  <div class="bar">
    <div class="seg"><button class="active" tabindex="-1">Local</button><button tabindex="-1">Global</button></div>
    <div class="field" class:typing={!!input}>{#if input}{input}<span class="caret"></span>{:else}<span class="muted">Ask anything… (@ to pick files)</span>{/if}</div>
    <button class="primary" class:pressed tabindex="-1">Ask</button>
  </div>
</div>

<style>
  .window { height: 460px; display: flex; flex-direction: column; }
  header { display: flex; align-items: baseline; gap: 12px; }
  header .muted { font-size: 12.5px; }
  .convo { flex: 1; min-height: 0; overflow: hidden; padding: 18px 20px; display: flex; flex-direction: column; gap: 14px; }
  .question { align-self: flex-end; max-width: 85%; background: var(--panel-2); padding: 8px 14px; border-radius: 16px 16px 4px 16px; font-size: 14px; }
  .thinking { font-size: 13px; display: flex; align-items: center; gap: 8px; }
  .thinking::before { content: ''; width: 7px; height: 7px; border-radius: 50%; background: var(--glass); box-shadow: var(--glass-shadow); animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }
  .answer { display: flex; flex-direction: column; gap: 12px; }
  .answer p { margin: 0; font-size: 14.5px; line-height: 1.6; }
  /* Citations and sources as in the app: outlined pills, inverted when pointed at. */
  .cite { display: inline-grid; place-items: center; min-width: 17px; height: 17px; padding: 0 4px; margin: 0 1px; font-size: 10.5px; font-weight: 600; border-radius: var(--pill); border: 1px solid var(--text); vertical-align: 1px; line-height: 1; transition: background .2s, color .2s; }
  .cite.lit { background: var(--text); color: var(--bg); }
  .sources { display: grid; grid-template-columns: repeat(auto-fill, minmax(200px, 1fr)); gap: 8px; }
  .source { display: flex; gap: 10px; padding: 8px 12px; border: 1px solid var(--border); border-radius: var(--radius); background: var(--panel); box-shadow: var(--shadow-sm); min-width: 0; transition: box-shadow .25s, transform .25s, border-color .25s; }
  .source.lit { box-shadow: var(--shadow-md); transform: translateY(-2px); border-color: var(--text); }
  .n { flex-shrink: 0; width: 18px; height: 18px; display: grid; place-items: center; font-size: 10.5px; font-weight: 600; border-radius: 50%; border: 1px solid var(--text); }
  .src-body { display: flex; flex-direction: column; min-width: 0; }
  .src-title { font-size: 12px; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .src-excerpt { font-size: 11px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  footer { display: flex; gap: 16px; font-size: 12px; }
  .spacer { flex: 1; }

  .bar { display: flex; align-items: center; gap: 10px; padding: 12px 16px 14px; border-top: 1px solid var(--border); }
  .bar .seg { height: 36px; flex-shrink: 0; }
  .seg button { cursor: default; }
  .field { flex: 1; min-width: 0; height: 38px; display: flex; align-items: center; padding: 0 14px; border: 1px solid var(--border); border-radius: 19px; font-size: 14px; white-space: nowrap; overflow: hidden; transition: border-color .2s, box-shadow .2s; }
  .field.typing { border-color: var(--accent); box-shadow: 0 0 0 1px var(--accent); }
  .field .muted { overflow: hidden; text-overflow: ellipsis; }
  .caret { width: 1.5px; height: 17px; margin-left: 1px; background: var(--text); animation: blink 1s steps(1) infinite; }
  @keyframes blink { 50% { opacity: 0; } }
  .bar > button { height: 36px; padding: 0 18px; cursor: default; flex-shrink: 0; }
  .bar > button.pressed { transform: scale(.94); }

  @media (max-width: 760px) {
    .window { height: 470px; }
    .convo { padding: 14px; }
    .sources { grid-template-columns: minmax(0, 1fr); }
    .bar { padding: 10px; gap: 6px; }
    .bar .seg { display: none; }
  }
</style>
