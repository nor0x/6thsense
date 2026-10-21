<script lang="ts">
  import { onDestroy, onMount } from 'svelte'
  import { api, download, errorMessage, importSkills, skillFileText, type SkillDetail, type SkillSummary } from '../api'
  import { app, externalDragKind } from '../state.svelte'
  import Editor from '../components/Editor.svelte'

  const SKILL_MD = 'SKILL.md'
  const NAME_RE = /^[a-z0-9]+(-[a-z0-9]+)*$/
  const IMAGE_RE = /\.(png|jpe?g|gif|webp)$/i
  const POLL_MS = 10_000
  const TEMPLATE = '# Title\n\n## When to use\n\n## Steps\n\n1. \n'

  let skills = $state<SkillSummary[]>([])
  let loaded = $state(false)
  let search = $state('')
  let selected = $state<string | null>(null)
  let detail = $state<SkillDetail | null>(null)
  let creating = $state(false)

  // the open file
  let path = $state(SKILL_MD)
  let text = $state('')
  let saved = $state('')
  let error = $state<string | null>(null)
  let saving = $state(false)

  // new skill
  let newName = $state('')
  let newDescription = $state('')
  let newInstructions = $state(TEMPLATE)
  let newError = $state<string | null>(null)

  // add a file
  let adding = $state(false)
  let addPath = $state('')

  let dragging = $state(false)
  let importMenu = $state(false)
  let zipInput: HTMLInputElement
  let folderInput: HTMLInputElement
  let uploadInput: HTMLInputElement

  const file = $derived(detail?.files.find(f => f.path === path) ?? null)
  const dirty = $derived(!!file?.isText && text !== saved)
  const shown = $derived(search.trim()
    ? skills.filter(s => `${s.name} ${s.description}`.toLowerCase().includes(search.trim().toLowerCase()))
    : skills)
  const nameValid = $derived(newName.length <= 64 && NAME_RE.test(newName))
  const origin = location.origin

  onMount(async () => {
    await loadList()
    if (!selected && skills.length) await select(skills[0].name)
  })

  async function loadList() {
    try {
      skills = await api.skills()
      loaded = true
    } catch (e) {
      app.notify(`Couldn't load skills: ${errorMessage(e)}`)
    }
  }

  // Agents change skills too: pick up their edits while nothing is being edited here.
  const poll = setInterval(async () => {
    if (document.hidden || dirty || saving || creating) return
    try {
      const next = await api.skills()
      const before = skills.find(s => s.name === selected)?.version
      skills = next
      const now = next.find(s => s.name === selected)
      if (selected && !now) { selected = null; detail = null; if (next.length) await select(next[0].name) }
      else if (now && before !== now.version) await select(now.name, path)
    } catch { /* try again next tick */ }
  }, POLL_MS)
  onDestroy(() => clearInterval(poll))

  function discardChanges() {
    return !dirty || confirm(`Discard your changes to ${path}?`)
  }

  async function select(name: string, keepPath = SKILL_MD) {
    if (name !== selected && !discardChanges()) return
    creating = false
    adding = false
    try {
      const d = await api.skill(name)
      selected = name
      detail = d
      await open(d.files.some(f => f.path === keepPath) ? keepPath : SKILL_MD, d)
    } catch (e) {
      app.notify(`Couldn't open ${name}: ${errorMessage(e)}`)
    }
  }

  async function open(p: string, d = detail) {
    if (!d) return
    error = null
    path = p
    const f = d.files.find(x => x.path === p)
    if (p === SKILL_MD) text = saved = d.skillMd
    else if (f?.isText) {
      try { text = saved = await skillFileText(d.skill.name, p) }
      catch (e) { text = saved = ''; error = errorMessage(e) }
    } else text = saved = ''
  }

  async function openFile(p: string) {
    if (p !== path && discardChanges()) await open(p)
  }

  /** Shows a saved skill (it may have been renamed) and refreshes the list. */
  async function show(d: SkillDetail, p = path) {
    selected = d.skill.name
    detail = d
    await loadList()
    await open(d.files.some(f => f.path === p) ? p : SKILL_MD, d)
  }

  async function save() {
    if (!detail || !dirty || saving) return
    saving = true
    error = null
    try {
      const before = detail.skill.name
      const d = path === SKILL_MD
        ? await api.updateSkill(before, { skillMd: text })
        : await api.updateSkill(before, { files: [{ path, content: text }] })
      await show(d)
      app.notify(d.skill.name !== before ? `Renamed to ${d.skill.name}` : `Saved ${path}`)
    } catch (e) {
      error = errorMessage(e)
    } finally {
      saving = false
    }
  }

  async function removeSkill() {
    if (!detail || !confirm(`Delete the skill "${detail.skill.name}" and all its files? Copies agents already installed stay where they are.`)) return
    try {
      await api.deleteSkill(detail.skill.name)
      app.notify(`Deleted ${detail.skill.name}`)
      selected = null
      detail = null
      text = saved = ''
      await loadList()
      if (skills.length) await select(skills[0].name)
    } catch (e) {
      app.notify(`Couldn't delete: ${errorMessage(e)}`)
    }
  }

  async function removeFile() {
    if (!detail || path === SKILL_MD || !confirm(`Delete ${path}?`)) return
    try {
      text = saved
      await show(await api.updateSkill(detail.skill.name, { deleteFiles: [path] }), SKILL_MD)
    } catch (e) {
      error = errorMessage(e)
    }
  }

  // ---- add files
  async function createFile(e: SubmitEvent) {
    e.preventDefault()
    const p = addPath.trim().replace(/^\.?\//, '')
    if (!detail || !p || p.endsWith('/')) return
    if (detail.files.some(f => f.path === p)) { await openFile(p); adding = false; return }
    if (!discardChanges()) return
    try {
      await show(await api.updateSkill(detail.skill.name, { files: [{ path: p, content: '' }] }), p)
      adding = false
      addPath = ''
    } catch (err) {
      error = errorMessage(err)
    }
  }

  async function uploadFiles() {
    const files = Array.from(uploadInput.files ?? [])
    uploadInput.value = ''
    if (!detail || !files.length || !discardChanges()) return
    // A typed folder ("assets/") or full path ("assets/logo.png") says where the upload goes.
    const typed = addPath.trim().replace(/^\.?\//, '')
    const target = (f: File) => !typed ? f.name : typed.endsWith('/') ? typed + f.name : files.length === 1 ? typed : `${typed}/${f.name}`
    try {
      const uploads = await Promise.all(files.map(async f => ({ path: target(f), contentBase64: await base64(f) })))
      await show(await api.updateSkill(detail.skill.name, { files: uploads }), uploads[0].path)
      adding = false
      addPath = ''
    } catch (err) {
      error = errorMessage(err)
    }
  }

  function base64(f: File): Promise<string> {
    return new Promise((resolve, reject) => {
      const r = new FileReader()
      r.onload = () => resolve(String(r.result).split(',')[1] ?? '')
      r.onerror = () => reject(r.error)
      r.readAsDataURL(f)
    })
  }

  // ---- new skill
  function startNew() {
    if (!discardChanges()) return
    creating = true
    newError = null
  }

  function onNameInput() {
    newName = newName.toLowerCase().replace(/[\s_]+/g, '-').replace(/[^a-z0-9-]/g, '').replace(/-{2,}/g, '-').slice(0, 64)
  }

  async function create(e: SubmitEvent) {
    e.preventDefault()
    newError = null
    try {
      const d = await api.createSkill({ name: newName, description: newDescription.trim(), instructions: newInstructions })
      creating = false
      newName = ''
      newDescription = ''
      newInstructions = TEMPLATE
      await show(d, SKILL_MD)
      app.notify(`Created ${d.skill.name}`)
    } catch (err) {
      newError = errorMessage(err)
    }
  }

  // ---- import
  async function runImport(items: { file: File; path: string }[]) {
    if (!items.length) return
    try {
      let results = await importSkills(items)
      const taken = results.filter(r => r.error?.includes('already exists'))
      if (taken.length && confirm(`Replace ${taken.map(r => r.name).join(', ')} with the imported version${taken.length === 1 ? '' : 's'}?`))
        results = await importSkills(items, true)
      const ok = results.filter(r => !r.error)
      const failed = results.filter(r => r.error && !(r.error.includes('already exists') && taken.length))
      await loadList()
      if (ok[0]?.name) await select(ok[0].name)
      const parts = []
      if (ok.length) parts.push(`Imported ${ok.map(r => r.name).join(', ')}`)
      if (failed.length) parts.push(`Skipped ${failed.map(r => `${r.folder || r.name || 'SKILL.md'} (${r.error})`).join('; ')}`)
      app.notify(parts.join(' · ') || 'Nothing imported')
    } catch (e) {
      app.notify(`Import failed: ${errorMessage(e)}`)
    }
  }

  function pickedFiles(input: HTMLInputElement) {
    const files = Array.from(input.files ?? [])
    input.value = ''
    importMenu = false
    runImport(files.map(f => ({ file: f, path: f.webkitRelativePath || f.name })))
  }

  /** Files of a drop, with folders walked so each file keeps its path (a dropped skill folder stays a skill folder). */
  async function dropped(dt: DataTransfer) {
    // Entries must be taken synchronously, before the DataTransfer is cleared.
    const entries = Array.from(dt.items).map(i => i.webkitGetAsEntry?.()).filter((e): e is FileSystemEntry => !!e)
    if (!entries.length) return Array.from(dt.files).map(f => ({ file: f, path: f.name }))
    const out: { file: File; path: string }[] = []
    async function walk(entry: FileSystemEntry, prefix: string): Promise<void> {
      if (entry.isFile) {
        const f = await new Promise<File>((res, rej) => (entry as FileSystemFileEntry).file(res, rej))
        out.push({ file: f, path: prefix + entry.name })
      } else if (entry.isDirectory) {
        const reader = (entry as FileSystemDirectoryEntry).createReader()
        for (;;) {
          const batch = await new Promise<FileSystemEntry[]>((res, rej) => reader.readEntries(res, rej))
          if (!batch.length) break
          for (const child of batch) await walk(child, `${prefix}${entry.name}/`)
        }
      }
    }
    for (const e of entries) await walk(e, '')
    return out
  }

  let dragTimer: ReturnType<typeof setTimeout> | undefined
  function onDragOver(e: DragEvent) {
    if (externalDragKind(e) !== 'files') return
    e.preventDefault()
    e.stopPropagation()
    if (e.dataTransfer) e.dataTransfer.dropEffect = 'copy'
    dragging = true
    clearTimeout(dragTimer)
    dragTimer = setTimeout(() => (dragging = false), 150)
  }
  async function onDrop(e: DragEvent) {
    if (externalDragKind(e) !== 'files' || !e.dataTransfer) return
    e.preventDefault()
    e.stopPropagation()
    dragging = false
    await runImport(await dropped(e.dataTransfer))
  }

  async function downloadZip(name?: string) {
    try { await (name ? download(`/skills/${encodeURIComponent(name)}/download`, `${name}.zip`) : download('/export/skills', 'skills.zip')) }
    catch (e) { app.notify(`Download failed: ${errorMessage(e)}`) }
  }

  function onKey(e: KeyboardEvent) {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's' && dirty) { e.preventDefault(); save() }
  }

  async function copy(t: string) {
    try { await navigator.clipboard.writeText(t); app.notify('Copied') } catch { /* clipboard blocked */ }
  }

  // ---- formatting
  const size = (b: number) => (b < 1024 ? `${b} B` : b < 1048576 ? `${(b / 1024).toFixed(1)} KB` : `${(b / 1048576).toFixed(1)} MB`)
  function ago(iso: string) {
    const s = (Date.now() - new Date(iso).getTime()) / 1000
    if (s < 60) return 'just now'
    if (s < 3600) return `${Math.floor(s / 60)} min ago`
    if (s < 86400) return `${Math.floor(s / 3600)} h ago`
    if (s < 86400 * 30) return `${Math.floor(s / 86400)} d ago`
    return new Date(iso).toLocaleDateString()
  }
  const folder = (p: string) => (p.includes('/') ? p.slice(0, p.lastIndexOf('/') + 1) : '')
  const base = (p: string) => p.slice(p.lastIndexOf('/') + 1)
</script>

<svelte:window onkeydown={onKey} onbeforeunload={e => { if (dirty) e.preventDefault() }} />

{#snippet guide(compact: boolean)}
  <ol class="guide" class:compact>
    <li><b>Keep your skills here.</b> Create them, or import a skill folder or <code>.zip</code> (drop it anywhere on this page).</li>
    <li><b>Connect an agent</b> to <code>{origin}/mcp</code>{app.me?.mode === 'hosted' ? ' with an API key from Account' : ''}.</li>
    <li><b>Ask it:</b> <button class="ghost quote" onclick={() => copy('Install my SixthSense skills')} title="Copy">“Install my SixthSense skills”</button>. It calls <code>download_skills</code> and puts each skill in your skills folder, <code>.agents/skills/</code> in a project or <code>~/.agents/skills/</code> for all of them. If it doesn't know which one you use, it asks.</li>
  </ol>
{/snippet}

<section class="skills" class:has-selection={!!detail || creating} ondragovercapture={onDragOver} ondropcapture={onDrop} aria-label="Skills">
  <header>
    <h2>Skills</h2>
    {#if skills.length > 4}<input type="search" placeholder="Filter skills…" bind:value={search} />{/if}
    <div class="spacer"></div>
    <div class="menu-wrap">
      <button class="ghost small" onclick={() => (importMenu = !importMenu)} aria-expanded={importMenu}>Import…</button>
      {#if importMenu}
        <div class="menu" role="menu">
          <button class="ghost" role="menuitem" onclick={() => zipInput.click()}>.zip or SKILL.md files…</button>
          <button class="ghost" role="menuitem" onclick={() => folderInput.click()}>A skill folder…</button>
          <div class="muted hint">or drop folders and zips on this page</div>
        </div>
      {/if}
    </div>
    <button class="ghost small" onclick={() => downloadZip()} disabled={!skills.length} title="All skills as one zip, a folder per skill: unzip into ~/.agents/skills">Download all</button>
    <button class="primary small" onclick={startNew}>+ New skill</button>
    <input bind:this={zipInput} type="file" accept=".zip,.md" multiple hidden onchange={() => pickedFiles(zipInput)} />
    <input bind:this={folderInput} type="file" webkitdirectory multiple hidden onchange={() => pickedFiles(folderInput)} />
    <input bind:this={uploadInput} type="file" multiple hidden onchange={uploadFiles} />
  </header>

  {#if loaded && !skills.length && !creating}
    <div class="intro">
      <div class="intro-card">
        <h3>Your skills, in every agent</h3>
        <p class="muted">
          <a href="https://agentskills.io" target="_blank" rel="noreferrer">Agent Skills</a> are folders of instructions, scripts and
          resources that agents load when a task calls for them. Keep yours in SixthSense, and every agent you connect can install them.
        </p>
        {@render guide(false)}
        <div class="row">
          <button class="primary" onclick={startNew}>+ New skill</button>
          <button onclick={() => zipInput.click()}>Import .zip…</button>
          <button onclick={() => folderInput.click()}>Import folder…</button>
        </div>
      </div>
    </div>
  {:else}
    <div class="body">
      <aside class="list">
        {#each shown as s (s.name)}
          <button class="card ghost" class:selected={s.name === selected && !creating} onclick={() => select(s.name)}>
            <span class="name">{s.name}</span>
            <span class="desc muted">{s.description}</span>
            <span class="meta muted">{s.fileCount} file{s.fileCount === 1 ? '' : 's'} · {ago(s.updatedUtc)}</span>
          </button>
        {:else}
          {#if loaded}<p class="muted none">{search ? 'No skill matches.' : 'No skills yet.'}</p>{/if}
        {/each}
      </aside>

      <div class="detail">
        {#if creating}
          <form class="new" onsubmit={create}>
            <button type="button" class="ghost back" onclick={() => (creating = false)}>‹ Skills</button>
            <h3>New skill</h3>
            <label>
              <span>Name</span>
              <input bind:value={newName} oninput={onNameInput} placeholder="e.g. release-notes" maxlength="64" autocomplete="off" required />
              <small class="muted" class:bad={newName && !nameValid}>Lowercase letters, numbers and hyphens. It's the folder name agents install it under.</small>
            </label>
            <label>
              <span>Description</span>
              <textarea bind:value={newDescription} rows="3" maxlength="1024" required
                placeholder="What it does and when to use it, e.g. “Writes release notes from merged pull requests. Use when the user asks for a changelog.”"></textarea>
              <small class="muted">Agents decide from this when to load the skill. {newDescription.length}/1024</small>
            </label>
            <label class="grow">
              <span>Instructions</span>
              <textarea bind:value={newInstructions} rows="10" class="mono"></textarea>
              <small class="muted">Markdown. Scripts, references and assets can be added once the skill exists.</small>
            </label>
            {#if newError}<div class="error-box">{newError}</div>{/if}
            <div class="row">
              <button class="primary" type="submit" disabled={!nameValid || !newDescription.trim()}>Create skill</button>
              <button type="button" class="ghost" onclick={() => (creating = false)}>Cancel</button>
            </div>
          </form>
        {:else if detail}
          {@const s = detail.skill}
          <div class="head">
            <button class="ghost back" onclick={() => { if (discardChanges()) { detail = null; selected = null } }}>‹ Skills</button>
            <div class="title">
              <h3>{s.name}</h3>
              <p>{s.description || 'No description.'}</p>
              <div class="chips">
                {#if s.license}<span class="chip" title="License">{s.license}</span>{/if}
                {#if s.compatibility}<span class="chip" title="Compatibility">{s.compatibility}</span>{/if}
                {#if s.allowedTools}<span class="chip mono" title="Pre-approved tools (allowed-tools)">{s.allowedTools}</span>{/if}
                {#each Object.entries(s.metadata) as [k, v] (k)}<span class="chip" title="metadata">{k}: {v}</span>{/each}
                <span class="chip muted" title="Changes whenever a file changes">v {s.version.slice(0, 7)}</span>
              </div>
            </div>
            <div class="actions">
              <button class="ghost small" onclick={() => downloadZip(s.name)} title="This skill as a zip: unzip into your skills folder">Download .zip</button>
              <button class="ghost small" onclick={removeSkill}>Delete</button>
            </div>
          </div>

          <div class="workspace">
            <nav class="files" aria-label="Files">
              {#each detail.files as f (f.path)}
                <button class="ghost file" class:open={f.path === path} onclick={() => openFile(f.path)} title="{f.path} · {size(f.size)}">
                  <span class="label"><span class="muted">{folder(f.path)}</span>{base(f.path)}</span>
                  {#if f.path === path && dirty}<span class="orb" title="Unsaved changes"></span>{/if}
                </button>
              {/each}
              {#if adding}
                <form class="add" onsubmit={createFile}>
                  <!-- svelte-ignore a11y_autofocus -->
                  <input bind:value={addPath} placeholder="scripts/run.py" autofocus aria-label="Path of the new file" />
                  <div class="row">
                    <button class="small" type="submit" disabled={!addPath.trim() || addPath.trim().endsWith('/')}>Create</button>
                    <button class="small" type="button" onclick={() => uploadInput.click()} title="Upload into the folder typed above (or the skill's root)">Upload…</button>
                    <button class="ghost small" type="button" onclick={() => (adding = false)} aria-label="Cancel">✕</button>
                  </div>
                </form>
              {:else}
                <button class="ghost file add-btn muted" onclick={() => (adding = true)}>+ Add file</button>
              {/if}
            </nav>

            <div class="file-pane">
              <div class="file-bar">
                <span class="path">{path}</span>
                {#if file}<span class="muted small">{size(file.size)}</span>{/if}
                <div class="spacer"></div>
                {#if path !== SKILL_MD}<button class="ghost small" onclick={removeFile}>Delete file</button>{/if}
                {#if file && !file.isText}<a class="button ghost small" href={api.skillFileUrl(s.name, path, false)} download>Download</a>{/if}
                {#if file?.isText}<button class="primary small" onclick={save} disabled={!dirty || saving}>{saving ? 'Saving…' : dirty ? 'Save' : 'Saved'}</button>{/if}
              </div>
              {#if error}<div class="error-box">{error}</div>{/if}
              {#if path === SKILL_MD && !error}
                <div class="tip muted small">The frontmatter's <code>name</code> and <code>description</code> are what agents see first; changing the name renames the skill.</div>
              {/if}
              <div class="content">
                {#if file?.isText}
                  {#key `${s.name}/${path}`}<Editor value={text} onchange={v => (text = v)} fileName={path} />{/key}
                {:else if file && IMAGE_RE.test(path)}
                  <div class="binary"><img src={api.skillFileUrl(s.name, path)} alt={path} /></div>
                {:else if file}
                  <div class="binary muted">Binary file, {size(file.size)}. Agents receive it as base64 and decode it when they install the skill.</div>
                {/if}
              </div>
            </div>
          </div>

          <details class="how">
            <summary class="muted small">How agents get this skill</summary>
            {@render guide(true)}
          </details>
        {:else if loaded}
          <div class="pick muted">Pick a skill on the left.</div>
        {/if}
      </div>
    </div>
  {/if}

  {#if dragging}
    <div class="drop" aria-hidden="true">
      <div class="drop-card">
        <strong>Drop to import skills</strong>
        <span class="muted">Skill folders, a folder of skills, .zip files or SKILL.md</span>
      </div>
    </div>
  {/if}
</section>

<style>
  .skills { position: relative; height: 100%; display: flex; flex-direction: column; min-width: 0; }
  header { display: flex; align-items: center; gap: 8px; padding: 12px 20px; border-bottom: 1px solid var(--border); flex-wrap: wrap; }
  h2 { margin: 0 8px 0 0; font-size: 16px; letter-spacing: -.01em; }
  header input[type="search"] { width: 200px; padding: 4px 10px; font-size: 12px; }
  .spacer { flex: 1; }
  .small { font-size: 12px; padding: 4px 12px; }
  .mono { font-family: var(--mono); }
  code { font-family: var(--mono); font-size: 12px; }
  .row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }

  .menu-wrap { position: relative; }
  .menu { position: absolute; right: 0; top: calc(100% + 6px); z-index: 10; background: var(--panel); border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow); padding: 6px; display: flex; flex-direction: column; min-width: 220px; }
  .menu button { text-align: left; border-radius: 8px; font-size: 13px; }
  .menu .hint { font-size: 11.5px; padding: 6px 14px 4px; }

  .body { flex: 1; min-height: 0; display: flex; }
  .list { width: 280px; flex-shrink: 0; border-right: 1px solid var(--border); overflow: auto; padding: 8px; display: flex; flex-direction: column; gap: 2px; }
  .card { display: flex; flex-direction: column; align-items: stretch; gap: 2px; text-align: left; border-radius: 10px; padding: 9px 12px; }
  .card .name { font-family: var(--mono); font-size: 13px; font-weight: 600; display: flex; align-items: center; gap: 7px; }
  .card.selected { background: var(--panel-2); }
  .card.selected .name::before { content: ''; width: 7px; height: 7px; border-radius: 50%; background: var(--glass); box-shadow: var(--glass-shadow); flex-shrink: 0; }
  .card .desc { font-size: 12px; line-height: 1.4; display: -webkit-box; -webkit-line-clamp: 2; line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; }
  .card .meta { font-size: 11px; }
  .none { font-size: 13px; padding: 12px; }

  .detail { flex: 1; min-width: 0; display: flex; flex-direction: column; min-height: 0; }
  .head { display: flex; gap: 16px; align-items: flex-start; padding: 16px 20px 12px; border-bottom: 1px solid var(--border); }
  .title { flex: 1; min-width: 0; }
  .title h3 { margin: 0; font-family: var(--mono); font-size: 17px; letter-spacing: -.01em; overflow-wrap: anywhere; }
  .title p { margin: 4px 0 8px; font-size: 13.5px; line-height: 1.5; max-width: 760px; }
  .chips { display: flex; flex-wrap: wrap; gap: 4px 6px; }
  .chip { font-size: 11px; padding: 1px 9px; border: 1px solid var(--border); border-radius: var(--pill); max-width: 320px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .actions { display: flex; gap: 2px; flex-shrink: 0; }
  .back { display: none; }

  .workspace { flex: 1; min-height: 0; display: flex; }
  .files { width: 220px; flex-shrink: 0; border-right: 1px solid var(--border); overflow: auto; padding: 8px; display: flex; flex-direction: column; gap: 1px; }
  .file { display: flex; align-items: center; gap: 6px; text-align: left; font-family: var(--mono); font-size: 12px; padding: 5px 10px; border-radius: 8px; }
  .file .label { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .file.open { background: var(--panel-2); font-weight: 600; }
  .add-btn { font-family: inherit; margin-top: 6px; }
  .add { display: flex; flex-direction: column; gap: 6px; padding: 6px 2px; }
  .add input { font-family: var(--mono); font-size: 12px; padding: 5px 10px; }
  .add .small { padding: 3px 10px; }

  .file-pane { flex: 1; min-width: 0; display: flex; flex-direction: column; min-height: 0; }
  .file-bar { display: flex; align-items: center; gap: 10px; padding: 8px 16px; border-bottom: 1px solid var(--border); }
  .file-bar .path { font-family: var(--mono); font-size: 12.5px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .tip { padding: 8px 20px 0; }
  .content { flex: 1; min-height: 0; padding: 0 20px; }
  .binary { padding: 24px 0; font-size: 13px; }
  .binary img { max-width: 100%; max-height: 60vh; border: 1px solid var(--border); border-radius: 8px; }
  .error-box { margin: 10px 16px 0; padding: 10px 14px; border: 1px solid var(--text); border-radius: var(--radius); font-size: 12.5px; white-space: pre-wrap; }

  .how { border-top: 1px solid var(--border); padding: 8px 20px; }
  .how summary { cursor: pointer; }
  .guide { margin: 14px 0 6px; padding-left: 20px; display: flex; flex-direction: column; gap: 10px; font-size: 13px; line-height: 1.5; }
  .guide.compact { margin: 8px 0 4px; gap: 4px; font-size: 12.5px; }
  .quote { padding: 0 4px; font: inherit; font-style: italic; border-radius: 6px; }

  .new { padding: 20px; display: flex; flex-direction: column; gap: 14px; overflow: auto; max-width: 760px; width: 100%; }
  .new h3 { margin: 0; font-size: 16px; }
  .new label { display: flex; flex-direction: column; gap: 4px; }
  .new label > span { font-size: 12px; font-weight: 600; }
  .new input { font-family: var(--mono); }
  .new textarea { resize: vertical; line-height: 1.5; }
  .new textarea.mono { font-size: 13px; }
  .new small { font-size: 11.5px; }
  .new small.bad { color: var(--text); font-weight: 600; }
  .new .error-box { margin: 0; }

  .pick { margin: auto; font-size: 13px; }
  .intro { flex: 1; overflow: auto; display: flex; justify-content: center; align-items: flex-start; padding: 8vh 20px 24px; }
  .intro-card { max-width: 600px; display: flex; flex-direction: column; gap: 6px; }
  .intro-card h3 { margin: 0; font-size: 22px; letter-spacing: -.02em; }
  .intro-card p { margin: 6px 0 0; font-size: 14px; line-height: 1.55; }
  .intro-card a { color: var(--text); }
  .intro-card .row { margin-top: 10px; }

  .drop { position: absolute; inset: 8px; z-index: 30; pointer-events: none; border: 2px dashed var(--muted); border-radius: var(--radius); background: color-mix(in srgb, var(--bg) 55%, transparent); display: grid; place-items: center; }
  .drop-card { display: flex; flex-direction: column; align-items: center; gap: 6px; text-align: center; background: var(--panel); border: 1px solid var(--border); border-radius: var(--radius); box-shadow: var(--shadow); padding: 20px 28px; font-size: 13px; }
  .drop-card strong { font-size: 15px; }

  @media (max-width: 1100px) {
    .files { width: 180px; }
    .list { width: 240px; }
  }

  /* Phones: the list, then the skill on its own screen. */
  @media (max-width: 760px) {
    header { padding: 10px 12px; }
    header h2 { display: none; }
    .list { width: auto; flex: 1; border-right: 0; }
    .skills.has-selection .list { display: none; }
    .skills:not(.has-selection) .detail { display: none; }
    .back { display: inline-block; align-self: flex-start; padding: 2px 8px; margin: 0 0 4px -8px; }
    .head { flex-direction: column; gap: 6px; padding: 10px 12px; }
    .workspace { flex-direction: column; }
    .files { width: auto; flex-direction: row; flex-wrap: wrap; border-right: 0; border-bottom: 1px solid var(--border); max-height: 120px; }
    .content { padding: 0 12px; min-height: 50vh; }
    .new { padding: 12px; }
  }
</style>
