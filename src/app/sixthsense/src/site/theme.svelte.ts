// The site follows the theme picked in the app (same origin, same storage key), else the OS preference.
const media = typeof matchMedia !== 'undefined' ? matchMedia('(prefers-color-scheme: dark)') : null

function isDark() {
  const forced = document.documentElement.dataset.theme
  return forced ? forced === 'dark' : !!media?.matches
}

class Theme {
  dark = $state(isDark())

  constructor() {
    media?.addEventListener('change', () => (this.dark = isDark()))
  }
}

export const theme = new Theme()
