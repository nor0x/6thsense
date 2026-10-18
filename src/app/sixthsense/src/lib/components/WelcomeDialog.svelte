<script lang="ts">
  import { fade } from 'svelte/transition'
  import { app } from '../state.svelte'
  import Logo from './Logo.svelte'
  import organizeLight from '../../assets/welcome/organize-light.webp'
  import organizeDark from '../../assets/welcome/organize-dark.webp'
  import topicsLight from '../../assets/welcome/topics-light.webp'
  import topicsDark from '../../assets/welcome/topics-dark.webp'
  import askLight from '../../assets/welcome/ask-light.webm'
  import askDark from '../../assets/welcome/ask-dark.webm'
  import askPosterLight from '../../assets/welcome/ask-poster-light.webp'
  import askPosterDark from '../../assets/welcome/ask-poster-dark.webp'
  import connectLight from '../../assets/welcome/connect-light.webp'
  import connectDark from '../../assets/welcome/connect-dark.webp'
  import activityLight from '../../assets/welcome/activity-light.webp'
  import activityDark from '../../assets/welcome/activity-dark.webp'

  type Themed = { light: string; dark: string }
  interface Step {
    id: string
    title: string
    body: string[]
    image?: Themed
    video?: { src: Themed; poster: Themed }
    alt: string
  }

  const hosted = $derived(app.me?.mode === 'hosted')
  const mcpUrl = `${location.origin}/mcp`
  const mcpCommand = `claude mcp add --transport http sixthsense ${mcpUrl}`

  // Screenshots and the recording come from the real app with sample knowledge, in both themes.
  const steps = $derived<Step[]>([
    {
      id: 'welcome',
      title: 'Welcome to SixthSense',
      body: [
        'SixthSense is a private home for what you know: notes, documents, photos and the decisions behind them.',
        'The AI assistants you already use, like Claude, ChatGPT or Cursor, can look things up in it. So you stop re-explaining your projects, preferences and history in every chat, and when you switch tools, your knowledge comes with you.',
      ],
      alt: 'Your notes and files flow into SixthSense, which AI assistants can then draw on.',
    },
    {
      id: 'organize',
      title: 'Bring in anything',
      body: [
        'Write notes, or drop files anywhere in the app: PDFs, Word, slides, spreadsheets, even a photo of a whiteboard.',
        'SixthSense reads them, makes them searchable and files them into topics by itself. No folders to keep tidy, though you can still pin a note wherever you like.',
      ],
      image: { light: organizeLight, dark: organizeDark },
      alt: 'The Explorer: notes grouped into topics such as Work and Project Atlas, with a note open next to it showing the people and things it mentions.',
    },
    {
      id: 'topics',
      title: 'See what you know',
      body: [
        'Topics group related notes and reshape themselves as your knowledge grows.',
        'Zoom through them in Topics, follow how people, projects and places connect in Graph, or lay notes out by hand on the Canvas.',
      ],
      image: { light: topicsLight, dark: topicsDark },
      alt: 'The Topics view: nested coloured circles for Work, Travel, Home & Health and Reading.',
    },
    {
      id: 'ask',
      title: 'Ask, and check the sources',
      body: [
        'Ask a question in plain words. The answer is written from your own notes, with numbered sources you can open to see exactly where it came from.',
        'Press Ctrl J anywhere to ask, or @ to point it at specific files.',
      ],
      video: { src: { light: askLight, dark: askDark }, poster: { light: askPosterLight, dark: askPosterDark } },
      alt: 'A question about a project launch is typed into the Ask bar; the answer streams in with numbered sources linking to the notes it used.',
    },
    {
      id: 'connect',
      title: 'Use it from any AI tool',
      body: hosted
        ? [
            'Under Account, create a key for each app and paste the snippet into Claude, Cursor or any other app that speaks MCP, the open standard for connecting AI tools to your data.',
            'Your assistant can then search your knowledge, and save new notes, while you work with it.',
          ]
        : [
            'Connect Claude, Cursor or any other app that speaks MCP, the open standard for connecting AI tools to your data.',
            'Your assistant can then search your knowledge, and save new notes, while you work with it.',
          ],
      image: hosted ? { light: connectLight, dark: connectDark } : undefined,
      alt: 'The Account panel: one API key per app, and the MCP configuration to copy into an AI tool.',
    },
    {
      id: 'control',
      title: 'Private, and yours to keep',
      body: [
        hosted
          ? 'Only apps you have given a key can reach your knowledge, and you can revoke a key at any time.'
          : 'Everything stays in one file on this computer. Copy it, back it up or move it like any other file.',
        'Activity shows every lookup an assistant made and everything SixthSense sent to an AI model. Export all of it as Markdown whenever you want.',
      ],
      image: { light: activityLight, dark: activityDark },
      alt: 'The Activity log: searches and notes read by Claude Code, Claude Desktop and Cursor, and the AI model calls SixthSense made.',
    },
  ])

  let index = $state(0)
  const step = $derived(steps[index])
  const last = $derived(index === steps.length - 1)
  const snippet = $derived(step.id === 'connect' && !hosted)
  const theme = $derived(app.resolvedTheme)
  const reducedMotion = typeof matchMedia !== 'undefined' && matchMedia('(prefers-reduced-motion: reduce)').matches
  let panel: HTMLDivElement | undefined = $state()

  $effect(() => { panel?.focus() })

  function go(i: number) { index = Math.max(0, Math.min(steps.length - 1, i)) }

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Escape') app.closeWelcome()
    else if (e.key === 'ArrowRight') go(index + 1)
    else if (e.key === 'ArrowLeft') go(index - 1)
  }

  async function copy(text: string) {
    try { await navigator.clipboard.writeText(text); app.notify('Copied') } catch { /* clipboard blocked */ }
  }
