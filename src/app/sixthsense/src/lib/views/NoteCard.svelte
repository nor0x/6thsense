<script lang="ts">
  import { Handle, Position, type NodeProps } from '@xyflow/svelte'
  import { topicColor } from '../state.svelte'

  let { data, selected }: NodeProps & { data: { title: string; snippet: string; topicId: string | null; topicName: string | null; active: boolean; highlighted?: boolean } } = $props()
</script>

<div class="card" class:selected class:active={data.active} class:highlighted={data.highlighted} style:--c={topicColor(data.topicId)}>
  <Handle type="target" position={Position.Left} />
  {#if data.topicName}<div class="topic"><span class="topic-dot"></span>{data.topicName}</div>{/if}
  <div class="title">{data.title}</div>
  <div class="snippet">{data.snippet}</div>
  <Handle type="source" position={Position.Right} />
</div>

<style>
  .card { width: 240px; min-height: 90px; background: var(--panel); border: 1px solid var(--border); border-radius: 14px; padding: 12px 14px; box-shadow: var(--shadow-sm); font-size: 12px; color: var(--text); transition: box-shadow .15s; }
  .card:hover { box-shadow: var(--shadow-md); }
  .card.selected, .card.active { border-color: var(--accent); box-shadow: 0 0 0 1px color-mix(in oklab, var(--accent) 30%, transparent), 0 4px 16px var(--accent-glow); }
  .card.highlighted { border-color: var(--text); box-shadow: 0 0 0 2px var(--text), var(--shadow-md); }
  .card.highlighted .title { text-decoration: underline dotted 1.5px; text-underline-offset: 4px; }
  .topic { display: flex; align-items: center; gap: 6px; font-size: 10px; text-transform: uppercase; letter-spacing: .06em; color: var(--muted); margin-bottom: 4px; }
  .topic-dot { width: 7px; height: 7px; }
  .title { font-weight: 650; font-size: 14px; margin-bottom: 4px; }
  .snippet { color: var(--muted); display: -webkit-box; -webkit-line-clamp: 4; line-clamp: 4; -webkit-box-orient: vertical; overflow: hidden; }
  .card :global(.svelte-flow__handle) { opacity: 0; }
</style>
