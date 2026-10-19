// The app's coloured glass as SVG fills: a sheen top left, light caught at the rim, a translucent body.
// Topics are glass bubbles, notes and entities glass beads; `hue` null is colourless (grey) glass.

export type GlassKind = 'bubble' | 'bead'

export const hsl = (hue: number | null, s: number, l: number, a = 1) => `hsl(${hue ?? 0} ${hue === null ? 0 : s}% ${l}% / ${a})`

/** [offset, colour] stops, from the highlight (the focal point, top left) out to the rim. */
export function glassStops(kind: GlassKind, h: number | null, dark: boolean): [number, string][] {
  // Highlights are tints of the hue, never translucent white: that turns grey on a dark background.
  if (kind === 'bubble') return dark
    ? [[0, hsl(h, 70, 78, .3)], [.16, hsl(h, 60, 64, .13)], [.62, hsl(h, 58, 50, .08)], [.9, hsl(h, 60, 56, .2)], [1, hsl(h, 66, 64, .5)]]
    : [[0, hsl(h, 80, 98, .8)], [.16, hsl(h, 70, 88, .24)], [.62, hsl(h, 60, 62, .1)], [.9, hsl(h, 60, 56, .2)], [1, hsl(h, 62, 48, .42)]]
  return dark
    ? [[0, hsl(h, 80, 94)], [.1, hsl(h, 72, 80)], [.36, hsl(h, 62, 62)], [.82, hsl(h, 56, 46)], [1, hsl(h, 60, 34)]]
    : [[0, hsl(h, 80, 98)], [.1, hsl(h, 78, 88)], [.36, hsl(h, 70, 74)], [.82, hsl(h, 58, 54)], [1, hsl(h, 62, 42)]]
}

/** The outline of a glass bubble. */
export const glassRim = (hue: number | null, dark: boolean) => (dark ? hsl(hue, 66, 70, .55) : hsl(hue, 60, 48, .45))

/** The id of a gradient defined by <GlassDefs {uid}>, for fill="url(#…)". */
export const glassId = (uid: string, kind: GlassKind, hue: number | null) => `${uid}-${kind}-${hue ?? 'none'}`
