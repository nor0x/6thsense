import { ask as askApi, type AnswerSource, type AskMode, type Guid } from './api'
import { app } from './state.svelte'

/** A note or imported file a question is restricted to. */
export interface AskScopeItem { id: Guid; title: string; fileName?: string | null }

export interface AskMessage {
  id: number
  role: 'user' | 'assistant'
  content: string
  sources: AnswerSource[]
  mode: AskMode
  status: 'streaming' | 'done' | 'error'
  /** The standalone query the server actually searched with (differs for follow-ups). */
  query?: string
  /** Notes / files the question was restricted to. */
  scope?: AskScopeItem[]
}

const MODE_KEY = 'sixthsense.askMode'

/** Session-only conversation with the knowledge base (never stored in the knowledge file). */
class AskState {
  messages = $state<AskMessage[]>([])
  mode = $state<AskMode>(readMode())
  open = $state(false)
  /** Notes / files the next questions are restricted to; kept for follow-ups until removed. */
  scope = $state<AskScopeItem[]>([])
  /** Bumped to ask the prompt bar to take focus (e.g. from "Ask about this"). */
  focusRequest = $state(0)
  busy = $derived(this.messages.some(m => m.status === 'streaming'))

  private controller: AbortController | null = null
  private nextId = 1

  addScope(item: AskScopeItem) {
    if (!this.scope.some(s => s.id === item.id)) this.scope.push(item)
  }

  removeScope(id: Guid) {
    this.scope = this.scope.filter(s => s.id !== id)
  }

  /** Restrict the conversation to one note and move focus to the prompt bar. */
  askAbout(item: AskScopeItem) {
    this.scope = [item]
    this.focusRequest++
  }

  setMode(mode: AskMode) {
    this.mode = mode
    try { localStorage.setItem(MODE_KEY, mode) } catch { /* ignore */ }
  }

  async send(question: string) {
    question = question.trim()
    if (!question || this.busy) return
    const history = this.messages
      .filter(m => m.status === 'done' && m.content)
      .map(m => ({ role: m.role, content: m.content }))

    this.open = true
    const scope = [...this.scope]
    this.messages.push({ id: this.nextId++, role: 'user', content: question, sources: [], mode: this.mode, status: 'done', scope })
    this.messages.push({ id: this.nextId++, role: 'assistant', content: '', sources: [], mode: this.mode, status: 'streaming' })
    // Mutate through the proxied array element so updates stay reactive.
    const answer = this.messages[this.messages.length - 1]

    this.controller = new AbortController()
    try {
      await askApi({ question, history, mode: this.mode, noteIds: scope.length ? scope.map(s => s.id) : undefined }, e => {
        if (e.type === 'sources') {
          answer.sources = e.sources ?? []
          app.highlightedNoteIds = new Set(answer.sources.map(s => s.noteId).filter((id): id is string => !!id))
        } else if (e.type === 'delta') answer.content += e.text ?? ''
        else if (e.type === 'done') {
          answer.status = 'done'
          answer.query = e.text ?? undefined
          // Once the answer is written, narrow the highlight to the sources it actually cites.
          const cited = citedSources(answer)
          if (cited.length) app.highlightedNoteIds = new Set(cited.map(s => s.noteId).filter((id): id is string => !!id))
        }
        else if (e.type === 'error') { answer.status = 'error'; answer.content += `\n\n_Answer failed: ${e.text}_` }
      }, this.controller.signal)
      if (answer.status === 'streaming') answer.status = 'done'
    } catch (err) {
      if ((err as Error).name === 'AbortError') {
        answer.status = 'done'
        answer.content += answer.content ? ' _(stopped)_' : '_(stopped)_'
      } else {
        answer.status = 'error'
        answer.content = `_Could not get an answer: ${(err as Error).message}_`
      }
    } finally {
      this.controller = null
    }
  }

  stop() { this.controller?.abort() }

  clear() {
    this.stop()
    this.messages = []
    this.scope = []
    app.highlightedNoteIds = new Set()
  }
}

function readMode(): AskMode {
  try { return localStorage.getItem(MODE_KEY) === 'Global' ? 'Global' : 'Local' } catch { return 'Local' }
}

export const askState = new AskState()

/** Sources referenced as [n] in the answer text, in citation order. */
export function citedSources(answer: AskMessage): AnswerSource[] {
  const byN = new Map(answer.sources.map(s => [s.n, s]))
  const ns = [...new Set([...answer.content.matchAll(/\[(\d+)\]/g)].map(m => Number(m[1])))]
  return ns.map(n => byN.get(n)).filter((s): s is AnswerSource => !!s)
}

/** Question → note title (first line, trimmed to a sensible length). */
export function titleFromQuestion(q: string) {
  const line = q.split('\n')[0].trim().replace(/[?!.]+$/, '')
  return line.length > 80 ? line.slice(0, 77) + '…' : line || 'Answer'
}

/** Turns an answer into a note: [n] citations become [[wikilinks]] to the source notes. */
export function answerToMarkdown(question: string, answer: AskMessage) {
  const byN = new Map(answer.sources.map(s => [s.n, s]))
  const body = answer.content.replace(/\[(\d+)\]/g, (m, n) => {
    const s = byN.get(Number(n))
    return s ? (s.kind === 'note' ? `[[${s.title}]]` : `(${s.title})`) : m
  })
  const cited = citedSources(answer).filter(s => s.kind === 'note')
  const sources = [...new Map((cited.length ? cited : answer.sources.filter(s => s.kind === 'note')).map(s => [s.title, s])).values()]
  return [
    `> ${question.replace(/\n/g, '\n> ')}`,
    '',
    body.trim(),
    '',
    '## Sources',
    ...sources.map(s => `- [[${s.title}]]`),
  ].join('\n')
}
