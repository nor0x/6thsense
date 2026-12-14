# Configuration

Every setting has a JSON path (as in [`appsettings.json`](../src/api/appsettings.json)) and an environment variable name: prefix `SIXTHSENSE_` and replace each `:` with `__`. For example, `Email:Resend:ApiKey` becomes `SIXTHSENSE_Email__Resend__ApiKey`.

Sources are applied in this order, and later ones win ([`AppFactory.cs:17`](../src/api/Hosting/AppFactory.cs#L17)):

1. `appsettings.json`, which ships inside the binary and the image. Only non-secret defaults belong here. In the Production environment, `appsettings.Production.json` next to the binary follows; MonsterASP gets its settings this way ([below](#deploying-to-monsterasp)).
2. `~/.sixthsense/config.json`
3. `sixthsense.json` next to the knowledge file (local mode only)
4. `SIXTHSENSE_*` environment variables. This is how the container and `.env` work.

Secrets (the Resend and AI keys) only ever go into environment variables or a settings file that exists only on the server. Never put them in `appsettings.json`, which is committed and baked into the binary and the image.

## Hosted server (`sixthsense host`)

| Environment variable | Default | Required | Used in | Where to get the value |
|---|---|---|---|---|
| `SIXTHSENSE_Hosted__PublicUrl` | – | **yes**, outside Development | Startup check [`HostedAuth.cs:37`](../src/api/Hosting/HostedAuth.cs#L37). Base URL of magic links [`AuthEndpoints.cs:110`](../src/api/Endpoints/AuthEndpoints.cs#L110). | The origin users type in the browser, with `https://` and no trailing slash. For example `https://6thsen.se`, or the site address MonsterASP assigns. |
| `SIXTHSENSE_AllowedHosts` | `*` | recommended | ASP.NET Core host filtering, built into the web host. Requests with any other `Host` header get a 400. | Host names only, with no scheme or port, separated by `;`. For example `6thsen.se;www.6thsen.se`. Keep it in sync with `PublicUrl` and custom domains. |
| `SIXTHSENSE_Hosted__TrustProxy` | `false` (`true` in the image) | yes, behind a proxy | Forwarded headers [`HostedAuth.cs:88`](../src/api/Hosting/HostedAuth.cs#L88) | `true` when a reverse proxy terminates TLS and forwards `X-Forwarded-Proto` (the container setup); without it the app thinks requests are plain HTTP. `false` on MonsterASP, where IIS terminates TLS itself. |
| `SIXTHSENSE_Hosted__UsersFile` | `data/users.db` (`/data/users.db` in the image) | yes | [`UserDirectory.cs:34`](../src/api/Hosting/UserDirectory.cs#L34): SQLite file with accounts, API-key hashes and pending sign-in tokens | Fixed path on persistent storage. On MonsterASP: `../data/users.db`. |
| `SIXTHSENSE_Hosted__KeysDir` | `data/keys` (`/data/keys` in the image) | yes | [`HostedAuth.cs:56`](../src/api/Hosting/HostedAuth.cs#L56): ASP.NET Data Protection keys that encrypt session cookies. Losing them signs everyone out. | Fixed path on persistent storage. On MonsterASP: `../data/keys`. |
| `SIXTHSENSE_Storage__Root` | `data/users` (`/data/users` in the image) | yes | [`KnowledgeFileRegistry.cs:42`](../src/core/SixthSense.Core/Storage/KnowledgeFileRegistry.cs#L42): one knowledge file `<userId>.db` per user | Fixed path on persistent storage. On MonsterASP: `../data/users`. |
| `SIXTHSENSE_Hosted__DownloadsDir` | `data/downloads` (`/data/downloads` in the image) | no | [`AppFactory.cs`](../src/api/Hosting/AppFactory.cs) `MapDownloads`: served at `/downloads` for the [download page](#downloads) | A folder the release workflow (or you) can upload to. On MonsterASP: `../downloads`. Created at startup if it's missing. |

Relative paths are resolved against the working directory (`/app` in the image, `wwwroot` on MonsterASP). In the image that folder is not persistent, and the app user can't write to it.

## Email (magic-link sign-in)

| Environment variable | Default | Required | Used in | Where to get the value |
|---|---|---|---|---|
| `SIXTHSENSE_Email__Resend__ApiKey` | empty | **yes**, for real sign-ins | [`HostedAuth.cs:46`](../src/api/Hosting/HostedAuth.cs#L46) picks the sender. [`Email.cs:35`](../src/api/Hosting/Email.cs#L35) sends it as the Bearer token to `api.resend.com`. **When it's empty, links are only written to the log** ([`Email.cs:50`](../src/api/Hosting/Email.cs#L50)), so nobody receives an email. | [resend.com](https://resend.com) → **API Keys** → *Create API Key*, permission *Sending access* (optionally limited to your domain). It starts with `re_` and is shown only once. |
| `SIXTHSENSE_Email__From` | `6thsense <login@6thsen.se>` | no | [`Email.cs:33`](../src/api/Hosting/Email.cs#L33) | Any address on a domain that is **verified** in Resend → **Domains** → *Add domain*. Then add the DKIM/SPF (and optional DMARC) DNS records it shows at your DNS provider and wait for *Verified*. Resend rejects mail from unverified domains (the error is in the log). A hosting provider's subdomain can't be verified, because you can't add DNS records to it. Until you have your own domain, use `6thsense <onboarding@resend.dev>`. Resend only delivers that sender's mail to the email address of your Resend account. |

## AI providers

Chat, embeddings and vision are configured separately ([`AiProviders.cs`](../src/core/SixthSense.Core/AI/AiProviders.cs)). If one is missing or broken, the error is logged and that part is switched off: no embeddings means keyword search only, no chat means no entity extraction, topic names or answers, and no vision means images and scanned pages are filed by name only. Startup logs a line like `AI chat: OpenAI gpt-6-luna; embeddings: disabled; vision: OpenAI gpt-6-luna`. Check it after deploying.

Locally (`serve`, `mcp`, `reindex`, the desktop app), embeddings without an API key use the [built-in model](#built-in-embeddings) instead of switching off.

| Environment variable | Default | Used in | Where to get the value |
|---|---|---|---|
| `SIXTHSENSE_Ai__Chat__Provider` | `OpenAI` | [`AiProviders.cs:105`](../src/core/SixthSense.Core/AI/AiProviders.cs#L105) | One of `OpenAI`, `Anthropic`, `AzureFoundry`, `OpenRouter`, `Ollama`, `None` |
| `SIXTHSENSE_Ai__Chat__Model` | `gpt-6-luna` | same | Model id from the provider. For Azure Foundry, use the *deployment name*. |
| `SIXTHSENSE_Ai__Chat__ApiKey` | empty | [`AiProviders.cs:110`](../src/core/SixthSense.Core/AI/AiProviders.cs#L110), [`:138`](../src/core/SixthSense.Core/AI/AiProviders.cs#L138) | See the table below. **Required for every provider except Ollama.** |
| `SIXTHSENSE_Ai__Chat__Endpoint` | – | [`AiProviders.cs:130`](../src/core/SixthSense.Core/AI/AiProviders.cs#L130) | Only for `AzureFoundry` (required), `Ollama`, or an OpenAI-compatible proxy. Leave it unset otherwise; an empty string is not valid. |
| `SIXTHSENSE_Ai__Embeddings__Provider` | `OpenAI` (locally without a key: `Local`) | [`AiProviders.cs`](../src/core/SixthSense.Core/AI/AiProviders.cs) `CreateEmbeddings` | As for chat, plus `Local` ([built-in](#built-in-embeddings)). `Anthropic` has no embeddings API. `None` switches embeddings off, locally too. |
| `SIXTHSENSE_Ai__Embeddings__Model` | `text-embedding-3-large` | same | Changing it re-embeds every note. `Local` runs `embeddinggemma-2` (the default) or `embeddinggemma-300m`. |
| `SIXTHSENSE_Ai__Embeddings__ApiKey` | empty | same | As for chat. With the same provider it can be the same key. `Local` needs none. |
| `SIXTHSENSE_Ai__Embeddings__Endpoint` | – | same | As for chat. For `Local`: a folder holding the model files (offline installs, no download), or the URL of a mirror. |
| `SIXTHSENSE_Ai__Vision__Provider` | `None` (= use the chat model) | [`AiProviders.cs:87`](../src/core/SixthSense.Core/AI/AiProviders.cs#L87) | A separate model for describing images, e.g. a cheaper one. Unset, the chat model does it; it must accept images (all current OpenAI, Anthropic and Azure chat models do; with Ollama pick a vision model such as `llama3.2-vision`). |
| `SIXTHSENSE_Ai__Vision__Model`, `__ApiKey`, `__Endpoint` | – | same | As for chat |
| `SIXTHSENSE_Ai__Vision__Enabled` | `true` | same | `false` never sends images to a provider. Images and scans are then kept and filed by name only. |
| `SIXTHSENSE_Ai__Vision__MaxImagesPerFile` | `20` | [`VisualExtractor.cs`](../src/core/SixthSense.Core/Ingest/VisualExtractor.cs) | At most this many images per file are described (in document order) |
| `SIXTHSENSE_Ai__Vision__MinImageArea` | `40000` | same | Images smaller than this (width × height in pixels) are skipped, as are those Xberg classifies as logos, icons or decoration |
| `SIXTHSENSE_Ai__Vision__MaxImageBytes` | `4000000` | same | Larger images are re-encoded as JPEG, and skipped if still larger |

Every image sent to the vision provider shows up in **Activity** as `chat:describe`, with its type and size (never its content). Descriptions are stored with the note, so a new version of a file only sends the images that changed.

| Provider | API key from | Endpoint |
|---|---|---|
| OpenAI | [platform.openai.com/api-keys](https://platform.openai.com/api-keys) → *Create new secret key* (`sk-…`; the project needs billing) | – |
| Anthropic (chat only) | [console.anthropic.com](https://console.anthropic.com) → **Settings → API Keys** (`sk-ant-…`) | – |
| AzureFoundry | Azure portal → your Azure OpenAI / AI Foundry resource → **Keys and Endpoint** → *KEY 1* | Same page, e.g. `https://<resource>.openai.azure.com` (`/openai/v1` is appended automatically) |
| OpenRouter | [openrouter.ai/settings/keys](https://openrouter.ai/settings/keys) (`sk-or-…`) | Defaults to `https://openrouter.ai/api/v1` |
| Ollama | none | URL of your Ollama server. It must be reachable from the server; `localhost` won't work there. |
| Local (embeddings only) | none | Optional: a folder with the model files, or a mirror URL |

### Built-in embeddings

The `Local` provider runs Google's EmbeddingGemma (int8 ONNX, 768 dimensions) inside SixthSense with ONNX Runtime, on the CPU ([`LocalEmbeddings.cs`](../src/core/SixthSense.Core/AI/LocalEmbeddings.cs)). Nothing leaves the computer, and nothing else needs to be installed. Locally it is used automatically when the embeddings provider has no API key. On a server it is used only when `Provider` is `Local`.

| `Model` | | Context | Download | License |
|---|---|---|---|---|
| `embeddinggemma-2` (default) | [EmbeddingGemma 2](https://huggingface.co/google/embeddinggemma-2), text model (270M parameters). Better on multilingual text and code. | 8,192 tokens | ~320 MB | Apache 2.0 |
| `embeddinggemma-300m` | The first [EmbeddingGemma](https://ai.google.dev/gemma/docs/embeddinggemma) (300M parameters) | 2,048 tokens | ~310 MB | [Gemma Terms of Use](https://ai.google.dev/gemma/terms) |

- **First use** downloads the model once from Hugging Face into `~/.sixthsense/models/<model>`. The ONNX files come from [`onnx-community`](https://huggingface.co/onnx-community/embeddinggemma-2-ONNX), and for EmbeddingGemma 2 the tokenizer comes from Google's repository. Everything is pinned to one revision and checked against its SHA-256 hashes. The log shows the progress. Until the model is loaded, search uses keywords only, and new notes are embedded once it is.
- **Offline**: copy `tokenizer.model`, `model_quantized.onnx` and `model_quantized.onnx_data` into a folder, and set `Ai:Embeddings:Endpoint` to it. The two ONNX files are in the repository's `onnx/` folder. Take the tokenizer from the same repository, or, for EmbeddingGemma 2, from `google/embeddinggemma-2`. Set `Model` to match. A URL that serves the same three file names works as a mirror.
- Switching models, or to or from `Local`, re-embeds every note, as for any other model change.
- Only text is embedded. EmbeddingGemma 2's image, video and audio encoders aren't downloaded.

## Connectors

Connected services ([readme](../readme.md#connectors)) need an app registration with the service. Without one, **Connectors** shows the service as *not set up* and nothing else changes. Connection tokens are encrypted with ASP.NET Data Protection: with the `Hosted:KeysDir` keys when hosted (losing them means everyone connects again), with `~/.sixthsense/keys` locally (protected by DPAPI on Windows).

| Environment variable | Default | Used in | Notes |
|---|---|---|---|
| `SIXTHSENSE_Connectors__Microsoft__ClientId` | empty (off) | [`MicrosoftGraphConnector.cs`](../src/core/SixthSense.Core/Connectors/MicrosoftGraphConnector.cs) | *Application (client) ID* of the app registration, below |
| `SIXTHSENSE_Connectors__Microsoft__ClientSecret` | empty | same | Client secret of a *Web* redirect URI (hosted). Leave it empty for a public client (*Mobile and desktop* redirect URI, PKCE only), the usual choice for `serve` on your own computer |
| `SIXTHSENSE_Connectors__Microsoft__Tenant` | `common` | same | `common` (work, school and personal accounts), `organizations`, `consumers`, or your tenant id to allow only your organization |
| `SIXTHSENSE_Connectors__Microsoft__Scopes` | `offline_access openid profile email User.Read Mail.Read Calendars.Read Files.Read.All Notes.Read Tasks.Read` | same | Delegated Microsoft Graph permissions it asks for. All read-only, and none needs admin consent, though an organization can require it |
| `SIXTHSENSE_Connectors__Microsoft__RedirectUri` | derived | [`ConnectorEndpoints.cs`](../src/api/Endpoints/ConnectorEndpoints.cs) | Hosted: `<PublicUrl>/api/v1/connectors/microsoft/callback`. Local: `http://localhost:<port>/api/v1/connectors/microsoft/callback` (127.0.0.1 is sent as localhost). Set it only if that isn't the address people use |
| `SIXTHSENSE_Connectors__Microsoft__Authority`, `__GraphUrl` | `https://login.microsoftonline.com`, `https://graph.microsoft.com/v1.0` | same | For national clouds, e.g. `https://login.microsoftonline.us` and `https://graph.microsoft.us/v1.0` |
| `SIXTHSENSE_Connectors__File` | `connections.db` next to `Hosted:UsersFile`; `~/.sixthsense/connections.db` locally | [`ConnectionStore.cs`](../src/core/SixthSense.Core/Connectors/ConnectionStore.cs) | Who connected what, with encrypted tokens. Never inside a knowledge file |

Personal Microsoft accounts (Outlook.com, Hotmail, Live, OneDrive personal) work like work and school accounts, as long as the app registration allows them (step 1 below) and `Tenant` is `common` or `consumers`. Every permission it asks for is available to personal accounts. Where personal accounts behave differently, the connector does the work itself: mail is searched by plain words with the dates applied afterwards (Outlook.com ignores `received>=` and similar in searches), OneNote titles and open To Do tasks are matched by SixthSense when Graph won't filter them, and without keywords OneDrive lists its newest files once Microsoft's "recent files" list is gone (it is being retired in November 2026).

### Registering the app in Microsoft Entra ID

1. [Azure portal](https://portal.azure.com) → **Microsoft Entra ID** → **App registrations** → *New registration*. Name it (people see it when they sign in, e.g. *6thsense*), and under *Supported account types* pick **Accounts in any organizational directory and personal Microsoft accounts** (that matches `Tenant=common`).
2. Add the redirect URI:
   - Hosted: platform **Web**, `https://6thsen.se/api/v1/connectors/microsoft/callback` (your `PublicUrl`). Then **Certificates & secrets** → *New client secret*, and put its *Value* (not the ID) in `ClientSecret`. Secrets expire; note the date.
   - Local (`sixthsense serve`): platform **Mobile and desktop applications**, custom URI `http://localhost/api/v1/connectors/microsoft/callback`. Microsoft ignores the port for `localhost`, so it works with any `-p`. No secret.
   - Development: the local URI covers the Vite dev server too (`./dev.sh` signs in through `http://localhost:5173`).
3. **API permissions** → *Add a permission* → **Microsoft Graph** → *Delegated permissions*: `offline_access`, `User.Read`, `Mail.Read`, `Calendars.Read`, `Files.Read.All`, `Notes.Read`, `Tasks.Read`. (Users consent when they connect; an admin can *Grant admin consent* for an organization.)
4. Copy the *Application (client) ID* from **Overview** into `Connectors:Microsoft:ClientId` (and the secret, hosted). Locally, in `~/.sixthsense/config.json`:

   ```json
   { "Connectors": { "Microsoft": { "ClientId": "00000000-0000-0000-0000-000000000000" } } }
   ```

## MCP gateway

Users add their own MCP servers under **MCP servers** ([readme](../readme.md#mcp-servers-gateway)); they are stored with their connections ([`McpServerStore.cs`](../src/core/SixthSense.Core/Gateway/McpServerStore.cs), in `Connectors:File`) and run by [`McpGateway.cs`](../src/api/Gateway/McpGateway.cs).

| Environment variable | Default | Notes |
|---|---|---|
| `SIXTHSENSE_Gateway__MaxServers` | `25` | Servers per user |
| `SIXTHSENSE_Gateway__AllowPrivateNetworks` | `true` locally, `false` hosted | Hosted servers refuse to connect to loopback, private, link-local (cloud metadata) and other non-public addresses, checked after DNS on every connection and redirect. Only set it to `true` on a server whose network has nothing to protect |
| `SIXTHSENSE_Gateway__CallTimeoutSeconds` | `120` | Longest a forwarded tool call may take |
| `SIXTHSENSE_Gateway__IdleMinutes` | `10` | Connections (and local servers' processes) unused this long are closed |

Local commands (stdio servers) only run with `sixthsense serve` and `sixthsense mcp`, never when hosted. They start with the user's environment plus the variables they entered, so the tools they need (`npx`, `uvx`, `docker`, …) must be on the `PATH`.

OAuth sign-ins register SixthSense with the server's authorization server (dynamic client registration) under the redirect URI `<PublicUrl>/api/v1/mcp-servers/oauth/callback` (`http://localhost:<port>/…` locally). Servers that don't support registration need a pre-registered client: enter its id (and secret) under *Advanced* when adding the server.

`Connectors:KeysDir` sets where the local Data Protection keys go (default `~/.sixthsense/keys`).

## Activity log

What agents (MCP, API keys) and the AI provider did with a user's knowledge is recorded in that user's knowledge file ([`ActivityLog.cs`](../src/core/SixthSense.Core/Storage/ActivityLog.cs)) and shown under **Activity** in the app. Old entries are pruned automatically.

| Environment variable | Default | Used in | Notes |
|---|---|---|---|
| `SIXTHSENSE_Activity__Enabled` | `true` | [`ActivityLog.cs`](../src/core/SixthSense.Core/Storage/ActivityLog.cs) | `false` stops recording. Existing entries stay until cleared in the app. |
| `SIXTHSENSE_Activity__RetentionDays` | `90` | same | Entries older than this are deleted |
| `SIXTHSENSE_Activity__MaxEntries` | `50000` | same | Only the newest entries per knowledge file are kept |

## Deploying to MonsterASP

[`deploy.yml`](../.github/workflows/deploy.yml) runs after every push to `main` that touches `src/` (except the desktop apps) or `tests/`, and on demand (*Actions* → **deploy** → *Run workflow*). It runs the tests, publishes the server framework-dependent, uploads it over SFTP to `/wwwroot` while an `app_offline.htm` keeps IIS from locking the files, and then polls `/healthz` until it returns this commit in its `X-Revision` header. To roll back, open an older run of the workflow and use *Re-run all jobs*.

The workflow writes two files into the release:

- `web.config`, which starts `dotnet sixthsense.dll host` in-process. Without the `host` argument the binary would start the local single-user app.
- `appsettings.Production.json` (the site runs in the Production environment, so it is loaded on top of `appsettings.json`). It is the `APPSETTINGS_PRODUCTION` secret merged over these defaults, plus `Revision` (the commit):

| Setting | Default | |
|---|---|---|
| `Storage:Root` | `../data/users` | Knowledge files, one per user |
| `Hosted:UsersFile` | `../data/users.db` | Accounts, API-key hashes, sign-in tokens |
| `Hosted:KeysDir` | `../data/keys` | Cookie keys. Losing them signs everyone out. |
| `Hosted:DownloadsDir` | `../downloads` | The desktop and command-line builds for [/download](#downloads) |
| `Hosted:TrustProxy` | `false` | IIS terminates TLS itself, so there is no proxy to trust |

Relative paths resolve against `wwwroot`, so the data sits in a `data` folder next to it, where deploys never touch it. Back it up over SFTP. If the site can't write there (startup fails with *access denied*), set the three paths to `App_Data/...` in the secret instead; IIS never serves that folder and the upload doesn't delete it.

### One-time setup

Secrets of the `production` environment (GitHub → **Settings** → *Environments* → **production** → *Environment secrets*). Under *Deployment branches and tags* only `main` and tags `v*` may use it, so a workflow on any other branch can't read them.

| Secret | Value |
|---|---|
| `MONSTERASP_HOST` | SFTP host from the MonsterASP control panel (your site's FTP/SFTP access) |
| `MONSTERASP_USERNAME` | SFTP user from the same page |
| `MONSTERASP_PASSWORD` | Its password |
| `APPSETTINGS_PRODUCTION` | The production settings as JSON: `Hosted:PublicUrl` (required), `AllowedHosts`, the Resend key, the AI keys and the connector app registrations. Any setting from this page can go here. |

Keep the production settings in `appsettings.MonsterASP.json` (git-ignored; copy [`appsettings.MonsterASP.example.json`](../appsettings.MonsterASP.example.json)) and upload it with:

```bash
gh secret set APPSETTINGS_PRODUCTION --env production < appsettings.MonsterASP.json
```

PowerShell has no `<` redirection, so pipe the file in instead:

```powershell
Get-Content -Raw appsettings.MonsterASP.json | gh secret set APPSETTINGS_PRODUCTION --env production
```

The next deploy picks up the change. Under **Settings** → *Environments* → **production** you can also add required reviewers, if a push to `main` shouldn't go live without approval. Forks skip the deploy.

### Downloads

The download page (`/download`, `download.html` in `src/app/sixthsense`) links to the builds in `Hosted:DownloadsDir`, served at `/downloads`.

[`release.yml`](../.github/workflows/release.yml) fills the folder: pushing a tag `v*` builds the desktop app and the command-line app, creates the GitHub release, and its *downloads* job uploads the archives over SFTP to `/downloads` (next to `/wwwroot` and `/data`) with the same `MONSTERASP_*` secrets as the deploy. It uploads the archives first, then `latest.json`, which the page reads, and then removes the previous release's archives. Without the secrets the job only writes `latest.json` into its log.

```json
{ "version": "1.2.0", "published": "2026-10-20T15:00:00Z",
  "files": [{ "file": "sixthsense-desktop-v1.2.0-win-x64.zip", "size": 90177536, "sha256": "06e5…" }] }
```

The page recognises a build by its file name: `sixthsense-desktop-<tag>-<rid>.zip` is the desktop app, `sixthsense-<tag>-<rid>.zip|tar.gz` the command-line app (`<rid>`: `win-x64`, `osx-arm64`, `linux-x64`, …). A platform appears as soon as a release contains it (the Mac app, for example). Self-hosted, put the same files and a `latest.json` into the folder yourself.

### When the site doesn't start

IIS shows a generic *500.30* page. Set `stdoutLogEnabled="true"` in `/wwwroot/web.config` over SFTP (saving it restarts the app), reload the site and read `/wwwroot/logs/stdout_*.log`. Turn it off again afterwards; the next deploy resets it anyway.
