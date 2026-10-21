import { untrack } from 'svelte'
import type { Attachment } from 'svelte/attachments'

/** Visitors who asked for less motion get every demo in its finished state, without loops. */
export const reducedMotion = typeof matchMedia !== 'undefined' && matchMedia('(prefers-reduced-motion: reduce)').matches

/** Calls `onChange` as the element scrolls in and out of view, so demos only animate while someone can see them. */
export function inView(onChange: (visible: boolean) => void, threshold = 0.3): Attachment<HTMLElement> {
  return el => {
    const io = new IntersectionObserver(([e]) => onChange(e.isIntersecting), { threshold })
    io.observe(el)
    return () => io.disconnect()
  }
}

/** Resolves after `ms`; rejects as soon as the scene is stopped. */
export function wait(ms: number, signal: AbortSignal) {
  return new Promise<void>((resolve, reject) => {
    if (signal.aborted) return reject(signal.reason)
    const t = setTimeout(resolve, ms)
    signal.addEventListener('abort', () => { clearTimeout(t); reject(signal.reason) }, { once: true })
  })
}

/**
 * Plays `scene` over and over until the returned stop function is called (use it as an $effect's cleanup).
 * A scene starts by resetting its own state, so a demo that scrolls back into view starts from the top.
 * Scenes run untracked: the state they read must not restart the effect that started them.
 */
export function play(scene: (signal: AbortSignal) => Promise<void>) {
  const ctl = new AbortController()
  ;(async () => {
    try { for (;;) await untrack(() => scene(ctl.signal)) }
    catch (e) { if (!ctl.signal.aborted) throw e }
  })()
  return () => ctl.abort()
}

/** Types `text` into a field one character at a time, with a little human unevenness. */
export async function typeInto(text: string, set: (s: string) => void, signal: AbortSignal, speed = 34) {
  for (let i = 1; i <= text.length; i++) {
    set(text.slice(0, i))
    await wait(speed + Math.random() * speed * 0.9 + (text[i - 1] === ' ' ? speed * 0.6 : 0), signal)
  }
}

export const easeInOut = (t: number) => (t < 0.5 ? 4 * t * t * t : 1 - (-2 * t + 2) ** 3 / 2)

/** Runs `frame(eased progress)` for `ms`, on animation frames. */
export function tween(ms: number, frame: (t: number) => void, signal: AbortSignal, ease = easeInOut) {
  return new Promise<void>((resolve, reject) => {
    if (signal.aborted) return reject(signal.reason)
    const start = performance.now()
    let raf = 0
    const step = (now: number) => {
      const t = Math.min(1, (now - start) / ms)
      frame(ease(t))
      if (t < 1) raf = requestAnimationFrame(step)
      else resolve()
    }
    raf = requestAnimationFrame(step)
    signal.addEventListener('abort', () => { cancelAnimationFrame(raf); reject(signal.reason) }, { once: true })
  })
}

/** Answer text with bold runs and numbered citations, revealed a few characters at a time as if streamed. */
export type Segment = { text: string; bold?: boolean } | { cite: number }

export const segmentLength = (segs: Segment[]) => segs.reduce((n, s) => n + ('cite' in s ? 1 : s.text.length), 0)

/** The first `n` characters of an answer (a citation counts as one). */
export function streamed(segs: Segment[], n: number): Segment[] {
  const out: Segment[] = []
  for (const s of segs) {
    if (n <= 0) break
    if ('cite' in s) { out.push(s); n -= 1 }
    else { out.push({ ...s, text: s.text.slice(0, n) }); n -= s.text.length }
  }
  return out
}

/** Streams an answer in word-sized steps, like tokens arriving. */
export async function stream(segs: Segment[], set: (n: number) => void, signal: AbortSignal) {
  const total = segmentLength(segs)
  for (let n = 0; n < total;) {
    n = Math.min(total, n + 3 + Math.floor(Math.random() * 6))
    set(n)
    await wait(38 + Math.random() * 40, signal)
  }
}
