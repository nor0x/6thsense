<script lang="ts">
  import { onMount } from 'svelte'
  import { EditorView, basicSetup } from 'codemirror'
  import { Compartment, EditorState, type Extension } from '@codemirror/state'
  import { markdown, markdownLanguage } from '@codemirror/lang-markdown'
  import { languages } from '@codemirror/language-data'
  import { autocompletion, type CompletionContext } from '@codemirror/autocomplete'
  import { HighlightStyle, LanguageDescription, syntaxHighlighting } from '@codemirror/language'
  import { yamlFrontmatter } from '@codemirror/lang-yaml'
  import { tags as t } from '@lezer/highlight'
  import { app } from '../state.svelte'

  /** fileName: edit a file rather than a note (no [[link]] completion); highlighted by its extension, markdown with YAML frontmatter. */
  let { value, onchange, fileName }: { value: string; onchange: (value: string) => void; fileName?: string } = $props()

  let host: HTMLDivElement
  let view: EditorView | undefined
  const language = new Compartment()

  function noteLanguage(): Extension {
    return [markdown({ base: markdownLanguage, codeLanguages: languages }), autocompletion({ override: [wikilinkCompletion] })]
  }

  /** Markdown files get YAML frontmatter support (SKILL.md); other files their language, loaded on demand. */
  async function fileLanguage(name: string): Promise<Extension> {
    if (/\.(md|markdown|mdx)$/i.test(name)) return yamlFrontmatter({ content: markdown({ base: markdownLanguage, codeLanguages: languages }) })
    const match = LanguageDescription.matchFilename(languages, name)
    try { return match ? await match.load() : [] } catch { return [] }
  }

  /** Suggest note titles after typing [[ */
  function wikilinkCompletion(ctx: CompletionContext) {
    const match = ctx.matchBefore(/\[\[[^\]\n]*/)
    if (!match) return null
    return {
      from: match.from + 2,
      options: app.notes.map(n => ({ label: n.title, apply: `${n.title}]]`, type: 'text' })),
      validFor: /^[^\]\n]*$/,
    }
  }

  const theme = EditorView.theme({
    '&': { height: '100%', fontSize: '14px', backgroundColor: 'transparent', color: 'var(--text)' },
    '.cm-scroller': { fontFamily: 'var(--mono)', lineHeight: '1.6' },
    '.cm-content': { padding: '16px 0', caretColor: 'var(--text)' },
    '.cm-cursor': { borderLeftColor: 'var(--text)' },
    '.cm-gutters': { display: 'none' },
    '.cm-activeLine': { backgroundColor: 'transparent' },
    '&.cm-focused': { outline: 'none' },
    '.cm-selectionBackground, &.cm-focused .cm-selectionBackground': { backgroundColor: 'var(--border) !important' },
    '.cm-matchingBracket, &.cm-focused .cm-matchingBracket': { backgroundColor: 'transparent', textDecoration: 'underline' },
    '.cm-selectionMatch': { backgroundColor: 'var(--panel-2)' },
    '.cm-tooltip': { backgroundColor: 'var(--panel)', border: '1px solid var(--border)', borderRadius: '12px', boxShadow: 'var(--shadow)', overflow: 'hidden' },
    '.cm-tooltip-autocomplete ul li': { padding: '3px 12px !important' },
    '.cm-tooltip-autocomplete ul li[aria-selected]': { backgroundColor: 'transparent', color: 'var(--text)', fontWeight: '600', textDecoration: 'underline' },
  })

  /** Monochrome markdown highlighting: structure through weight, style and shade, not colour. */
  const highlight = HighlightStyle.define([
    { tag: t.heading1, fontWeight: '700', fontSize: '1.25em' },
    { tag: t.heading2, fontWeight: '700', fontSize: '1.1em' },
    { tag: [t.heading3, t.heading4, t.heading5, t.heading6], fontWeight: '700' },
    { tag: t.strong, fontWeight: '700' },
    { tag: t.emphasis, fontStyle: 'italic' },
    { tag: t.strikethrough, textDecoration: 'line-through' },
    { tag: [t.link, t.url], textDecoration: 'underline', color: 'var(--muted)' },
    { tag: [t.processingInstruction, t.meta, t.contentSeparator, t.quote], color: 'var(--muted)' },
    { tag: t.monospace, color: 'var(--muted)' },
    { tag: [t.keyword, t.operator, t.comment], color: 'var(--muted)' },
    { tag: [t.string, t.number, t.bool, t.atom], fontStyle: 'italic' },
  ])

  onMount(() => {
    view = new EditorView({
      parent: host,
      state: EditorState.create({
        doc: value,
        extensions: [
          basicSetup,
          language.of(fileName ? [] : noteLanguage()),
          EditorView.lineWrapping,
          theme,
          syntaxHighlighting(highlight),
          EditorView.updateListener.of(u => { if (u.docChanged) onchange(u.state.doc.toString()) }),
        ],
      }),
    })
    if (fileName) fileLanguage(fileName).then(ext => view?.dispatch({ effects: language.reconfigure(ext) }))
    return () => view?.destroy()
  })

  // Replace the document when a different note is loaded (not while typing).
  $effect(() => {
    const next = value
    if (view && next !== view.state.doc.toString()) {
      view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: next } })
    }
  })
</script>

<div class="editor" bind:this={host}></div>

<style>
  .editor { height: 100%; overflow: hidden; }
  .editor :global(.cm-editor) { height: 100%; }
</style>
