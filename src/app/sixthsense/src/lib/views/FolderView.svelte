<script lang="ts">
  import { untrack } from "svelte";
  import { api, type TreeNode } from "../api";
  import { app } from "../state.svelte";
  import TreeItem from "./TreeItem.svelte";

  const EXPANDED_KEY = "sixthsense.tree.expanded";

  let tree = $state<TreeNode | null>(null);
  let expanded = $state(new Set<string>(readExpanded()));
  let rootDrag = $state(false);

  $effect(() => {
    void app.revision;
    api.tree().then((t) => (tree = t));
  });

  // Reveal notes referenced by the latest answer (without persisting the expansion).
  $effect(() => {
    const ids = app.highlightedNoteIds;
    if (!tree || ids.size === 0) return;
    const reveal = new Set<string>();
    const walk = (node: TreeNode, path: string[]): boolean => {
      let hit = false;
      for (const c of node.children) {
        if (
          c.kind === "note"
            ? !!c.noteId && ids.has(c.noteId)
            : walk(c, [...path, c.id])
        )
          hit = true;
      }
      if (hit) path.forEach((p) => reveal.add(p));
      return hit;
    };
    walk(tree, []);
    const current = untrack(() => expanded);
    if ([...reveal].some((id) => !current.has(id)))
      expanded = new Set([...current, ...reveal]);
  });

  function readExpanded(): string[] {
    try {
      return JSON.parse(localStorage.getItem(EXPANDED_KEY) ?? "[]");
    } catch {
      return [];
    }
  }

  function toggle(id: string) {
    const next = new Set(expanded);
    next.has(id) ? next.delete(id) : next.add(id);
    expanded = next;
    try {
      localStorage.setItem(EXPANDED_KEY, JSON.stringify([...next]));
    } catch {
      /* ignore */
    }
  }

  async function moveNote(noteId: string, folder: TreeNode) {
    await api.updateNote(
      noteId,
      folder.path ? { folderPath: folder.path } : { clearFolderPath: true },
    );
    await app.refresh();
  }

  async function rename(folder: TreeNode) {
    const name = prompt("Rename folder", folder.name)?.trim();
    if (!name || name === folder.name) return;
    if (folder.derived && folder.topicId) {
      // Topic folders: renaming the topic locks it so reorganizing keeps your name.
      await api.updateTopic(folder.topicId, { name });
    } else {
      const parent = folder.path.split("/").slice(0, -1).join("/");
      const newPath = parent ? `${parent}/${name}` : name;
      const notes = app.notes.filter(
        (n) =>
          n.folderPath &&
          (n.folderPath === folder.path ||
            n.folderPath.startsWith(folder.path + "/")),
      );
      for (const n of notes)
        await api.updateNote(n.id, {
          folderPath: newPath + n.folderPath!.slice(folder.path.length),
        });
    }
    await app.refresh();
  }

  async function newNote(folder: TreeNode) {
    if (!expanded.has(folder.id)) toggle(folder.id);
    await app.createNote("Untitled", "", folder.path || null);
  }

  async function newFolder() {
    const path = prompt("New folder path (e.g. Projects/Alpha)")?.trim();
    if (path) await app.createNote("Untitled", "", path);
  }
</script>

<section class="folders">
  <header>
    <h2>Explorer</h2>
    <span class="muted hint"
      >Coloured dots are topics SixthSense maintains; drag a note to pin it to a
      folder.</span
    >
    <button onclick={newFolder}>New folder</button>
  </header>
  <div
    class="tree"
    class:drag={rootDrag}
    role="tree"
    tabindex="-1"
    ondragover={(e) => {
      if (e.target === e.currentTarget) {
        e.preventDefault();
        rootDrag = true;
      }
    }}
    ondragleave={() => (rootDrag = false)}
    ondrop={(e) => {
      rootDrag = false;
      const id = e.dataTransfer?.getData("application/x-sixthsense-note");
      if (id && tree && e.target === e.currentTarget) moveNote(id, tree);
    }}
  >
    {#if tree}
      {#each tree.children as child (child.id)}
        <TreeItem
          node={child}
          depth={0}
          {expanded}
          {toggle}
          onDropNote={moveNote}
          onRename={rename}
          onNewNote={newNote}
        />
      {:else}
        <div class="empty">
          <p>No knowledge yet.</p>
          <button
            class="primary"
            onclick={() =>
              app.createNote(
                "My first note",
                "# My first note\n\nWrite anything. Link other notes with [[Another note]].",
              )}>Create your first note</button
          >
        </div>
      {/each}
    {/if}
  </div>
</section>

<style>
  .folders {
    height: 100%;
    display: flex;
    flex-direction: column;
    min-width: 0;
  }
  header {
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 14px 20px;
    border-bottom: 1px solid var(--border);
  }
  h2 {
    margin: 0;
    font-size: 16px;
    letter-spacing: -0.01em;
  }
  .hint {
    font-size: 12px;
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .tree {
    flex: 1;
    overflow: auto;
    padding: 8px 10px 40px;
  }
  @media (max-width: 760px) {
    header {
      padding: 8px 12px;
      justify-content: flex-end;
    }
    h2,
    .hint {
      display: none;
    }
    .tree {
      padding: 6px 6px 40px;
    }
  }
  .tree.drag {
    outline: 1px dashed var(--text);
    outline-offset: -6px;
    border-radius: var(--radius);
  }
</style>
