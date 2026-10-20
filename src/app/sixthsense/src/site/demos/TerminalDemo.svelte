<script lang="ts">
  import { fade } from 'svelte/transition'
  import { inView, play, reducedMotion, typeInto, wait } from '../motion'
  import { userOs } from '../downloads.svelte'

  // The command-line app: run SixthSense on your own computer, then hand it to an agent over MCP.
  type Shell = 'unix' | 'windows'
  interface Line { cmd?: string; out?: string; dim?: boolean }

  const SCRIPTS: Record<Shell, { prompt: string; lines: Line[] }> = {
    unix: {
      prompt: '~ %',
      lines: [
        { cmd: 'sixthsense serve knowledge.db' },
        { out: 'SixthSense is serving /Users/you/knowledge.db at http://127.0.0.1:7070 (MCP: http://127.0.0.1:7070/mcp)' },
        { out: 'Opened http://127.0.0.1:7070 in your browser', dim: true },
        { cmd: 'claude mcp add sixthsense -- sixthsense mcp ~/knowledge.db' },
        { out: 'Added stdio MCP server sixthsense with command: sixthsense mcp /Users/you/knowledge.db to local config' },
      ],
    },
    windows: {
      prompt: 'PS C:\\Users\\you>',
      lines: [
        { cmd: '.\\sixthsense.exe serve knowledge.db' },
        { out: 'SixthSense is serving C:\\Users\\you\\knowledge.db at http://127.0.0.1:7070 (MCP: http://127.0.0.1:7070/mcp)' },
        { out: 'Opened http://127.0.0.1:7070 in your browser', dim: true },
        { cmd: 'claude mcp add sixthsense -- C:\\tools\\sixthsense.exe mcp C:\\Users\\you\\knowledge.db' },
        { out: 'Added stdio MCP server sixthsense with command: C:\\tools\\sixthsense.exe mcp C:\\Users\\you\\knowledge.db to local config' },
      ],
    },
  }

  let shell = $state<Shell>(userOs === 'windows' ? 'windows' : 'unix')
  let shown = $state<Line[]>([])
  let typing = $state('')
  let active = $state(false)

  const script = $derived(SCRIPTS[shell])

  function finished() {
    shown = SCRIPTS[shell].lines
    typing = ''
  }
  if (reducedMotion) finished()

  async function scene(signal: AbortSignal) {
    shown = []
    typing = ''
    await wait(800, signal)
    for (const line of SCRIPTS[shell].lines) {
      if (line.cmd) {
        await typeInto(line.cmd, s => (typing = s), signal, 30)
        await wait(450, signal)
        typing = ''
        shown.push(line)
        await wait(700, signal)
      } else {
        shown.push(line)
        await wait(500, signal)
      }
    }
    await wait(4500, signal)
  }

  function pick(s: Shell) {
    shell = s
    if (reducedMotion) finished()
  }

  // Reading the shell here (the scene reads it untracked) starts it over when another shell is picked.
  $effect(() => {
    void shell
    if (active && !reducedMotion) return play(scene)
  })
</script>

<div class="term" {@attach inView(v => (active = v))}>
  <header>
    <span class="lights" aria-hidden="true"><i></i><i></i><i></i></span>
    <div class="seg" role="group" aria-label="Shell">
      <button class:active={shell === 'unix'} aria-pressed={shell === 'unix'} onclick={() => pick('unix')}>Mac &amp; Linux</button>
      <button class:active={shell === 'windows'} aria-pressed={shell === 'windows'} onclick={() => pick('windows')}>Windows</button>
    </div>
  </header>
  <div class="screen" aria-live="off">
    {#each shown as l, i (i)}
      {#if l.cmd}
        <div class="line"><span class="prompt">{script.prompt}</span> {l.cmd}</div>
      {:else}
        <div class="line out" class:dim={l.dim} in:fade={{ duration: 200 }}>{l.out}</div>
      {/if}
    {/each}
    <div class="line"><span class="prompt">{script.prompt}</span> {typing}<span class="caret"></span></div>
  </div>
</div>

<style>
  .term { height: 380px; display: flex; flex-direction: column; overflow: hidden; background: var(--panel); border: 1px solid var(--border); border-radius: 16px; box-shadow: var(--shadow); }
  header { display: flex; align-items: center; gap: 14px; height: 44px; padding: 0 14px; border-bottom: 1px solid var(--border); background: var(--panel-2); }
  .lights { display: flex; gap: 7px; }
  .lights i { width: 11px; height: 11px; border-radius: 50%; background: color-mix(in oklab, var(--muted) 45%, var(--panel-2)); }
  .seg { margin-left: auto; }
  .seg button { font-size: 12.5px; padding: 4px 10px; }
  .screen { flex: 1; padding: 16px 18px; font-family: var(--mono); font-size: 12.5px; line-height: 1.65; overflow: hidden; display: flex; flex-direction: column; gap: 4px; }
  .line { white-space: pre-wrap; overflow-wrap: anywhere; }
  .line + .line:has(.prompt) { margin-top: 10px; }
  .prompt { color: var(--accent); }
  .out { color: var(--muted); }
  .out:not(.dim) { color: color-mix(in oklab, var(--text) 75%, var(--bg)); }
  .caret { display: inline-block; width: 7px; height: 1.15em; vertical-align: -3px; background: var(--text); opacity: .75; animation: blink 1s steps(1) infinite; }
  @keyframes blink { 50% { opacity: 0; } }
  @media (prefers-reduced-motion: reduce) { .caret { animation: none; } }
  @media (max-width: 760px) { .term { height: 420px; } .screen { font-size: 11.5px; padding: 14px; } }
</style>
