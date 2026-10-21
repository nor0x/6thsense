// The builds the release workflow uploads to /downloads (.github/workflows/release.yml), listed in latest.json.
// Builds are recognised by file name, so a new platform shows up on the page as soon as a release contains it:
//   sixthsense-desktop-<tag>-<rid>.zip   the desktop app (folder in Explorer / Finder)
//   sixthsense-<tag>-<rid>.zip|tar.gz    the command-line app (serve, mcp, host)

export type Os = 'windows' | 'mac' | 'linux'
export type Kind = 'desktop' | 'cli'

export interface Build { kind: Kind; os: Os; arch: string; file: string; url: string; size: number; sha256: string }
export interface Release { version: string; published: Date | null; builds: Build[] }

interface Manifest { version: string; published?: string; files: { file: string; size: number; sha256: string }[] }

const RIDS: Record<string, { os: Os; arch: string }> = {
  'win-x64': { os: 'windows', arch: '64-bit' },
  'win-arm64': { os: 'windows', arch: 'Arm' },
  'osx-arm64': { os: 'mac', arch: 'Apple silicon' },
  'osx-x64': { os: 'mac', arch: 'Intel' },
  'linux-x64': { os: 'linux', arch: 'x64' },
  'linux-arm64': { os: 'linux', arch: 'Arm64' },
}

const NAME = /^sixthsense-(desktop-)?.+-((?:win|osx|linux)-(?:x64|arm64))\.(?:zip|tar\.gz|dmg)$/

function parse(m: Manifest): Release {
  const builds: Build[] = []
  for (const f of m.files ?? []) {
    const match = NAME.exec(f.file)
    const rid = match && RIDS[match[2]]
    if (!rid) continue
    builds.push({ kind: match[1] ? 'desktop' : 'cli', ...rid, file: f.file, url: `/downloads/${encodeURIComponent(f.file)}`, size: f.size, sha256: f.sha256 })
  }
  const published = m.published ? new Date(m.published) : null
  return { version: m.version.replace(/^v/, ''), published: published && !isNaN(+published) ? published : null, builds }
}

export const OS_NAMES: Record<Os, string> = { windows: 'Windows', mac: 'Mac', linux: 'Linux' }

/**
 * The visitor's computer, to put the right download first. `?os=windows|mac|linux` overrides it (for links like
 * "download for Mac"). Phones and tablets get null: there is nothing to install there.
 */
export const userOs: Os | null = (() => {
  if (typeof navigator === 'undefined') return null
  const forced = new URLSearchParams(location.search).get('os')
  if (forced === 'windows' || forced === 'mac' || forced === 'linux') return forced
  const ua = navigator.userAgent
  if (/iPhone|iPad|iPod|Android/i.test(ua)) return null
  if (/Windows/i.test(ua)) return 'windows'
  // iPadOS asks for desktop pages as a Mac; only a real Mac has no touch screen.
  if (/Macintosh|Mac OS X/i.test(ua)) return navigator.maxTouchPoints > 1 ? null : 'mac'
  if (/Linux|X11|CrOS/i.test(ua)) return 'linux'
  return null
})()

class Downloads {
  /** `none`: no release has been uploaded yet (or the manifest can't be read). */
  status = $state<'loading' | 'ready' | 'none'>('loading')
  release = $state<Release | null>(null)

  constructor() {
    if (typeof fetch === 'undefined') return
    fetch('/downloads/latest.json', { cache: 'no-cache' })
      .then(r => (r.ok ? r.json() : Promise.reject(new Error(String(r.status)))))
      .then((m: Manifest) => {
        this.release = parse(m)
        this.status = this.release.builds.length ? 'ready' : 'none'
      })
      .catch(() => (this.status = 'none'))
  }

  /** The build for a platform, preferring the common architecture (x64 on Windows and Linux, Apple silicon on Mac). */
  find(kind: Kind, os: Os): Build | undefined {
    const all = this.release?.builds.filter(b => b.kind === kind && b.os === os) ?? []
    return all.find(b => b.arch !== 'Arm' && b.arch !== 'Arm64' && b.arch !== 'Intel') ?? all[0]
  }
}

export const downloads = new Downloads()

export const formatSize = (bytes: number) =>
  bytes >= 1e9 ? `${(bytes / 1e9).toFixed(1)} GB` : bytes >= 1e6 ? `${Math.round(bytes / 1e6)} MB` : `${Math.max(1, Math.round(bytes / 1e3))} KB`

export const formatDate = (d: Date) => d.toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' })
