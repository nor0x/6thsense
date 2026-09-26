<script lang="ts" module>
  export function isBlob(v: unknown): v is { $blob: number; floats: number[] } {
    return typeof v === 'object' && v !== null && '$blob' in v
  }

  /** One-line rendering of a raw cell value. */
  export function cellText(v: unknown): string {
    if (v === null || v === undefined) return 'NULL'
    if (isBlob(v)) return `‹blob ${v.$blob} B›`
    if (typeof v === 'object') return JSON.stringify(v)
    return String(v)
  }
</script>

<script lang="ts">
  let { columns, rows, offset = 0, onpick }: {
    columns: string[]
    rows: unknown[][]
    /** Row number of the first row (for the # column). */
    offset?: number
    onpick: (title: string, value: unknown) => void
  } = $props()
</script>

<div class="grid">
  <table>
    <thead>
      <tr><th class="num">#</th>{#each columns as c, i (i)}<th>{c}</th>{/each}</tr>
    </thead>
    <tbody>
      {#each rows as row, r (r)}
        <tr>
          <td class="num">{offset + r + 1}</td>
          {#each row as v, i (i)}
            <td class:null={v === null} class:blob={isBlob(v)} onclick={() => onpick(`${columns[i]} · row ${offset + r + 1}`, v)} title="Click to inspect">{cellText(v)}</td>
          {/each}
        </tr>
      {/each}
    </tbody>
  </table>
  {#if rows.length === 0}<div class="empty">No rows</div>{/if}
</div>

<style>
  .grid { overflow: auto; height: 100%; min-height: 0; font-family: var(--mono); font-size: 12px; }
  table { border-collapse: collapse; min-width: 100%; }
  th { position: sticky; top: 0; background: var(--panel-2); text-align: left; font-weight: 600; z-index: 1; }
  th, td { padding: 4px 10px; border-bottom: 1px solid var(--border); white-space: nowrap; max-width: 360px; overflow: hidden; text-overflow: ellipsis; }
  td { cursor: pointer; }
  tr:hover td { background: var(--panel-2); }
  .num { color: var(--muted); text-align: right; width: 1%; cursor: default; }
  .null, .blob { color: var(--muted); font-style: italic; }
</style>
