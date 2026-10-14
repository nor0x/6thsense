#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Points the Azure App Service at the container image of a commit and waits until it serves that commit.

.DESCRIPTION
  The manual counterpart of the deploy job in .github/workflows/container.yml: every push to main publishes
  ghcr.io/<owner>/<repo>:sha-<commit>, and this script switches the app to one of those images. Use it to deploy
  when the GitHub job isn't set up, to roll back to an earlier commit, or to put a slot on a specific build.

  Only the image changes. Knowledge files, users.db and the cookie keys stay on the persistent /home share, and app
  settings stay as set by ./azure-appsettings.ps1. The old container keeps answering until the new one is healthy;
  the script waits for /healthz to report the commit in its X-Revision header.

  Needs git and a logged-in Azure CLI. The commit must be on origin/main, because CI only builds images for main
  (-Force skips that check). For a public package the script also checks that the tag exists.

.EXAMPLE
  ./azure-deploy.ps1 -WhatIf               # show what would be deployed, change nothing
  ./azure-deploy.ps1                       # deploy HEAD (pushed to main)
  ./azure-deploy.ps1 -Ref 43eaf14          # roll back to an earlier commit
  ./azure-deploy.ps1 -ResourceGroup rg-sixthsense -Name sixthsense-5821 -Slot staging
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$ResourceGroup,
    [string]$Name,
    [string]$Slot,
    [string]$Ref = 'HEAD',
    [string]$Image = 'ghcr.io/nor0x/6thsense',
    [string]$SettingsFile = 'appsettings.Azure.json',
    [int]$TimeoutMinutes = 5,
    # Deploy even if the commit isn't on origin/main (its image may not exist).
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

function Invoke-Az {
    $output = & az @args
    if ($LASTEXITCODE -ne 0) { throw "az $($args[0..2] -join ' ') failed (exit code $LASTEXITCODE)." }
    $output
}

# --- Which image ------------------------------------------------------------------------------------------------

$commit = git -C $root rev-parse --verify "$Ref^{commit}"
if ($LASTEXITCODE -ne 0) { throw "Unknown commit '$Ref'." }
$subject = git -C $root log -1 --format=%s $commit
# docker/metadata-action's type=sha tag: sha-<first 7 characters>.
$tag = "sha-$($commit.Substring(0, 7))"
$reference = "${Image}:$tag"

$remote = git -C $root branch -r --contains $commit 2>$null | Where-Object { $_ -match 'origin/main$' }
if (-not $remote) {
    $message = "$($commit.Substring(0, 7)) is not on origin/main (as of the last fetch), so CI has probably not built $tag. Push it and wait for the container workflow, or pass -Force."
    if (-not $Force) { throw $message }
    Write-Warning $message
}

# Best effort: ask the registry whether the tag exists (works without credentials for public packages).
if ($Image -match '^ghcr\.io/(.+)$') {
    $repository = $Matches[1]
    try {
        $token = (Invoke-RestMethod "https://ghcr.io/token?scope=repository:${repository}:pull").token
        $manifest = Invoke-WebRequest "https://ghcr.io/v2/$repository/manifests/$tag" -Method Head -SkipHttpErrorCheck -Headers @{
            Authorization = "Bearer $token"
            Accept        = 'application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json'
        }
        if ($manifest.StatusCode -eq 404) { throw "No image $reference. CI builds one for every push to main; wait for the container workflow or push the commit." }
        if ($manifest.StatusCode -ne 200) { Write-Verbose "Not checking that $reference exists (HTTP $($manifest.StatusCode))." }
    }
    catch [System.Net.Http.HttpRequestException] {
        $status = [int]($_.Exception.StatusCode ?? 0)
        $why = if ($status -in 401, 403) { 'the package is private' } else { $_.Exception.Message }
        Write-Verbose "Not checking that $reference exists: $why."
    }
}

# --- Which app --------------------------------------------------------------------------------------------------

