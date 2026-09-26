import MarkdownIt from 'markdown-it'
import type { NoteSummary } from './api'

/**
 * markdown-it with [[wikilink]] support. Raw HTML stays disabled: notes may be written by agents,
 * so rendered markdown must never be able to inject markup or scripts.
 */
export function createRenderer(getNotes: () => NoteSummary[]) {
  const md = new MarkdownIt({ html: false, linkify: true, breaks: false })

  md.inline.ruler.before('link', 'wikilink', (state, silent) => {
    const { src, pos } = state
    if (src.charCodeAt(pos) !== 0x5b || src.charCodeAt(pos + 1) !== 0x5b) return false
    const end = src.indexOf(']]', pos + 2)
    if (end < 0) return false
    const inner = src.slice(pos + 2, end)
    if (!inner.trim() || inner.includes('\n') || inner.includes('[')) return false
    if (!silent) {
      const [targetPart, alias] = inner.split('|')
      const token = state.push('wikilink', '', 0)
      token.meta = { target: targetPart.split('#')[0].trim(), label: (alias ?? targetPart).trim() }
    }
    state.pos = end + 2
    return true
  })

  md.renderer.rules.wikilink = (tokens, idx) => {
    const { target, label } = tokens[idx].meta as { target: string; label: string }
    const note = getNotes().find(n => n.title.localeCompare(target, undefined, { sensitivity: 'accent' }) === 0)
    const esc = md.utils.escapeHtml
    return `<a href="#" class="wikilink${note ? '' : ' missing'}" data-note="${note?.id ?? ''}" data-title="${esc(target)}">${esc(label)}</a>`
  }

  // External links open in a new tab.
  const defaultLinkOpen = md.renderer.rules.link_open ?? ((tokens, idx, options, _env, self) => self.renderToken(tokens, idx, options))
  md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
    tokens[idx].attrSet('target', '_blank')
    tokens[idx].attrSet('rel', 'noopener noreferrer')
    return defaultLinkOpen(tokens, idx, options, env, self)
  }

  return (markdown: string) => md.render(markdown)
}
