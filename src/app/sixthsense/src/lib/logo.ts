import raw from '../assets/logo.svg?raw'

/**
 * The logo markup (also the favicon), ready to inline: the glyph keeps its `ink` class (styled by the caller),
 * the favicon's own OS-preference <style> is dropped, the view box is cropped to the glyph and
 * clip ids are prefixed so several logos can share a page.
 */
export function logoMarkup(idPrefix: string): string {
  return raw
    .replace(/<\?xml[^>]*>\s*/, '')
    .replace(/<title>[\s\S]*?<\/title>\s*/, '')
    .replace(/<style>[\s\S]*?<\/style>\s*/, '')
    .replace(/clip-path-/g, `${idPrefix}-clip-`)
    .replace(' width="32" height="32" viewBox="0 0 32 32"', ' viewBox="8 4 16 24" aria-hidden="true"')
}
