<script lang="ts">
  import { tick } from 'svelte'
  import type { AnswerSource, NoteSummary } from '../api'
  import { app } from '../state.svelte'
  import { askState, answerToMarkdown, citedSources, titleFromQuestion, type AskMessage, type AskScopeItem } from '../ask.svelte'
  import { createRenderer } from '../markdown'

  const HEIGHT_KEY = 'sixthsense.askHeight'

  let prompt = $state('')
  let input: HTMLTextAreaElement | undefined = $state()
  let scroller: HTMLDivElement | undefined = $state()
  let height = $state(readHeight())
  // Phones: the placeholder must fit on one line beside the mode switch and the Ask button.
  const narrowQuery = typeof matchMedia !== 'undefined' ? matchMedia('(max-width: 760px)') : null
  let narrow = $state(narrowQuery?.matches ?? false)
  narrowQuery?.addEventListener('change', e => (narrow = e.matches))
  let resizing = false
  let expandedSources = $state(new Set<number>())

  // "@" mentions: pick notes / imported files to restrict the question to.
  let mention = $state<{ start: number; query: string } | null>(null)
  let mentionIndex = $state(0)
  const mentionItems = $derived.by(() => {
    if (!mention) return []
    const q = mention.query.toLowerCase()
    const taken = new Set(askState.scope.map(s => s.id))
    return app.notes
      .filter(n => !taken.has(n.id) && (n.title.toLowerCase().includes(q) || !!n.fileName?.toLowerCase().includes(q)))
      .sort((a, b) => Number(!!b.fileName) - Number(!!a.fileName)) // files first, otherwise most recent first
      .slice(0, 8)
  })

  function scopeItem(n: NoteSummary): AskScopeItem {
    return { id: n.id, title: n.title, fileName: n.fileName }
  }

  function fileKind(name?: string | null) {
    const ext = name?.split('.').pop()
    return ext && ext !== name ? ext.toUpperCase() : null
  }

  function updateMention() {
    if (!input) return
    const before = prompt.slice(0, input.selectionStart ?? prompt.length)
    const m = /(^|\s)@([^\s@]*)$/.exec(before)
    const next = m ? { start: before.length - m[2].length - 1, query: m[2] } : null
    if (next?.query !== mention?.query || next?.start !== mention?.start) mentionIndex = 0
    mention = next
  }

  async function pickMention(n: NoteSummary) {
    if (!mention || !input) return
    const caret = input.selectionStart ?? prompt.length
    const at = mention.start
    prompt = prompt.slice(0, at) + prompt.slice(caret)
    askState.addScope(scopeItem(n))
    mention = null
    await tick()
    input.focus()
    input.setSelectionRange(at, at)
    autosize()
  }

  // "Ask about this" elsewhere in the app → focus the prompt bar.
  $effect(() => {
    if (askState.focusRequest) tick().then(() => input?.focus())
  })

  /** Cited sources first; the rest of what was retrieved stays one click away. */
  function sourceGroups(m: AskMessage) {
    const cited = m.status === 'streaming' ? [] : citedSources(m)
    if (!cited.length) return { primary: m.sources, more: [] as AnswerSource[] }
    const citedNs = new Set(cited.map(s => s.n))
    return { primary: cited, more: m.sources.filter(s => !citedNs.has(s.n)) }
  }

  function toggleMore(id: number) {
    const next = new Set(expandedSources)
    next.has(id) ? next.delete(id) : next.add(id)
    expandedSources = next
  }

  const render = createRenderer(() => app.notes)

  function readHeight() {
    try { return Number(localStorage.getItem(HEIGHT_KEY)) || 360 } catch { return 360 }
  }

  /** Markdown → HTML, then [n] citations → clickable chips. */
  function renderAnswer(m: AskMessage) {
    const known = new Set(m.sources.map(s => s.n))
    return render(m.content).replace(/\[(\d+)\]/g, (match, n) =>
      known.has(Number(n)) ? `<button type="button" class="cite" data-n="${n}">${n}</button>` : match)
  }

  function openSource(s: AnswerSource | undefined) {
    if (!s) return
    if (s.noteId) app.openNote(s.noteId)
    else app.setView('topics')
  }

  function onAnswerClick(e: MouseEvent, m: AskMessage) {
    const target = e.target as HTMLElement
    const cite = target.closest('button.cite') as HTMLButtonElement | null
    if (cite) { openSource(m.sources.find(s => s.n === Number(cite.dataset.n))); return }
    const link = target.closest('a.wikilink') as HTMLAnchorElement | null
    if (link?.dataset.note) { e.preventDefault(); app.openNote(link.dataset.note) }
  }

  async function submit(e?: Event) {
    e?.preventDefault()
    const q = prompt.trim()
    if (!q || askState.busy) return
    prompt = ''
    autosize()
    await askState.send(q)
  }

  function onKey(e: KeyboardEvent) {
    if (mention && mentionItems.length) {
      if (e.key === 'ArrowDown') { e.preventDefault(); mentionIndex = (mentionIndex + 1) % mentionItems.length; return }
      if (e.key === 'ArrowUp') { e.preventDefault(); mentionIndex = (mentionIndex - 1 + mentionItems.length) % mentionItems.length; return }
      if (e.key === 'Enter' || e.key === 'Tab') { e.preventDefault(); pickMention(mentionItems[mentionIndex]); return }
    }
    if (mention && e.key === 'Escape') { mention = null; return }
    if (e.key === 'Backspace' && !prompt && askState.scope.length) { askState.removeScope(askState.scope[askState.scope.length - 1].id); return }
    if (e.key === 'Enter' && !e.shiftKey) submit(e)
    else if (e.key === 'Escape') { askState.open = false; input?.blur() }
  }

  function onWindowKey(e: KeyboardEvent) {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'j') {
      e.preventDefault()
      if (document.activeElement === input) askState.open = !askState.open
      else { input?.focus(); if (askState.messages.length) askState.open = true }
    }
  }

  function autosize() {
    if (!input) return
    input.style.height = 'auto'
    input.style.height = Math.min(input.scrollHeight + 2, 160) + 'px'
    input.style.overflowY = input.scrollHeight > 160 ? 'auto' : 'hidden'
  }

  async function saveAsNote(index: number) {
    const answer = askState.messages[index]
    const question = askState.messages[index - 1]?.content ?? 'Answer'
    await app.createNote(titleFromQuestion(question), answerToMarkdown(question, answer))
    app.notify('Saved the answer as a note')
  }

  async function copy(m: AskMessage) {
    try { await navigator.clipboard.writeText(m.content); app.notify('Copied') } catch { app.notify('Copy failed') }
  }

  // Keep the newest content in view while streaming.
  $effect(() => {
    const last = askState.messages[askState.messages.length - 1]
    void last?.content
    void askState.messages.length
    tick().then(() => scroller?.scrollTo({ top: scroller.scrollHeight }))
  })

  function startResize(e: PointerEvent) {
    resizing = true
    ;(e.target as HTMLElement).setPointerCapture(e.pointerId)
  }
  function onResize(e: PointerEvent) {
    if (!resizing) return
    const bottom = (e.currentTarget as HTMLElement).closest('.ask')!.getBoundingClientRect().bottom
    height = Math.min(Math.max(160, bottom - e.clientY - 64), window.innerHeight - 160)
  }
  function endResize() {
    resizing = false
    try { localStorage.setItem(HEIGHT_KEY, String(Math.round(height))) } catch { /* ignore */ }
  }
