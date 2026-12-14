# SixthSense (6thsen.se)
- Your knowledge. Any model.

6thSen.se is a platform that allows you to sync your knowledge with any AI agent / harness / model and take your context with you wherever you go or whatever tool you use. It is designed to be a personal knowledge base that is optimized for agentic workflows, portable and accessible from any device or platform. Optimized for various ways of retrieving information, while still being human-readable.

## Quick start

```bash
# one self-contained executable (UI embedded)
dotnet publish src/api -c Release -r win-x64 -o artifacts/win-x64   # or linux-x64 / osx-arm64

# open (or create) a knowledge file — starts http://127.0.0.1:7070 and opens the browser
sixthsense serve my-knowledge.db
```

Running `sixthsense` with no arguments opens `./knowledge.db`. Your whole knowledge base is that **one SQLite file** ([LiteGraph](https://github.com/litegraphdb/litegraph): graph + vectors + markdown). Copy it, sync it, back it up.

| Command | What it does |
|---|---|
| `sixthsense serve [file] [-p 7070] [--no-open]` | Local, single user: UI + REST API + MCP (`/mcp`) on 127.0.0.1 |
| `sixthsense mcp <file>` | MCP server over stdio (Claude Desktop, Claude Code, other agents) |
| `sixthsense host [-p 8080]` | Hosted multi-user server; one knowledge file per user, magic-link sign-in + API keys (see [Self-hosting](#self-hosting)) |
| `sixthsense user add <name> [--email <address>]` / `user list` | Manage hosted users from the shell (prints an API key once) |
| `sixthsense reindex <file> [--force]` | Re-chunk / re-embed / re-extract all notes and rebuild topics |

## AI providers

Configured via [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai); chat and embeddings are set separately.
Providers: `OpenAI`, `Anthropic` (chat only), `AzureFoundry`, `OpenRouter`, `Ollama`, `Local` (embeddings only).

Locally, semantic search works without any API key: when no embeddings key is configured, SixthSense runs Google's [EmbeddingGemma 2](https://huggingface.co/google/embeddinggemma-2) itself. The model is downloaded once (~320 MB) to `~/.sixthsense/models` ([built-in embeddings](docs/configuration.md#built-in-embeddings)).

Config is read from `appsettings.json` → `~/.sixthsense/config.json` → `sixthsense.json` next to the knowledge file → `SIXTHSENSE_*` env vars (e.g. `SIXTHSENSE_Ai__Chat__ApiKey`). API keys are never stored in the knowledge file.

```json
{
  "Ai": {
    "Chat":       { "Provider": "Anthropic", "Model": "claude-haiku-4-5", "ApiKey": "sk-ant-…" },
    "Embeddings": { "Provider": "Local" }
  }
}
```

Embeddings from your own Ollama server: `{ "Provider": "Ollama", "Model": "embeddinggemma", "Endpoint": "http://localhost:11434" }`. `AzureFoundry` needs `Endpoint` (`https://<resource>.openai.azure.com`), `OpenRouter` defaults its endpoint. Without any provider everything still works with keyword search, wikilinks and manual folders; embeddings enable semantic search and topic clustering, a chat model enables entity extraction (Graph RAG) and topic naming, and describes images (photos, scans, figures; see [Import](#import)). An optional `Ai:Vision` section uses a different model for images, `"Vision": { "Enabled": false }` never sends images anywhere ([configuration](docs/configuration.md#ai-providers)). Changing the embedding model re-embeds notes automatically.

## How knowledge is stored and retrieved

Each note is a `Note` node (markdown + metadata). Background ingest turns it into:

- **Chunks** — heading-aware markdown chunks with embeddings (`PART_OF` the note)
- **Entities & relations** — LLM-extracted, merged by name/alias/embedding similarity (`MENTIONS`, `RELATED_TO`)
- **Topics** — nested clusters (spherical k-means over note embeddings, LLM-named and summarized; `IN_TOPIC`, `SUBTOPIC_OF`). Topics you rename or move are locked and survive reorganization.
- **Links** — `[[wikilinks]]` become `LINKS_TO` edges

Retrieval (`/api/v1/search`, `/api/v1/context`, MCP `search_knowledge`) fuses vector and BM25 results with reciprocal rank fusion, boosts and expands them through the entity graph and wikilinks, and renders citation-rich markdown within a token budget. `global` mode answers broad questions from topic summaries.

## Views

- **Folders** — explorer tree derived from topics (adapts as knowledge grows); drag a note to pin it to your own folder
- **Topics** — zoomable nested circle packing of topic clusters
- **Graph** — notes, entities and topics (Sigma.js, ForceAtlas2)
- **Canvas** — spatial board; card positions are saved in the knowledge file

## Import

Drop files anywhere on the app to add them as notes (drop on a folder to file them there); dragged text and links become notes too. Markdown, text and code are kept as-is; PDF, Word, Excel, PowerPoint, OpenDocument, RTF, EPUB, HTML and CSV are converted to markdown in-process by [Xberg](https://github.com/xberg-io/xberg). Any other file is kept too and filed by its name. The original stays inside the knowledge file: the note shows it under **Original** (images, PDFs, HTML pages, audio, video; HTML runs sandboxed), and **⤓** downloads it.

What's only visible is made searchable by the vision model: a photo or screenshot gets a title, a description and its text transcribed; scanned pages become their text; charts, diagrams and photos inside documents get a caption where they appear (`> **Figure: …**`). This runs during background ingest, at most 20 images per file, skipping logos and icons. Without a vision model these files wait (*images not described*) and are described once one is configured (`reindex`, or **Describe images** on the note). Editing the text yourself keeps your version; **Describe again** replaces it.

Imported notes are chunked, embedded and linked like any other note (entity extraction reads long documents in several windows). Agents can upload files the same way with the MCP tool `import_file`, and get them back with `get_file`.

API: `POST /api/v1/notes/import` (multipart `files`, optional `folderPath`, optional `replace=true` to update the note previously imported from a file of the same name, optional `description`: markdown that describes the file and replaces the vision model) → `[{ "fileName", "noteId", "title", "error", "replaced" }]` per file. `GET /api/v1/notes/{id}/file[?inline=true]` returns the original, `POST /api/v1/notes/{id}/describe` describes its images (again).

## Ask

The prompt bar at the bottom of the app (Ctrl+J) answers questions from your knowledge: it retrieves (Local = specific excerpts, Global = topic summaries), then streams an answer that cites numbered sources `[n]`. Cited notes are highlighted in every view; follow-ups are rewritten into standalone searches; "Save as note" turns an answer into a note with `[[links]]` to its sources. Conversations live only in the browser tab. Without a chat model you still get the matching sources.

Type `@` to pick notes or imported files (or click **Ask about this** on a note) and the questions are answered from just those: if they fit the context budget the whole file is used (so "summarize this" works), otherwise the best-matching parts. The selection stays for follow-ups until you remove it.

API: `POST /api/v1/ask` `{ "question": "…", "history": [{"role":"user","content":"…"}], "mode": "Local", "noteIds": ["…"] }` (`noteIds` optional) → server-sent events `sources`, `delta`…, `done` (or `error`).

## Connectors

**Connectors** (sidebar) links your other services to SixthSense, so it is the one place you and your agents look things up. Today: **Microsoft 365** (Outlook mail and calendar, OneDrive, OneNote and To Do; work, school and personal accounts). Gmail, GitHub, Slack and Notion are next.

- **Connect** signs in at Microsoft (OAuth 2, authorization code + PKCE) and only asks for read access. The tokens are encrypted ([Data Protection](https://learn.microsoft.com/aspnet/core/security/data-protection/introduction)) and kept *outside* the knowledge file (`connections.db` next to `users.db` when hosted, `~/.sixthsense/` locally), so exporting or copying a knowledge file never carries them. **Disconnect** forgets them; notes you saved stay.
- **Browse and search** per source (or all at once), read any item in place, and **Add to knowledge**: emails, events, pages and tasks become markdown notes, files are imported like a drop (the original is kept and converted). Each note remembers its **origin** (service, account, link, author, date): the note shows *From Outlook mail ↗*, **Refresh** fetches the current version, search results and `read_note` cite it, and saving the same item again updates its note instead of duplicating it.
- Nothing is copied in the background: items are read live when you or an agent ask, and only what you add is stored.

Setting it up takes one app registration in Microsoft Entra ID ([configuration](docs/configuration.md#connectors)).

API: `GET /api/v1/connectors`, `GET /connectors/{id}/search?q=&source=mail,files&since=7d&until=2026-10-31&top=&cursor=`, `GET /connectors/item?ref=`, `POST /connectors/save` `{ "refs": [...], "folderPath": null }`, `POST /notes/{id}/refresh`. Add `format=markdown` to the GET calls for the same compact text the MCP tools return. Connecting (`POST /connectors/{id}/connect`, then the service redirects to `/connectors/{id}/callback`) and `DELETE /connectors/{id}` need a browser session when hosted; API keys can search, read and save.

## Desktop folder (Windows & macOS)

A **SixthSense** folder in Explorer's navigation pane (Windows, Cloud Files API) or Finder's sidebar (macOS, File Provider), like OneDrive or Dropbox — except that SixthSense decides where things go:

- Drop files or whole folders **anywhere** in it. Each file is imported (converted, chunked, embedded, entity-extracted), briefly shows up in `Inbox`, and then moves into the folder that fits it best: an existing topic or a folder you made, or a new folder / subfolder when nothing fits (with a chat model). The dropped folder structure is only used as a hint and then removed.
- The top level only holds folders. Dragging a file onto it means "file this again".
- Everything else behaves like a synced folder: moving a file into a folder pins it there (same as dragging in the web app), renaming a topic folder renames and locks the topic, edits are uploaded, deletes (and moving out of the folder) remove the note, and notes written in the web app or by agents show up as files (`<title>.md`). Files are downloaded on first open.
- Originals are stored **inside the knowledge file** (the markdown is what gets indexed), so the folder can be rebuilt anywhere and the web app offers "Download original". Files up to 100 MB; images and scans are described by the vision model (see [Import](#import)), and anything that can't be converted (archives, audio, …) is kept and filed by its name and drop location.
- Topic reorganization is stable: a new cluster that mostly holds an existing topic's notes keeps its id and name, so folders don't jump around. Automatic reorganization runs at most once a day.
- `Skills` holds your [skills](#skills), one folder each, laid out like a skills directory (`<name>/SKILL.md`, `<name>/scripts/…`). Edit, add, move (within a skill), rename and delete files there like anywhere else; renaming a skill's folder renames the skill. Drop a skill folder into `Skills` to add it: it's a draft (shown as processing, or with what's wrong) until it holds a valid `SKILL.md`, then it becomes a skill in place. Nothing else can be moved into `Skills`, and skill files can't be moved out of their skill.

It syncs with a local knowledge file (the app runs `sixthsense serve` itself) or a SixthSense server (sign in through the browser; the app gets its own API key, revocable under **Account**).

Windows: download it from [6thsen.se/download](https://6thsen.se/download), or take `sixthsense-desktop-<version>-win-x64.zip` from a [release](../../releases): `sixthsense-desktop.exe` and `sixthsense.exe` (keep them in one folder for local mode). It isn't code-signed yet, so SmartScreen asks on first run.

```bash
# Windows: tray app, next to sixthsense.exe for local mode
dotnet publish src/desktop/windows/SixthSense.Desktop.Windows -c Release -o artifacts/desktop-win
artifacts/desktop-win/sixthsense-desktop.exe                       # settings via the tray icon
sixthsense-desktop --headless --root C:\SixthSense --local knowledge.db   # development, logs to the console
sixthsense-desktop --unregister                                    # remove the Explorer integration
```

macOS: `cd src/desktop/macos && xcodegen` (see `project.yml`), set your team for signing (File Provider extensions only load from a signed app with the App Group), and put the `osx-arm64` server build in `artifacts/` so it is bundled for local mode.

API used by both clients (item ids are escaped; skill items have ids starting with `skill`): `GET /api/v1/sync/tree` (whole file tree, ETag), `GET /sync/wait?version=` (long-poll), `GET|PUT /sync/items/{id}/content`, `POST /sync/items` (upload; `hint`, `clientId`), `PATCH /sync/items/{id}` (`parentId`, `name`), `POST /sync/folders`, `DELETE /sync/items/{id}`.

## Agents

MCP tools: `search_knowledge`, `read_note`, `list_topics`, `explore_entity`, `remember`, `update_note`, `delete_note`, `import_file`, `list_files`, `get_file`, for [skills](#skills) `list_skills`, `get_skill`, `save_skill`, `delete_skill`, `download_skills`, for [connected services](#connectors) `list_connections`, `search_connected`, `read_connected`, `save_connected`, and for [your MCP servers](#mcp-servers-gateway) `list_mcp_servers`, `call_mcp_tool` plus their own tools as `<server>__<tool>`.

- `import_file` adds a whole file (PDF, DOCX, XLSX, PPTX, images, … — see Import) either by local `path` (`serve` / stdio `mcp` only) or as `fileName` + `contentBase64` (max 25 MB; works hosted too). `replace: true` updates a previous import of the same file name. Agents saving files they made (a chart, an HTML page, a slide deck) pass a `description`, so no vision model has to work out what the file is.
- `delete_note` permanently removes a note or imported file (by id, title or file name), with its original file, chunks and entities nothing else mentions.
- `get_file` returns the original: images as image content the agent can look at, other files as an embedded resource (up to 10 MB), or written to `saveTo` on disk when running locally.
- `search_knowledge` takes `files` (note ids, titles or file names) to answer questions about specific documents; `read_note` accepts a file name and pages long documents with `offset` / `maxChars`.
- `search_connected` searches the user's connected services live (`query`, `sources` like `["mail","calendar"]`, `since` / `until` as ISO dates or `7d`, `+14d`; no query lists the newest items, upcoming events for calendars) and returns one compact line per item with a `ref` and whether it is already saved. `read_connected` returns an item in full as markdown (files converted), `save_connected` adds items to the knowledge with their origin.

Agents without MCP can use the REST API instead: [`skills/sixthsense/SKILL.md`](skills/sixthsense/SKILL.md) is an [Agent Skill](https://agentskills.io/) that teaches them how. Copy its folder into `~/.agents/skills/` (or your client's folder, such as `.claude/skills/`), or import it under [Skills](#skills) so your agents can install it from there, and set `SIXTHSENSE_URL` / `SIXTHSENSE_API_KEY`.

Claude Code: `claude mcp add sixthsense -- /path/to/sixthsense mcp /path/to/knowledge.db`
Claude Desktop (`claude_desktop_config.json`):

```json
{ "mcpServers": { "sixthsense": { "command": "C:\\tools\\sixthsense.exe", "args": ["mcp", "C:\\Users\\me\\knowledge.db"] } } }
```

HTTP MCP is served at `/mcp` (`serve` and `host`; hosted requires `Authorization: Bearer <api key>`, created under **Account** in the UI). REST API: `/api/v1/*`, OpenAPI at `/openapi/v1.json` in Development.

### Skills

**Skills** (sidebar) keeps your [Agent Skills](https://agentskills.io): folders with a `SKILL.md` (YAML frontmatter with `name` and `description`, then instructions) and optional `scripts/`, `references/` and `assets/`. Create and edit them in the app, or import skill folders, a folder of skills, `.zip` files or loose `SKILL.md` files (drop them on the page). Names and descriptions are checked against the spec; changing `name` in the frontmatter renames the skill. They are stored in the knowledge file (tables `sixthsense_skills`, `sixthsense_skill_files`), so they travel with it.

Agents manage them over MCP and install them where they are read:

- `download_skills` returns every file of the chosen skills (all by default) and tells the agent to write them to `<skills folder>/<name>/…`: `.agents/skills/` in a project or `~/.agents/skills/` for all projects (the cross-client convention), or the client's own folder such as `.claude/skills/`. If the agent doesn't know which folder the user uses, it is told to ask. Binary files come as base64. Locally, `saveTo` writes them directly (scripts made executable); a folder that exists and differs is only replaced with `overwrite: true`.
- `get_skill` reads a skill (or one of its files with `file`) without installing it; `list_skills` lists them with a `version` that changes with any file.
- `save_skill` creates or changes one (`name` + `description` + `instructions`, or a full `skillMd`; `files`, `deleteFiles`, `newName`); locally, `path` uploads a skill folder from disk. `delete_skill` removes one.

**Download all** (or `GET /api/v1/export/skills`) is a zip with a folder per skill, ready to unzip into `~/.agents/skills`. With the [desktop folder](#desktop-folder-windows--macos), they are also in its `Skills` folder.

API: `GET|POST /api/v1/skills`, `GET|PUT|DELETE /skills/{name}` (`{ "name", "description", "instructions", "skillMd", "files": [{ "path", "content" | "contentBase64" }], "deleteFiles" }`), `GET /skills/{name}/files/{path}`, `GET /skills/{name}/download` (zip), `POST /skills/import` (multipart `files`, optional `paths` with each file's relative path, `?replace=true` to overwrite skills with the same name).

### MCP servers (gateway)

**MCP servers** (sidebar, under Agents) puts the MCP servers you use behind SixthSense, so every agent connected to SixthSense can use them too, with one connection and without their credentials. Add a server by its URL (Streamable HTTP or SSE) or, when SixthSense runs on your computer, by the command that starts it (stdio, e.g. `npx -y @scope/server`). It signs in with:

- **nothing**, **headers** (an API key or `Authorization: Bearer …`), or
- **its own sign-in**: OAuth as the MCP spec describes it (discovery, dynamic client registration, PKCE). You sign in once in the browser; SixthSense keeps and refreshes the tokens, or
- **your Microsoft 365 connection** ([Connectors](#connectors)): its access token goes to the server as bearer (HTTP) or in an environment variable (a local command, `MS365_MCP_OAUTH_TOKEN` by default). That's how you bring your own Microsoft Graph MCP server, e.g. Softeria's [ms-365-mcp-server](https://github.com/Softeria/ms-365-mcp-server) (`npx -y @softeria/ms-365-mcp-server`, or `--http 3000` and `http://localhost:3000/mcp`), on top of the built-in connector. The server can do what the connection's permissions allow.

Agents see the tools next to SixthSense's own as `<server>__<tool>` (e.g. `github__create_issue`, at most 64 characters), labelled with the server's name. A server with many tools can be **on demand** instead: its tools stay out of the list, and agents find them with `list_mcp_servers` (`server` shows their input schemas) and call them with `call_mcp_tool`. Single tools can be turned off. Calls run as you, show up in [Activity](#activity) and come back as the server returns them; failures come back as tool errors the agent can read (and show on the server's page, with a local server's last output).

Servers are per user and kept in `connections.db` like connections (headers, environment variables and OAuth tokens encrypted, never in a knowledge file). Connections stay open while used and close after 10 idle minutes (local servers' processes stop). When hosted, servers can only be remote (`https://`), and SixthSense refuses to connect to private networks (localhost, 10.x, 169.254.x, …), checked after DNS on every connection; managing them needs a browser session, API keys only use them.

API: `GET|POST /api/v1/mcp-servers`, `PUT|DELETE /mcp-servers/{id}` (`{ "name", "id", "transport": "Http"|"Stdio", "url", "command", "args", "auth": "None"|"Headers"|"OAuth"|"Microsoft", "headers", "env", "exposure": "Tools"|"OnDemand", … }`; on change an empty header or variable value keeps the stored one), `PUT /mcp-servers/{id}/tools` (`{ "disabled": [...] }`), `POST /mcp-servers/{id}/refresh`, `POST /mcp-servers/{id}/sign-in` (→ `{ "url" }`).

### Activity

**Activity** (sidebar footer) shows what agents did with your knowledge: every MCP tool call (HTTP and stdio) and, when hosted, every REST call made with an API key. Each entry lists the tool or route, the client and API key that made it, its arguments, how long it took, whether it failed, the start of the result and the notes it touched (click one to open it). Under each call you can also see what SixthSense sent to your AI provider for it, and the **AI provider** filter lists all such calls, ingest and Ask included, with model, size and tokens.

The log is a table (`sixthsense_activity`) inside the knowledge file, so the stdio server and the web app share it and it's part of a `.db` export. File contents passed to `import_file` are replaced by their size, and long arguments are cut at 2,000 characters. Full results aren't stored. Desktop sync traffic and your own browser session aren't logged. When hosted, only a browser session can read or clear the log, not an API key. Entries are kept for 90 days, up to 50,000 (see [configuration](docs/configuration.md#activity-log)).

## Self-hosting

`sixthsense host` is the multi-user server. People sign in with an emailed magic link (no passwords; the first link creates the account) and get one knowledge file each. Signed-in users create API keys under **Account** for agents and MCP clients.

Signed-out visitors to `/` get the public website (`home.html` in `src/app/sixthsense`: what SixthSense is, with live demos); its buttons open the app's sign-in at `/login`. `/download` (`download.html`) is the download page for the desktop and command-line apps, for everyone; it lists the builds the release workflow uploads to `Hosted:DownloadsDir` ([downloads](docs/configuration.md#downloads)). Sign-in links (`/?login=`), the desktop app's sign-in and signed-in users get the app. `serve` (local) always opens the app.

```bash
cp .env.example .env        # fill in PublicUrl, the Resend key and AI keys
podman compose up --build   # http://localhost:8080 (or ./dev.ps1 -Container / ./dev.sh --container)
```

Podman is the local default; `docker compose up --build` works the same. On Windows and macOS start the VM first (`podman machine start`). `podman compose` needs a compose provider (`podman-compose` or `docker-compose`) on the PATH.

The image (`Dockerfile`) keeps all state in the `/data` volume: `users.db` (accounts, API-key hashes, login tokens), `users/<id>.db` (knowledge files) and `keys/` (the keys that encrypt session cookies; losing them signs everyone out). Back up the volume.

| Setting (env var) | |
|---|---|
| `SIXTHSENSE_Hosted__PublicUrl` | **Required.** Origin users reach, e.g. `https://6thsen.se`; sign-in links point here |
| `SIXTHSENSE_Email__Resend__ApiKey` | [Resend](https://resend.com) API key. Empty: links are written to the log instead |
| `SIXTHSENSE_Email__From` | Sender, e.g. `6thsense <login@6thsen.se>`. Verify the domain in Resend (SPF/DKIM records) |
| `SIXTHSENSE_Hosted__TrustProxy` | Honour `X-Forwarded-For/Proto` from any proxy (`true` in the image) |
| `SIXTHSENSE_AllowedHosts` | Host names to answer, e.g. `6thsen.se` |
| `SIXTHSENSE_Ai__*` | AI providers, as above |

Every variable, where it is used and where to get its value: [docs/configuration.md](docs/configuration.md). The hosted instance runs on MonsterASP.net: every push to `main` publishes it over SFTP once [set up](docs/configuration.md#deploying-to-monsterasp), with its settings from a git-ignored `appsettings.MonsterASP.json` stored as a GitHub secret.

Serve it over HTTPS: session cookies are `Secure`, so put a TLS-terminating proxy (Caddy, Traefik, or your PaaS router) in front. `GET /healthz` is an unauthenticated health check. Sign-in links are rate-limited (5 per minute per IP, 5 per hour per address), expire after 15 minutes and work once.

## Development

```bash
./dev.ps1        # Windows / PowerShell — or ./dev.sh on macOS, Linux, Git Bash
```

Starts the API with hot reload (`dotnet watch`, :5231, knowledge file `data/dev.db`) and the Vite dev server (:5173, proxies `/api` and `/mcp`); installs npm packages on first run. The website is at http://localhost:5173/home.html, its download page at http://localhost:5173/download. Ctrl+C stops both. Options: `./dev.ps1 -File data/other.db -NoWatch` / `./dev.sh data/other.db`. `./dev.ps1 -Hosted` / `./dev.sh --hosted` runs hosted mode instead (data in `data/hosted/`); without a Resend key the sign-in links are printed in the API log.

Or run the pieces yourself:

```bash
dotnet run --project src/api --launch-profile local   # API on :5231 using data/dev.db
npm run dev --prefix src/app/sixthsense               # UI on :5173 (proxy target: SIXTHSENSE_API, default http://127.0.0.1:5231)
dotnet test                                           # core, API (auth, sync) and desktop sync-planner tests
```

Layout: `src/core/SixthSense.Core` (storage, AI, ingest, retrieval, placement, views, connectors — the only code that touches LiteGraph), `src/api` (host, CLI, REST, MCP, auth, sync), `src/app/sixthsense` (Svelte 5 UI), `src/desktop` (`SixthSense.Sync` shared client, `windows` Cloud Files app, `macos` File Provider app), `tests/`.

## License

[MIT](LICENSE). The embedding models SixthSense downloads at runtime are not part of this repository and come under their own licenses ([built-in embeddings](docs/configuration.md#built-in-embeddings)).