</script>

<svelte:window onkeydown={onKey} />

<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div class="backdrop" onclick={() => app.closeWelcome()} transition:fade={{ duration: 120 }}>
  <div class="panel" bind:this={panel} onclick={e => e.stopPropagation()} role="dialog" aria-modal="true" aria-labelledby="welcome-title" tabindex="-1">
    <!-- The local-mode MCP snippet has buttons, so it can't be one image to assistive tech. -->
    <div class="media" role={snippet ? undefined : 'img'} aria-label={snippet ? undefined : step.alt}>
      {#key `${step.id}-${theme}`}
        <div class="frame" in:fade={{ duration: 180 }}>
          {#if step.id === 'welcome'}
            <div class="hero">
              <ul class="side">
                <li><span class="glyph">✎</span>Notes</li>
                <li><span class="glyph">▤</span>Documents</li>
                <li><span class="glyph">◫</span>Photos &amp; scans</li>
              </ul>
              <div class="flow" aria-hidden="true"><span class="orb"></span></div>
              <div class="core">
                <Logo size={64} />
                <strong>SixthSense</strong>
                <span class="muted">private to you</span>
              </div>
              <div class="flow" aria-hidden="true"><span class="orb"></span></div>
              <ul class="side">
                <li>Claude</li>
                <li>ChatGPT</li>
                <li>Cursor</li>
                <li class="muted">your agents…</li>
              </ul>
            </div>
          {:else if step.video}
            <!-- svelte-ignore a11y_media_has_caption -->
            <video src={step.video.src[theme]} poster={step.video.poster[theme]} autoplay={!reducedMotion} controls={reducedMotion} muted loop playsinline></video>
          {:else if step.image}
            <img src={step.image[theme]} alt="" />
          {:else}
            <div class="snippet">
              <span class="muted">Claude Code</span>
              <div class="cmd"><code>{mcpCommand}</code><button onclick={() => copy(mcpCommand)}>Copy</button></div>
              <span class="muted">Claude Desktop, Cursor and other MCP apps: add a server with this URL</span>
              <div class="cmd"><code>{mcpUrl}</code><button onclick={() => copy(mcpUrl)}>Copy</button></div>
            </div>
          {/if}
        </div>
      {/key}
    </div>

    <div class="text">
      {#if index === 0}<div class="tagline muted">Your knowledge. Any model.</div>{/if}
      <h2 id="welcome-title">{step.title}</h2>
      {#each step.body as p, i (i)}<p>{p}</p>{/each}
    </div>

    <footer>
      <div class="dots" role="tablist" aria-label="Steps">
        {#each steps as s, i (s.id)}
          <button class="dot" class:on={i === index} role="tab" aria-selected={i === index} aria-label="{i + 1}. {s.title}" onclick={() => go(i)}></button>
        {/each}
      </div>
      <div class="actions">
        {#if index > 0}
          <button class="ghost" onclick={() => go(index - 1)}>Back</button>
        {:else}
          <button class="ghost" onclick={() => app.closeWelcome()}>Skip</button>
        {/if}
        {#if last}
          <button class="primary" onclick={() => app.closeWelcome()}>Get started</button>
        {:else}
          <button class="primary" onclick={() => go(index + 1)}>{index === 0 ? 'Show me around' : 'Next'}</button>
        {/if}
      </div>
    </footer>
  </div>
</div>

<style>
  .backdrop { position: fixed; inset: 0; background: rgb(0 0 0 / .35); backdrop-filter: blur(2px); display: flex; justify-content: center; align-items: flex-start; padding: 6vh 16px 16px; z-index: 55; }
  .panel { width: min(720px, 100%); max-height: 88vh; overflow: auto; background: var(--panel); border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow); padding: 12px; display: flex; flex-direction: column; outline: none; }

  .media { aspect-ratio: 16 / 10; border-radius: 8px; overflow: hidden; background: var(--panel-2); border: 1px solid var(--border); flex-shrink: 0; display: grid; }
  .frame { grid-area: 1 / 1; min-width: 0; min-height: 0; display: grid; }
  .media img, .media video { width: 100%; height: 100%; object-fit: cover; object-position: top left; display: block; }

  .hero { display: flex; align-items: center; justify-content: center; gap: 4%; padding: 0 6%; }
  .side { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 8px; font-size: 13px; }
  .side li { display: flex; align-items: center; gap: 8px; padding: 6px 12px; background: var(--panel); border: 1px solid var(--border); border-radius: var(--pill); box-shadow: var(--shadow-sm); white-space: nowrap; }
  .side li.muted { background: transparent; border-style: dashed; box-shadow: none; }
  .glyph { width: 14px; text-align: center; color: var(--muted); }
  .core { display: flex; flex-direction: column; align-items: center; gap: 6px; padding: 20px 22px 14px; background: var(--panel); border: 1px solid var(--border); border-radius: 20px; box-shadow: var(--shadow-md); }
  .core strong { font-size: 15px; letter-spacing: -.01em; }
  .core .muted { font-size: 12px; }
  .flow { position: relative; flex: 1; max-width: 72px; min-width: 24px; height: 2px; background: var(--border); border-radius: 1px; }
  .flow .orb { position: absolute; top: -3px; left: 0; width: 8px; height: 8px; animation: travel 2.4s ease-in-out infinite; }
  .flow:last-of-type .orb { animation-delay: 1.2s; }
  @keyframes travel { 0% { left: 0; opacity: 0; } 15%, 85% { opacity: 1; } 100% { left: calc(100% - 8px); opacity: 0; } }
  @media (prefers-reduced-motion: reduce) { .flow .orb { animation: none; left: calc(50% - 4px); } }

  .snippet { align-self: center; justify-self: center; width: min(88%, 560px); display: flex; flex-direction: column; gap: 6px; font-size: 12px; }
  .cmd { display: flex; align-items: center; gap: 10px; padding: 10px 10px 10px 14px; margin-bottom: 12px; background: var(--panel); border: 1px solid var(--border); border-radius: 8px; box-shadow: var(--shadow-sm); }
  .cmd code { flex: 1; min-width: 0; font-family: var(--mono); font-size: 12px; overflow-wrap: anywhere; }
  .cmd button { padding: 2px 12px; font-size: 12px; flex-shrink: 0; }

  /* Room for the longest step, so the buttons don't jump while paging. */
  .text { padding: 18px 10px 4px; min-height: 206px; }
  .tagline { font-size: 12px; text-transform: uppercase; letter-spacing: .08em; margin-bottom: 4px; }
  h2 { font-size: 20px; letter-spacing: -.015em; margin: 0 0 8px; line-height: 1.25; }
  .text p { margin: 0 0 8px; line-height: 1.55; max-width: 62ch; }

  footer { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 10px 10px 6px; }
  .dots { display: flex; gap: 2px; }
  .dot { width: 22px; height: 22px; padding: 0; border: none; background: transparent; box-shadow: none; display: grid; place-items: center; }
  .dot::before { content: ''; width: 7px; height: 7px; border-radius: 50%; background: var(--border); transition: background .15s; }
  .dot:hover { box-shadow: none; }
  .dot:hover::before { background: var(--muted); }
  .dot.on::before { background: var(--glass); box-shadow: var(--glass-shadow); }
  .actions { display: flex; gap: 6px; }
  .actions button { white-space: nowrap; }

  @media (max-width: 760px) {
    .backdrop { padding: max(8px, env(safe-area-inset-top)) 8px max(8px, env(safe-area-inset-bottom)); }
    .panel { max-height: 100%; padding: 8px; }
    .media { aspect-ratio: 4 / 3; }
    .hero { gap: 6px; padding: 0 8px; }
    .side { font-size: 11px; gap: 6px; }
    .side li { padding: 3px 8px; }
    .glyph { display: none; }
    .core { padding: 12px 10px 8px; border-radius: 14px; gap: 4px; }
    .core :global(.logo) { height: 40px !important; }
    .core strong { font-size: 13px; }
    .core .muted { font-size: 10.5px; }
    .flow { min-width: 10px; }
    .text { padding: 14px 6px 2px; min-height: 0; }
    h2 { font-size: 18px; }
    footer { padding: 8px 4px 4px; }
    .dot { width: 16px; }
  }
</style>
