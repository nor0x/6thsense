<script lang="ts" module>
  export type IconName = 'folder' | 'file' | 'cloud' | 'check' | 'sync' | 'up' | 'windows' | 'mac' | 'linux' | 'download' | 'copy' | 'pc' | 'tray'
</script>

<script lang="ts">
  // Line icons for the download page's file managers and download list: 16 × 16, drawn in currentColor.
  let { name, size = 16 }: { name: IconName; size?: number } = $props()
</script>

<svg class="icon {name}" width={size} height={size} viewBox="0 0 16 16" aria-hidden="true">
  {#if name === 'folder'}
    <path d="M1.75 4.25a1 1 0 0 1 1-1h3.1l1.4 1.5h6a1 1 0 0 1 1 1v6.75a1 1 0 0 1-1 1H2.75a1 1 0 0 1-1-1z" />
    <path d="M1.75 6.25h12.5" />
  {:else if name === 'file'}
    <path d="M3.75 1.75h5.5l3 3v9.5h-8.5z" />
    <path d="M9.25 1.75v3h3" />
  {:else if name === 'cloud'}
    <path d="M4.5 12.25a3 3 0 0 1-.4-5.97 4 4 0 0 1 7.7-.53 3.25 3.25 0 0 1-.05 6.5z" />
  {:else if name === 'check'}
    <circle cx="8" cy="8" r="6.25" />
    <path d="m5.4 8.2 1.8 1.8 3.5-3.7" />
  {:else if name === 'sync'}
    <path d="M13 6.5A5.1 5.1 0 0 0 3.6 5M3 9.5A5.1 5.1 0 0 0 12.4 11" />
    <path d="M3.4 2.6V5.2H6M12.6 13.4v-2.6H10" />
  {:else if name === 'up'}
    <path d="M8 13V3.5M4.25 7.25 8 3.5l3.75 3.75" />
  {:else if name === 'download'}
    <path d="M8 2.5V11M4.25 7.25 8 11l3.75-3.75M3 13.5h10" />
  {:else if name === 'copy'}
    <rect x="5.25" y="5.25" width="8.5" height="8.5" rx="1.5" />
    <path d="M10.75 5.25v-2a1 1 0 0 0-1-1h-6.5a1 1 0 0 0-1 1v6.5a1 1 0 0 0 1 1h2" />
  {:else if name === 'pc'}
    <rect x="1.75" y="2.75" width="12.5" height="8.5" rx="1.25" />
    <path d="M5.5 13.75h5M8 11.25v2.5" />
  {:else if name === 'tray'}
    <path d="M1.75 9.5h3.5l1 1.75h3.5l1-1.75h3.5M1.75 9.5l1.5-5.75h9.5l1.5 5.75v3.25a1 1 0 0 1-1 1H2.75a1 1 0 0 1-1-1z" />
  {:else if name === 'windows'}
    <path class="solid" d="M2 3.4 7.2 2.7v4.9H2zM8 2.6l6-.85V7.6H8zM2 8.4h5.2v4.9L2 12.6zM8 8.4h6v5.85l-6-.85z" />
  {:else if name === 'mac'}
    <!-- the ⌘ key -->
    <path d="M6 6V4.25A1.75 1.75 0 1 0 4.25 6H11.75A1.75 1.75 0 1 0 10 4.25V11.75A1.75 1.75 0 1 0 11.75 10H4.25A1.75 1.75 0 1 0 6 11.75z" />
  {:else if name === 'linux'}
    <!-- a terminal prompt -->
    <rect x="1.75" y="2.25" width="12.5" height="11.5" rx="1.75" />
    <path d="m4.5 6.25 2 1.75-2 1.75M8 10.25h3.5" />
  {/if}
</svg>

<style>
  .icon { flex-shrink: 0; fill: none; stroke: currentColor; stroke-width: 1.3; stroke-linecap: round; stroke-linejoin: round; }
  .solid { fill: currentColor; stroke: none; }
  .sync { animation: spin 1.4s linear infinite; }
  @keyframes spin { to { transform: rotate(360deg); } }
  @media (prefers-reduced-motion: reduce) { .sync { animation: none; } }
</style>
