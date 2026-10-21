<script lang="ts">
  import { fade } from 'svelte/transition'
  import { downloads, formatSize, OS_NAMES, userOs, type Build } from './downloads.svelte'
  import Icon from './demos/Icon.svelte'

  // The download for this computer, then "All downloads" (hero) or "Use it in the browser" (the closing call to action,
  // and on phones, where there's nothing to install).
  let { variant = 'hero' }: { variant?: string } = $props()

  const REQUIRES = { windows: 'Windows 10 or 11', mac: 'macOS 14 or later', linux: '' }

  const desktop = $derived(userOs ? downloads.find('desktop', userOs) : undefined)
  const build = $derived<Build | undefined>(userOs ? desktop ?? downloads.find('cli', userOs) : undefined)

  const primary = $derived.by(() => {
    if (!userOs) return { label: 'See the downloads', href: '#all' }
    if (downloads.status === 'none') return { label: 'Use SixthSense in the browser', href: '/login' }
    return { label: `Download for ${OS_NAMES[userOs]}`, href: build?.url ?? '#all', file: build?.file }
  })

  const fine = $derived.by(() => {
    if (!userOs) return 'For Windows, Mac and Linux. Open this page on your computer to install it.'
    if (downloads.status === 'loading') return ''
    if (downloads.status === 'none') return 'The first desktop release is on its way. Everything also works in the browser.'
    if (!build) return `There’s no build for ${OS_NAMES[userOs]} in this release yet.`
    const what = build.kind === 'desktop' ? 'Desktop app' : 'Command-line app'
    // The requirements are the desktop app's; the command-line app runs wherever .NET does.
    const parts = [`${what} ${downloads.release!.version}`, build.kind === 'desktop' && REQUIRES[build.os], build.arch, formatSize(build.size)]
    return parts.filter(Boolean).join(' · ')
  })

  // On a Mac or Linux without a desktop build, say what the command-line app is instead.
  const note = $derived(
    downloads.status === 'ready' && build?.kind === 'cli'
      ? userOs === 'mac'
        ? 'The menu bar app with the Finder folder is coming soon. Until then, the command-line app runs SixthSense on your Mac.'
        : 'The folder app is for Windows and Mac. On Linux, the command-line app runs SixthSense and connects it to your agents.'
      : '',
  )
</script>

<div class="dl">
  <div class="actions">
    <a class="button primary large" href={primary.href} download={primary.file ?? null}>
      {#if primary.file}<Icon name="download" />{/if}{primary.label}
    </a>
    {#if variant === 'cta' || !userOs}
      {#if primary.href !== '/login'}<a class="button large" href="/login">Use it in the browser</a>{/if}
    {:else}
      <a class="button large" href="#all">All downloads</a>
    {/if}
  </div>
  {#key fine}<p class="fine" in:fade={{ duration: 250 }}>{fine || ' '}</p>{/key}
  {#if note}<p class="fine note" in:fade={{ duration: 250 }}>{note}</p>{/if}
</div>

<style>
  .dl { display: flex; flex-direction: column; align-items: center; }
  .actions a :global(.icon) { margin: 0 8px 0 -4px; }
  .note { max-width: 520px; margin-top: 6px; text-wrap: balance; }
</style>
