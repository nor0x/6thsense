/** A view of a square region: centre x, centre y, and its size in SVG units. */
export type View = [number, number, number]

/**
 * Free pan / zoom (wheel, trackpad, drag, pinch) and animated moves for an <svg> whose viewBox is
 * `camera.viewBox`, fitted with preserveAspectRatio="xMidYMid meet". Wire the on* handlers to the svg.
 */
export class Camera {
  view = $state<View>([0, 0, 1])
  /** A drag or pinch is in progress. */
  panning = $state(false)
  svg: SVGSVGElement | undefined = $state()
  readonly viewBox = $derived(`${this.view[0] - this.view[2] / 2} ${this.view[1] - this.view[2] / 2} ${this.view[2]} ${this.view[2]}`)

  #frame = 0
  #dragged = false
  #pointers = new Map<number, { x: number; y: number }>()
  #gesture: { x: number; y: number; dist: number; moved: number } | null = null

  /** `onMove` runs after every user pan or zoom. */
  constructor(private limits: { min: number; max: number }, private onMove: () => void = () => {}) {}

  moveTo(target: View, animate = true) {
    cancelAnimationFrame(this.#frame)
    if (!animate) { this.view = target; return }
    const start = [...this.view] as View
    const t0 = performance.now()
    const step = (now: number) => {
      const t = Math.min(1, (now - t0) / 450)
      const e = t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2
      this.view = [0, 1, 2].map(i => start[i] + (target[i] - start[i]) * e) as View
      if (t < 1) this.#frame = requestAnimationFrame(step)
    }
    this.#frame = requestAnimationFrame(step)
  }

  /** Client pixel → SVG units, honouring preserveAspectRatio="xMidYMid meet". */
  toSvg(clientX: number, clientY: number) {
    const rect = this.svg!.getBoundingClientRect()
    const [x, y, size] = this.view
    const scale = Math.min(rect.width, rect.height) / size
    return { x: x + (clientX - rect.left - rect.width / 2) / scale, y: y + (clientY - rect.top - rect.height / 2) / scale, scale }
  }

  /** Zoom by factor around a client point (the point stays under the cursor / fingers). */
  zoomAt(clientX: number, clientY: number, factor: number) {
    const p = this.toSvg(clientX, clientY)
    const [x, y, size] = this.view
    const next = Math.min(this.limits.max, Math.max(this.limits.min, size / factor))
    const f = next / size
    this.view = [p.x + (x - p.x) * f, p.y + (y - p.y) * f, next]
  }

  panBy(dx: number, dy: number) {
    const { scale } = this.toSvg(0, 0)
    this.view = [this.view[0] - dx / scale, this.view[1] - dy / scale, this.view[2]]
  }

  onwheel = (e: WheelEvent) => {
    e.preventDefault()
    cancelAnimationFrame(this.#frame)
    // Trackpad pinch arrives as ctrl+wheel; plain two-finger scroll pans.
    if (e.ctrlKey || e.deltaMode !== 0 || Math.abs(e.deltaX) < 1 && Math.abs(e.deltaY) >= 50) this.zoomAt(e.clientX, e.clientY, Math.exp(-e.deltaY * (e.ctrlKey ? 0.01 : 0.002)))
    else this.panBy(-e.deltaX, -e.deltaY)
    this.onMove()
  }

  #gestureState() {
    const ps = [...this.#pointers.values()]
    const x = ps.reduce((s, p) => s + p.x, 0) / ps.length
    const y = ps.reduce((s, p) => s + p.y, 0) / ps.length
    const dist = ps.length > 1 ? Math.hypot(ps[0].x - ps[1].x, ps[0].y - ps[1].y) : 0
    return { x, y, dist }
  }

  onpointerdown = (e: PointerEvent) => {
    if (e.button !== 0 && e.pointerType === 'mouse') return
    cancelAnimationFrame(this.#frame)
    this.#pointers.set(e.pointerId, { x: e.clientX, y: e.clientY })
    this.#gesture = { ...this.#gestureState(), moved: this.#gesture?.moved ?? 0 }
    if (this.#pointers.size === 1) this.#dragged = false
  }

  onpointermove = (e: PointerEvent) => {
    const gesture = this.#gesture
    if (!this.#pointers.has(e.pointerId) || !gesture) return
    this.#pointers.set(e.pointerId, { x: e.clientX, y: e.clientY })
    const next = this.#gestureState()
    gesture.moved += Math.hypot(next.x - gesture.x, next.y - gesture.y)
    if (gesture.moved > 4 || this.#pointers.size > 1) {
      if (!this.#dragged) this.svg?.setPointerCapture(e.pointerId)
      this.#dragged = true
      this.panning = true
      this.panBy(next.x - gesture.x, next.y - gesture.y)
      if (this.#pointers.size > 1 && gesture.dist > 0) this.zoomAt(next.x, next.y, next.dist / gesture.dist)
      this.onMove()
    }
    this.#gesture = { ...next, moved: gesture.moved }
  }

  onpointerup = (e: PointerEvent) => {
    this.#pointers.delete(e.pointerId)
    if (!this.#pointers.size) this.panning = false
    this.#gesture = this.#pointers.size ? { ...this.#gestureState(), moved: this.#gesture?.moved ?? 0 } : null
  }

  /** A drag or pinch shouldn't also count as a click on whatever is under it. */
  onclickcapture = (e: MouseEvent) => {
    if (this.#dragged) { e.stopPropagation(); e.preventDefault(); this.#dragged = false }
  }
}