$settingsPath = if ([IO.Path]::IsPathRooted($SettingsFile)) { $SettingsFile } else { Join-Path $root $SettingsFile }
if ((-not $Name -or -not $ResourceGroup) -and (Test-Path $settingsPath)) {
    $appService = (Get-Content $settingsPath -Raw | ConvertFrom-Json -AsHashtable)['AppService'] ?? @{}
    if (-not $Name) { $Name = $appService['Name'] }
    if (-not $ResourceGroup) { $ResourceGroup = $appService['ResourceGroup'] }
}
if (-not $Name) { throw "No app name: pass -Name or set AppService.Name in $SettingsFile." }

& az account show -o none 2>$null
if ($LASTEXITCODE -ne 0) { throw 'The Azure CLI (az) is required and must be logged in: az login' }
if (-not $ResourceGroup) {
    $ResourceGroup = Invoke-Az webapp list --query "[?name=='$Name'].resourceGroup | [0]" -o tsv
    if (-not $ResourceGroup) { throw "App '$Name' not found in subscription '$(Invoke-Az account show --query name -o tsv)'. Pass -ResourceGroup or switch with 'az account set -s <id>'." }
}

$slotArgs = if ($Slot) { @('--slot', $Slot) } else { @() }
$target = if ($Slot) { "$Name/$Slot" } else { $Name }
$hostName = Invoke-Az webapp show -g $ResourceGroup -n $Name @slotArgs --query defaultHostName -o tsv
$current = Invoke-Az webapp config show -g $ResourceGroup -n $Name @slotArgs --query linuxFxVersion -o tsv
if ($current -notlike 'DOCKER|*') { Write-Warning "$target currently runs '$current', not a container. Deploying switches it to the image." }

Write-Host "$target ($ResourceGroup)" -ForegroundColor Cyan
Write-Host "  now:    $($current -replace '^DOCKER\|', '')"
Write-Host "  deploy: $reference  ($subject)"
if ($current -eq "DOCKER|$reference") { Write-Host 'Already running this image.' -ForegroundColor Green; exit 0 }

# --- Deploy -----------------------------------------------------------------------------------------------------

if (-not $PSCmdlet.ShouldProcess($target, "Run $reference")) { exit 0 }

$health = "https://$hostName/healthz"
# What the running container reports, to tell it apart from the new one if that one predates the X-Revision header.
$before = try { "$((Invoke-WebRequest $health -TimeoutSec 10 -SkipHttpErrorCheck).Headers['X-Revision'])" } catch { '' }

Invoke-Az webapp config container set -g $ResourceGroup -n $Name @slotArgs --container-image-name $reference -o none
Write-Host "Switched $target to $reference; waiting for it to serve $($commit.Substring(0, 7))…"
$deadline = (Get-Date).AddMinutes($TimeoutMinutes)
while ((Get-Date) -lt $deadline) {
    try {
        $response = Invoke-WebRequest $health -TimeoutSec 10 -SkipHttpErrorCheck
        $live = "$($response.Headers['X-Revision'])"
        if ($response.StatusCode -eq 200 -and $live -eq $commit) {
            Write-Host "Live: https://$hostName runs $($commit.Substring(0, 7))." -ForegroundColor Green
            exit 0
        }
        # Images built before X-Revision existed don't send it: the header disappearing means the new container answers.
        if ($response.StatusCode -eq 200 -and -not $live -and $before) {
            Write-Host "Live: https://$hostName answers without X-Revision, so it runs the new (older-style) image." -ForegroundColor Green
            exit 0
        }
        Write-Host "  still serving $(if ($live) { $live.Substring(0, [Math]::Min(7, $live.Length)) } else { 'an older build' })…"
    }
    catch { Write-Host '  not answering yet…' }
    Start-Sleep -Seconds 10
}
throw "$health did not report $($commit.Substring(0, 7)) within $TimeoutMinutes minutes. Check the log stream: az webapp log tail -g $ResourceGroup -n $Name"