</script>

<svelte:window onkeydown={onWindowKey} />

<section class="ask" class:open={askState.open && askState.messages.length > 0}>
  {#if askState.open && askState.messages.length > 0}
    <div class="resizer" role="separator" aria-orientation="horizontal" onpointerdown={startResize} onpointermove={onResize} onpointerup={endResize}></div>
    <header>
      <strong>Ask your knowledge</strong>
      <span class="muted small count">{askState.messages.filter(m => m.role === 'user').length} question(s) · this session only</span>
      <span class="spacer"></span>
      <button class="ghost small" onclick={() => askState.clear()}>New<span class="wide"> conversation</span></button>
      <button class="ghost small" title="Collapse (Esc)" onclick={() => (askState.open = false)}>▾</button>
    </header>
    <div class="convo" bind:this={scroller} style:height="{height}px">
      {#each askState.messages as m, i (m.id)}
        {#if m.role === 'user'}
          <div class="question">
            {#if m.scope?.length}
              <div class="q-scope">{#each m.scope as s (s.id)}<button type="button" class="chip" onclick={() => app.openNote(s.id)}>@{s.fileName ?? s.title}</button>{/each}</div>
            {/if}
            {m.content}
          </div>
        {:else}
          <article class="answer" class:error={m.status === 'error'}>
            {#if m.status === 'streaming' && !m.content}
              <div class="muted thinking">{m.sources.length ? `Reading ${m.sources.length} sources…` : 'Searching your knowledge…'}</div>
            {:else}
              <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
              <div class="prose" onclick={e => onAnswerClick(e, m)}>{@html renderAnswer(m)}</div>
            {/if}

            {#if m.sources.length}
              {@const groups = sourceGroups(m)}
              <div class="sources">
                {#each [...groups.primary, ...(expandedSources.has(m.id) ? groups.more : [])] as s (s.n)}
                  <button class="source" class:extra={groups.more.includes(s)} onclick={() => openSource(s)} title={s.excerpt}>
                    <span class="n">{s.n}</span>
                    <span class="src-body">
                      <span class="src-title">{s.kind === 'topic' ? `Topic · ${s.title}` : s.headingPath?.replace(/ > /g, ' › ') ?? s.title}</span>
                      <span class="src-excerpt muted">{s.excerpt}</span>
                    </span>
                  </button>
                {/each}
              </div>
              {#if groups.more.length}
                <button class="ghost small more" onclick={() => toggleMore(m.id)}>
                  {expandedSources.has(m.id) ? 'Hide' : 'Show'} {groups.more.length} more retrieved source{groups.more.length === 1 ? '' : 's'}
                </button>
              {/if}
            {/if}

            <footer>
              <span class="muted small">
                {m.mode === 'Global' ? 'Global' : 'Local'}{m.query && m.query !== askState.messages[i - 1]?.content ? ` · searched “${m.query}”` : ''}
              </span>
              <span class="spacer"></span>
              {#if m.status === 'streaming'}
                <button class="ghost small" onclick={() => askState.stop()}>Stop</button>
              {:else if m.content}
                <button class="ghost small" onclick={() => copy(m)}>Copy</button>
                <button class="ghost small" onclick={() => saveAsNote(i)}>Save as note</button>
              {/if}
            </footer>
          </article>
        {/if}
      {/each}
    </div>
  {/if}

  {#if askState.scope.length}
    <div class="scope" aria-label="Asking about">
      <span class="muted small">Asking about</span>
      {#each askState.scope as s (s.id)}
        <span class="chip" title={s.title}>
          {#if fileKind(s.fileName)}<span class="kind">{fileKind(s.fileName)}</span>{/if}
          <button type="button" class="chip-label" onclick={() => app.openNote(s.id)}>{s.fileName ?? s.title}</button>
          <button type="button" class="chip-x" aria-label="Remove {s.title}" onclick={() => askState.removeScope(s.id)}>×</button>
        </span>
      {/each}
    </div>
  {/if}

  <form class="bar" onsubmit={submit}>
    {#if mention && mentionItems.length}
      <ul class="mentions" role="listbox" aria-label="Notes and files">
        {#each mentionItems as n, i (n.id)}
          <li role="option" aria-selected={i === mentionIndex}>
            <button type="button" class:active={i === mentionIndex} onmousedown={e => { e.preventDefault(); pickMention(n) }} onmouseenter={() => (mentionIndex = i)}>
              <span class="kind">{fileKind(n.fileName) ?? 'NOTE'}</span>
              <span class="m-title">{n.title}</span>
              {#if n.fileName && n.fileName !== n.title}<span class="muted small m-file">{n.fileName}</span>{/if}
            </button>
          </li>
        {/each}
      </ul>
    {/if}
    <div class="seg" role="group" aria-label="Retrieval mode">
      <button type="button" class:active={askState.mode === 'Local'} title="Specific questions: answers from the most relevant excerpts" onclick={() => askState.setMode('Local')}>Local</button>
      <button type="button" class:active={askState.mode === 'Global'} title="Broad questions: answers from topic summaries" onclick={() => askState.setMode('Global')}>Global</button>
    </div>
    <textarea
      bind:this={input}
      bind:value={prompt}
      rows="1"
      placeholder={askState.scope.length
        ? `Ask about ${askState.scope.length === 1 ? (askState.scope[0].fileName ?? askState.scope[0].title) : `${askState.scope.length} files`}…`
        : narrow ? (askState.messages.length ? 'Ask a follow-up…' : 'Ask anything…')
        : askState.messages.length ? 'Ask a follow-up… (@ to pick files)' : 'Ask your knowledge anything… (@ to pick files)'}
      onkeydown={onKey}
      oninput={() => { autosize(); updateMention() }}
      onclick={updateMention}
      onblur={() => (mention = null)}
      onfocus={() => { if (askState.messages.length) askState.open = true }}
    ></textarea>
    {#if !askState.open && askState.messages.length}
      <button type="button" class="ghost small" onclick={() => (askState.open = true)} title="Show conversation">▴ {askState.messages.length / 2 | 0}</button>
    {/if}
    {#if askState.busy}
      <button type="button" onclick={() => askState.stop()}>Stop</button>
    {:else}
      <button type="submit" class="primary" disabled={!prompt.trim()}>Ask</button>
    {/if}
    <kbd class="hint">Ctrl J</kbd>
  </form>
</section>

<style>
  /* Monochrome (see app.css): no tints — citations are outlined pills, active states underline. */
  .ask { border-top: 1px solid var(--border); background: var(--panel); display: flex; flex-direction: column; position: relative; flex-shrink: 0; }
  .ask.open { box-shadow: 0 -12px 32px rgb(0 0 0 / .08); }
  .resizer { position: absolute; top: -3px; left: 0; right: 0; height: 6px; cursor: row-resize; z-index: 2; }
  .resizer:hover { border-top: 1px dotted var(--text); }
  header { display: flex; align-items: center; gap: 10px; padding: 10px 20px; border-bottom: 1px solid var(--border); }
  header strong { letter-spacing: -.01em; }
  .spacer { flex: 1; }
  .small { font-size: 12px; }
  button.small { padding: 3px 10px; font-size: 12px; color: var(--muted); }
  button.small:hover { color: var(--text); }
  .convo { overflow: auto; padding: 16px 20px; display: flex; flex-direction: column; gap: 16px; }
  .question { align-self: flex-end; max-width: 80%; background: var(--panel-2); padding: 8px 14px; border-radius: 16px 16px 4px 16px; white-space: pre-wrap; }
  .answer { max-width: 920px; display: flex; flex-direction: column; gap: 10px; }
  .answer.error .prose { color: var(--muted); font-style: italic; }
  .thinking { font-size: 13px; display: flex; align-items: center; gap: 8px; }
  .thinking::before { content: ''; width: 7px; height: 7px; border-radius: 50%; background: var(--glass); box-shadow: var(--glass-shadow); animation: pulse 1.2s ease-in-out infinite; }
  @keyframes pulse { 50% { opacity: .35; transform: scale(.8); } }
  .answer .prose :global(p:last-child) { margin-bottom: 0; }
  .answer :global(button.cite) { display: inline-grid; place-items: center; min-width: 17px; height: 17px; padding: 0 4px; margin: 0 1px; font-size: 10.5px; font-weight: 600; border-radius: var(--pill); border: 1px solid var(--text); background: transparent; color: var(--text); box-shadow: none; vertical-align: 1px; cursor: pointer; }
  .answer :global(button.cite:hover) { background: var(--text); color: var(--bg); }
  .sources { display: grid; grid-template-columns: repeat(auto-fill, minmax(220px, 1fr)); gap: 8px; }
  .source { display: flex; gap: 10px; text-align: left; padding: 8px 12px; border-radius: var(--radius); min-width: 0; }
  .source.extra { opacity: .6; }
  .source.extra:hover { opacity: 1; }
  .more { align-self: flex-start; }
  .n { flex-shrink: 0; width: 18px; height: 18px; display: grid; place-items: center; font-size: 10.5px; font-weight: 600; border-radius: 50%; border: 1px solid var(--text); }
  .src-body { display: flex; flex-direction: column; min-width: 0; }
  .src-title { font-size: 12px; font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .src-excerpt { font-size: 11px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  footer { display: flex; align-items: center; gap: 4px; }
  .bar { display: flex; align-items: flex-end; gap: 10px; padding: 12px 20px; position: relative; }
  .question .q-scope { display: flex; flex-wrap: wrap; gap: 4px; margin-bottom: 4px; }
  .scope { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; padding: 10px 20px 0; }
  .chip { display: inline-flex; align-items: center; gap: 4px; max-width: 280px; padding: 1px 4px 1px 8px; border: 1px solid var(--text); border-radius: var(--pill); font-size: 12px; background: transparent; box-shadow: none; }
  .question .chip { padding: 0 8px; font-size: 11px; cursor: pointer; }
  .chip-label, .chip-x { border: 0; background: transparent; box-shadow: none; padding: 0 2px; font-size: 12px; color: var(--text); cursor: pointer; }
  .chip-label { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .chip-x { color: var(--muted); font-size: 14px; line-height: 1; }
  .chip-x:hover { color: var(--text); }
  .kind { flex-shrink: 0; font-size: 9.5px; font-weight: 600; letter-spacing: .04em; color: var(--muted); }
  .mentions { position: absolute; bottom: calc(100% - 6px); left: 20px; z-index: 5; list-style: none; margin: 0; padding: 4px; width: min(420px, calc(100% - 40px)); background: var(--panel); border: 1px solid var(--border); border-radius: var(--radius); box-shadow: 0 8px 24px rgb(0 0 0 / .12); }
  .mentions button { display: flex; align-items: center; gap: 8px; width: 100%; text-align: left; border: 0; box-shadow: none; background: transparent; padding: 6px 8px; border-radius: 6px; }
  .mentions button.active { background: var(--panel-2); }
  .mentions .kind { width: 34px; }
  .m-title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .m-file { margin-left: auto; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex-shrink: 1; }
  textarea { flex: 1; resize: none; min-height: 36px; max-height: 160px; line-height: 1.4; padding: 8px 14px; overflow-y: hidden; border-radius: 18px; }
  .seg { height: 36px; flex-shrink: 0; }
  .bar > button { height: 36px; }
  .hint { align-self: center; }
  @media (max-width: 700px) { .hint { display: none; } }

  @media (max-width: 760px) {
    .resizer, .count, .wide { display: none; }
    header { padding: 8px 12px; }
    .convo { padding: 12px; max-height: 55dvh; }
    .question { max-width: 90%; }
    .sources { grid-template-columns: minmax(0, 1fr); }
    .scope { padding: 8px 12px 0; }
    .chip { max-width: 100%; }
    .bar { gap: 6px; padding: 8px 10px max(8px, env(safe-area-inset-bottom)); }
    .mentions { left: 10px; width: calc(100% - 20px); }
    .seg button { padding: 4px 6px; }
    .bar > button { padding: 0 12px; }
    textarea { min-width: 0; padding: 7px 12px; }
  }
</style>
