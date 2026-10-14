# Configuration

Every setting has a JSON path (as in [`appsettings.json`](../src/api/appsettings.json)) and an environment variable name: prefix `SIXTHSENSE_` and replace each `:` with `__`. For example, `Email:Resend:ApiKey` becomes `SIXTHSENSE_Email__Resend__ApiKey`.

Sources are applied in this order, and later ones win ([`AppFactory.cs:17`](../src/api/Hosting/AppFactory.cs#L17)):

1. `appsettings.json`, which ships inside the binary and the image. Only non-secret defaults belong here.
2. `~/.sixthsense/config.json`
3. `sixthsense.json` next to the knowledge file (local mode only)
4. `SIXTHSENSE_*` environment variables. This is how the container, `.env` and Azure App Service settings work.

Secrets (the Resend and AI keys) only ever go into environment variables. Never put them in `appsettings.json`, which is committed and baked into the image.

## Hosted server (`sixthsense host`)

| Environment variable | Default | Required | Used in | Where to get the value |
|---|---|---|---|---|
| `SIXTHSENSE_Hosted__PublicUrl` | – | **yes**, outside Development | Startup check [`HostedAuth.cs:37`](../src/api/Hosting/HostedAuth.cs#L37). Base URL of magic links [`AuthEndpoints.cs:110`](../src/api/Endpoints/AuthEndpoints.cs#L110). | The origin users type in the browser, with `https://` and no trailing slash. On Azure, use App Service → **Overview** → *Default domain* (`https://sixthsense-5821.azurewebsites.net`), or a domain bound under **Custom domains** (`https://6thsen.se`). |
| `SIXTHSENSE_AllowedHosts` | `*` | recommended | ASP.NET Core host filtering, built into the web host. Requests with any other `Host` header get a 400. | Host names only, with no scheme or port, separated by `;`. For example `sixthsense-5821.azurewebsites.net;6thsen.se`. Keep it in sync with `PublicUrl` and custom domains. |
| `SIXTHSENSE_Hosted__TrustProxy` | `false` (`true` in the image) | yes, behind a proxy | Forwarded headers [`HostedAuth.cs:88`](../src/api/Hosting/HostedAuth.cs#L88) | `true` on App Service: TLS ends at Azure's front end, which forwards `X-Forwarded-Proto`. Without it the app thinks requests are plain HTTP. |
| `SIXTHSENSE_Hosted__UsersFile` | `data/users.db` (`/data/users.db` in the image) | yes | [`UserDirectory.cs:34`](../src/api/Hosting/UserDirectory.cs#L34): SQLite file with accounts, API-key hashes and pending sign-in tokens | Fixed path on persistent storage. On App Service: `/home/data/users.db`. |
| `SIXTHSENSE_Hosted__KeysDir` | `data/keys` (`/data/keys` in the image) | yes | [`HostedAuth.cs:56`](../src/api/Hosting/HostedAuth.cs#L56): ASP.NET Data Protection keys that encrypt session cookies. Losing them signs everyone out. | Fixed path on persistent storage. On App Service: `/home/data/keys`. |
| `SIXTHSENSE_Storage__Root` | `data/users` (`/data/users` in the image) | yes | [`KnowledgeFileRegistry.cs:42`](../src/core/SixthSense.Core/Storage/KnowledgeFileRegistry.cs#L42): one knowledge file `<userId>.db` per user | Fixed path on persistent storage. On App Service: `/home/data/users`. |

Relative paths are resolved against the working directory (`/app` in the image). That folder is not persistent, and the app user can't write to it.

## Email (magic-link sign-in)

| Environment variable | Default | Required | Used in | Where to get the value |
|---|---|---|---|---|
| `SIXTHSENSE_Email__Resend__ApiKey` | empty | **yes**, for real sign-ins | [`HostedAuth.cs:46`](../src/api/Hosting/HostedAuth.cs#L46) picks the sender. [`Email.cs:35`](../src/api/Hosting/Email.cs#L35) sends it as the Bearer token to `api.resend.com`. **When it's empty, links are only written to the log** ([`Email.cs:50`](../src/api/Hosting/Email.cs#L50)), so nobody receives an email. | [resend.com](https://resend.com) → **API Keys** → *Create API Key*, permission *Sending access* (optionally limited to your domain). It starts with `re_` and is shown only once. |
| `SIXTHSENSE_Email__From` | `6thsense <login@6thsen.se>` | no | [`Email.cs:33`](../src/api/Hosting/Email.cs#L33) | Any address on a domain that is **verified** in Resend → **Domains** → *Add domain*. Then add the DKIM/SPF (and optional DMARC) DNS records it shows at your DNS provider and wait for *Verified*. Resend rejects mail from unverified domains (the error is in the log). An `*.azurewebsites.net` domain can't be verified, because you can't add DNS records to it. Until you have your own domain, use `6thsense <onboarding@resend.dev>`. Resend only delivers that sender's mail to the email address of your Resend account. |

## AI providers

Chat, embeddings and vision are configured separately ([`AiProviders.cs`](../src/core/SixthSense.Core/AI/AiProviders.cs)). If one is missing or broken, the error is logged and that part is switched off: no embeddings means keyword search only, no chat means no entity extraction, topic names or answers, and no vision means images and scanned pages are filed by name only. Startup logs a line like `AI chat: OpenAI gpt-6-luna; embeddings: disabled; vision: OpenAI gpt-6-luna`. Check it after deploying.

| Environment variable | Default | Used in | Where to get the value |
|---|---|---|---|
| `SIXTHSENSE_Ai__Chat__Provider` | `OpenAI` | [`AiProviders.cs:105`](../src/core/SixthSense.Core/AI/AiProviders.cs#L105) | One of `OpenAI`, `Anthropic`, `AzureFoundry`, `OpenRouter`, `Ollama`, `None` |
| `SIXTHSENSE_Ai__Chat__Model` | `gpt-6-luna` | same | Model id from the provider. For Azure Foundry, use the *deployment name*. |
| `SIXTHSENSE_Ai__Chat__ApiKey` | empty | [`AiProviders.cs:110`](../src/core/SixthSense.Core/AI/AiProviders.cs#L110), [`:138`](../src/core/SixthSense.Core/AI/AiProviders.cs#L138) | See the table below. **Required for every provider except Ollama.** |
| `SIXTHSENSE_Ai__Chat__Endpoint` | – | [`AiProviders.cs:130`](../src/core/SixthSense.Core/AI/AiProviders.cs#L130) | Only for `AzureFoundry` (required), `Ollama`, or an OpenAI-compatible proxy. Leave it unset otherwise; an empty string is not valid. |
| `SIXTHSENSE_Ai__Embeddings__Provider` | `OpenAI` | [`AiProviders.cs:116`](../src/core/SixthSense.Core/AI/AiProviders.cs#L116) | As for chat, but `Anthropic` has no embeddings API |
| `SIXTHSENSE_Ai__Embeddings__Model` | `text-embedding-3-large` | same | Changing it re-embeds every note |
| `SIXTHSENSE_Ai__Embeddings__ApiKey` | empty | same | As for chat. With the same provider it can be the same key. |
| `SIXTHSENSE_Ai__Embeddings__Endpoint` | – | same | As for chat |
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
| Ollama | none | URL of your Ollama server. It must be reachable from Azure; `localhost` won't work there. |

## Activity log

What agents (MCP, API keys) and the AI provider did with a user's knowledge is recorded in that user's knowledge file ([`ActivityLog.cs`](../src/core/SixthSense.Core/Storage/ActivityLog.cs)) and shown under **Activity** in the app. Old entries are pruned automatically.

| Environment variable | Default | Used in | Notes |
|---|---|---|---|
| `SIXTHSENSE_Activity__Enabled` | `true` | [`ActivityLog.cs`](../src/core/SixthSense.Core/Storage/ActivityLog.cs) | `false` stops recording. Existing entries stay until cleared in the app. |
| `SIXTHSENSE_Activity__RetentionDays` | `90` | same | Entries older than this are deleted |
| `SIXTHSENSE_Activity__MaxEntries` | `50000` | same | Only the newest entries per knowledge file are kept |

## Azure App Service platform settings

These aren't read by SixthSense itself.

| Setting | Value | Why |
|---|---|---|
| `WEBSITES_PORT` | `8080` | Tells App Service which container port to route traffic to |
| `WEBSITES_ENABLE_APP_SERVICE_STORAGE` | `true` | Mounts the persistent `/home` share into the container. Without it, all data is lost on restart. |
| `ASPNETCORE_HTTP_PORTS` | `8080` | Kestrel's port. The image already sets it, so this is only explicit. |

Note: `/home` is a network share (Azure Storage). That's fine for a small number of users. If you see SQLite locking errors under load, move the data to a Premium plan or a dedicated Azure Files mount.

## Deploying the settings to Azure

[`azure-appsettings.ps1`](../azure-appsettings.ps1) builds every setting above from `src/api/appsettings.json` (defaults) plus `appsettings.Azure.json` (Azure paths and secrets; git-ignored and never copied into the image), checks them, and sets them with the Azure CLI:

```powershell
az login
./azure-appsettings.ps1            # first run creates appsettings.Azure.json from the example; fill in ResourceGroup and the keys
./azure-appsettings.ps1 -WhatIf    # shows each setting (new/changed/same, secrets masked) and changes nothing
./azure-appsettings.ps1            # apply; the app restarts
./azure-appsettings.ps1 -Prune     # also remove SIXTHSENSE_* settings that are no longer in the files
```

If the app isn't found, `az` is pointed at another subscription. Switch with `az account set -s <subscription>`.

### Pitfall: Git Bash rewrites paths

Running `az webapp config appsettings set --settings SIXTHSENSE_Hosted__KeysDir=/home/data/keys` from Git Bash (including the copies bundled with Fork or VS Code) stores `C:/Program Files/Git/home/data/keys`. MSYS rewrites anything that looks like a POSIX path into a Windows path. Inside the Linux container that becomes a relative path under `/app`, which is not persistent. Use the script, PowerShell, or `MSYS_NO_PATHCONV=1 az …`.

## Deploying on every push

The `deploy` job in [`container.yml`](../.github/workflows/container.yml) runs after every push to `main`. It waits for the image build, points the App Service at `ghcr.io/nor0x/6thsense:sha-<commit>` and polls `/healthz` until the new container answers. The App Service's *Deployment Center* then shows which commit is live. To roll back, open an older run of the workflow and use *Re-run jobs → deploy*.

[`azure-deploy.ps1`](../azure-deploy.ps1) does the same from your machine with the Azure CLI. Use it before the job is set up, or to roll back without going through GitHub. It points the App Service (`AppService` in `appsettings.Azure.json`, or `-Name` / `-ResourceGroup`) at a commit's image and waits until `/healthz` reports that commit. The commit must be on `origin/main`, since CI only builds images for `main`.

```powershell
./azure-deploy.ps1 -WhatIf          # show what's running and what would be deployed
./azure-deploy.ps1                  # deploy HEAD (pushed to main)
./azure-deploy.ps1 -Ref 43eaf14     # roll back to an earlier commit
```

The job only swaps the image. App settings stay with `azure-appsettings.ps1` (above), so secrets never pass through GitHub. Until `AZURE_CLIENT_ID` is set, the job is skipped.

One-time setup, in PowerShell (`az login` first). GitHub signs in to Azure with OIDC, so there's no password or secret to rotate:

```powershell
$rg = 'rg-sixthsense'; $app = 'sixthsense-5821'; $repo = 'nor0x/6thsense'

# An Entra app that may only change this one App Service
$appId = az ad app create --display-name sixthsense-deploy --query appId -o tsv
az ad sp create --id $appId
az role assignment create --assignee $appId --role 'Website Contributor' --scope (az webapp show -g $rg -n $app --query id -o tsv)

# Trust GitHub Actions runs of this repo's "production" environment. The repo uses immutable subject claims
# (repo:nor0x@<owner-id>/6thsense@<repo-id>:...), so ask GitHub for the prefix instead of writing "repo:nor0x/6thsense".
$prefix = gh api "repos/$repo/actions/oidc/customization/sub" --jq .sub_claim_prefix
@{ name = 'github-production'; issuer = 'https://token.actions.githubusercontent.com'
   subject = "${prefix}:environment:production"; audiences = @('api://AzureADTokenExchange') } |
  ConvertTo-Json | Set-Content fic.json
az ad app federated-credential create --id $appId --parameters '@fic.json'; Remove-Item fic.json

# Repository variables the job reads (IDs, not secrets)
gh variable set AZURE_CLIENT_ID --repo $repo --body $appId
gh variable set AZURE_TENANT_ID --repo $repo --body (az account show --query tenantId -o tsv)
gh variable set AZURE_SUBSCRIPTION_ID --repo $repo --body (az account show --query id -o tsv)
gh variable set AZURE_WEBAPP_NAME --repo $repo --body $app
```

Without `gh`, set the four variables under GitHub → **Settings** → *Secrets and variables* → **Actions** → *Variables*. The first run creates the `production` environment. Under **Settings** → *Environments* you can add required reviewers there, if a push to `main` shouldn't go live without approval.

If the App Service ran a code deploy before (runtime stack `DOTNETCORE`), clear its startup command before the first container deploy: `az resource update --ids (az webapp show -g $rg -n $app --query id -o tsv)/config/web --set properties.appCommandLine=""`. App Service appends the startup command to the image's `ENTRYPOINT`, so a leftover `dotnet sixthsense.dll host` makes the container exit on startup.

The deploy job waits until `/healthz` returns this commit in its `X-Revision` header, so it doesn't pass on the old container while the new one is still starting. Images built before this header existed don't send it. Re-running `deploy` for one of those still swaps the image, but the job then fails its health check.

The App Service pulls the image itself. If the GitHub package is private, give it a token with `read:packages`: `az webapp config container set -g $rg -n $app --container-registry-url https://ghcr.io --container-registry-user <github-user> --container-registry-password <token>`. Or make the package public under GitHub → **Packages** → *6thsense* → *Package settings*.
