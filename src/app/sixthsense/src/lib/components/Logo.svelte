<script lang="ts">
  import { logoMarkup } from '../logo'

  let { size = 32 }: { size?: number } = $props()

  // Inlined (not <img>) so the glyph follows the app's theme toggle via currentColor.
  const id = $props.id()
  const svg = logoMarkup(id)
</script>

<span class="logo" style:height="{size}px">{@html svg}</span>

<style>
  .logo { display: inline-flex; flex: none; color: var(--text); }
  .logo :global(svg) { height: 100%; width: auto; }
  .logo :global(.ink) { fill: currentColor; }
</style>
