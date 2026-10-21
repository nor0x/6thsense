<script lang="ts">
  import { glassId, glassStops } from '../glass'

  /** Gradients for every hue in `hues`, both kinds; reference them with glassId(uid, kind, hue). */
  let { uid, hues, dark }: { uid: string; hues: (number | null)[]; dark: boolean } = $props()
</script>

{#each hues as h (h)}
  {#each ['bubble', 'bead'] as const as kind (kind)}
    <radialGradient id={glassId(uid, kind, h)} cx="50%" cy="50%" r="50%" fx={kind === 'bead' ? '34%' : '32%'} fy={kind === 'bead' ? '28%' : '24%'}>
      {#each glassStops(kind, h, dark) as [offset, color] (offset)}<stop {offset} stop-color={color} />{/each}
    </radialGradient>
  {/each}
{/each}
