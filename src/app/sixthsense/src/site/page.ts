// The website's pages (home.html, download.html): static content, with the app's look, plus live demos mounted as islands.
import '@fontsource-variable/inter'
import '@fontsource-variable/source-serif-4'
import '@fontsource-variable/source-serif-4/wght-italic.css'
import '../app.css'
import './site.css'
import { mount, type Component } from 'svelte'
import Logo from '../lib/components/Logo.svelte'
import { reducedMotion } from './motion'

/**
 * Mounts each `[data-demo]` island from `demos` (an island's `data-variant` becomes its `variant` prop), then runs the
 * scroll choreography the pages share.
 */
// any: islands without props are typed Record<string, never>.
export function startPage(demos: Record<string, Component<any>>) {
  for (const el of document.querySelectorAll<HTMLElement>('[data-demo]')) {
    const demo = demos[el.dataset.demo!]
    if (demo) mount(demo, { target: el, props: el.dataset.variant ? { variant: el.dataset.variant } : {} })
  }

  for (const el of document.querySelectorAll<HTMLElement>('[data-logo]')) {
    mount(Logo, { target: el, props: { size: Number(el.dataset.logo) } })
  }

  // ---- reveal sections as they scroll in (once)
  const reveal = new IntersectionObserver(entries => {
    for (const e of entries) {
      if (!e.isIntersecting) continue
      e.target.classList.add('in')
      reveal.unobserve(e.target)
    }
  }, { rootMargin: '0px 0px -8% 0px', threshold: 0.12 })
  for (const el of document.querySelectorAll('[data-reveal]')) reveal.observe(el)

  // ---- the statement lights up word by word as it scrolls through the middle of the screen
  const statement = document.querySelector<HTMLElement>('[data-words]')
  let words: HTMLElement[] = []
  if (statement) {
    const text = statement.textContent!.trim().split(/\s+/)
    statement.textContent = ''
    words = text.map((w, i) => {
      const span = document.createElement('span')
      span.className = 'w'
      span.textContent = w
      statement.append(span, i < text.length - 1 ? ' ' : '')
      return span
    })
  }

  // ---- marquee rows loop seamlessly: each row is followed by a copy of itself
  for (const row of document.querySelectorAll('.marquee ul')) {
    for (const li of [...row.children]) {
      const copy = li.cloneNode(true) as HTMLElement
      copy.setAttribute('aria-hidden', 'true')
      row.append(copy)
    }
  }

  const nav = document.querySelector<HTMLElement>('[data-nav]')
  let queued = false
  function onScroll() {
    if (queued) return
    queued = true
    requestAnimationFrame(() => {
      queued = false
      nav?.classList.toggle('scrolled', scrollY > 8)
      if (!statement) return
      const r = statement.getBoundingClientRect()
      const vh = innerHeight
      const progress = reducedMotion ? 1 : Math.min(1, Math.max(0, (vh * 0.78 - r.top) / (r.height + vh * 0.18)))
      const lit = Math.round(progress * words.length)
      words.forEach((w, i) => w.classList.toggle('lit', i < lit))
    })
  }
  addEventListener('scroll', onScroll, { passive: true })
  addEventListener('resize', onScroll)
  onScroll()
}
