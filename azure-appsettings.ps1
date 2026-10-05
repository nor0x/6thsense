#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Pushes SixthSense's configuration to an Azure App Service as app settings (SIXTHSENSE_* environment variables).

.DESCRIPTION
  Reads the defaults from src/api/appsettings.json, overlays appsettings.Azure.json (git-ignored: Azure paths and
  secrets; template appsettings.Azure.example.json), flattens the result to SIXTHSENSE_<Section>__<Key> names and
  sets them with `az webapp config appsettings set`. Empty values are skipped, so a blank key never overrides
  anything. The settings travel as a JSON file, so shells can't rewrite them (Git Bash turns /home/... into
  C:/.../home/...; cmd treats the < > in Email:From as redirection). Every variable is explained in docs/configuration.md.

  Changing app settings restarts the app.

.EXAMPLE
  ./azure-appsettings.ps1 -WhatIf          # show what would be set (secrets masked), change nothing
  ./azure-appsettings.ps1                  # apply
  ./azure-appsettings.ps1 -Prune           # also delete SIXTHSENSE_* settings that are not in the files
  ./azure-appsettings.ps1 -ResourceGroup rg-sixthsense -Name sixthsense-5821 -Slot staging
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$ResourceGroup,
    [string]$Name,
    [string]$Slot,
    [string]$SettingsFile = 'appsettings.Azure.json',
    [switch]$Prune
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# Configuration sections the app binds; everything else (Logging) stays in the image's appsettings.json.
$sections = 'AllowedHosts', 'Storage', 'Hosted', 'Email', 'Ai'
# App Service platform settings for the container (see docs/configuration.md).
$platform = [ordered]@{
    WEBSITES_PORT                       = '8080'
    WEBSITES_ENABLE_APP_SERVICE_STORAGE = 'true'
    ASPNETCORE_HTTP_PORTS               = '8080'
}

function Invoke-Az {
    $output = & az @args
    if ($LASTEXITCODE -ne 0) { throw "az $($args[0..2] -join ' ') failed (exit code $LASTEXITCODE)." }
    $output
}

function Merge-Settings([System.Collections.IDictionary]$Base, [System.Collections.IDictionary]$Overlay) {
    foreach ($key in $Overlay.Keys) {
        if ($Base[$key] -is [System.Collections.IDictionary] -and $Overlay[$key] -is [System.Collections.IDictionary]) {
            Merge-Settings $Base[$key] $Overlay[$key]
        }
        else { $Base[$key] = $Overlay[$key] }
    }
}

function ConvertTo-EnvSettings($Value, [string]$Prefix, [System.Collections.IDictionary]$Into) {
    if ($Value -is [System.Collections.IDictionary]) {
        foreach ($key in $Value.Keys) { ConvertTo-EnvSettings $Value[$key] "${Prefix}__$key" $Into }
    }
    elseif ($Value -is [System.Collections.IList] -and $Value -isnot [string]) {
        for ($i = 0; $i -lt $Value.Count; $i++) { ConvertTo-EnvSettings $Value[$i] "${Prefix}__$i" $Into }
    }
    elseif ($null -ne $Value -and "$Value" -ne '') {
        $Into[$Prefix] = if ($Value -is [bool]) { "$Value".ToLowerInvariant() } else { "$Value" }
    }
}

function Hide-Secret([string]$SettingName, [string]$Value) {
    if ($SettingName -notmatch 'ApiKey|Secret|Password') { return $Value }
    if ($Value.Length -le 8) { return '********' }
    "$($Value.Substring(0, 4))…($($Value.Length) chars)"
}

# --- Load and merge ---------------------------------------------------------------------------------------------

$settingsPath = if ([IO.Path]::IsPathRooted($SettingsFile)) { $SettingsFile } else { Join-Path $root $SettingsFile }
if (-not (Test-Path $settingsPath)) {
    Copy-Item (Join-Path $root 'appsettings.Azure.example.json') $settingsPath
    Write-Host "Created $settingsPath from appsettings.Azure.example.json. Fill in the resource group and keys, then run this again." -ForegroundColor Yellow
    exit 1
}

$config = Get-Content (Join-Path $root 'src/api/appsettings.json') -Raw | ConvertFrom-Json -AsHashtable
$overlay = Get-Content $settingsPath -Raw | ConvertFrom-Json -AsHashtable
$appService = $overlay['AppService'] ?? @{}
$overlay.Remove('AppService')
Merge-Settings $config $overlay

if (-not $Name) { $Name = $appService['Name'] }
if (-not $ResourceGroup) { $ResourceGroup = $appService['ResourceGroup'] }
if (-not $Name) { throw "No app name: pass -Name or set AppService.Name in $SettingsFile." }

$desired = [ordered]@{}
foreach ($section in $sections) {
    if ($config.Contains($section)) { ConvertTo-EnvSettings $config[$section] "SIXTHSENSE_$section" $desired }
}
foreach ($key in $platform.Keys) { $desired[$key] = $platform[$key] }

# --- Validate ---------------------------------------------------------------------------------------------------

$warnings = [System.Collections.Generic.List[string]]::new()
foreach ($key in $desired.Keys) {
    if ($desired[$key] -match '^[A-Za-z]:[\\/]') { $warnings.Add("$key is a Windows path ($($desired[$key])); the container runs Linux.") }
}
foreach ($key in 'SIXTHSENSE_Storage__Root', 'SIXTHSENSE_Hosted__UsersFile', 'SIXTHSENSE_Hosted__KeysDir') {
    if ($desired[$key] -notlike '/home/*') { $warnings.Add("$key ($($desired[$key])) is not under /home, which is the only persistent storage on App Service.") }
}
$publicUrl = $desired['SIXTHSENSE_Hosted__PublicUrl']
if (-not $publicUrl) { $warnings.Add('SIXTHSENSE_Hosted__PublicUrl is empty; the app refuses to start in hosted mode without it.') }
elseif ($publicUrl -notlike 'https://*') { $warnings.Add("SIXTHSENSE_Hosted__PublicUrl ($publicUrl) is not https; session cookies are Secure-only.") }
if (-not $desired['SIXTHSENSE_Email__Resend__ApiKey']) { $warnings.Add('No Resend API key: sign-in links are only written to the log, not emailed.') }
foreach ($kind in 'Chat', 'Embeddings') {
    $prefix = "SIXTHSENSE_Ai__${kind}__"
    $provider = $desired["${prefix}Provider"]
    if (-not $provider -or $provider -eq 'None' -or -not $desired["${prefix}Model"]) { $warnings.Add("AI $kind is disabled (no provider or model)."); continue }
    if ($provider -ne 'Ollama' -and -not $desired["${prefix}ApiKey"]) { $warnings.Add("AI $kind uses $provider but ${prefix}ApiKey is empty; $kind will be disabled.") }
    if ($provider -eq 'AzureFoundry' -and -not $desired["${prefix}Endpoint"]) { $warnings.Add("AI $kind uses AzureFoundry but ${prefix}Endpoint is empty.") }
    if ($provider -eq 'Anthropic' -and $kind -eq 'Embeddings') { $warnings.Add('Anthropic has no embeddings API; pick another embeddings provider.') }
}

# --- Compare with the app ---------------------------------------------------------------------------------------

$current = $null
$azReady = [bool](Get-Command az -ErrorAction SilentlyContinue)
if ($azReady) {
    & az account show -o none 2>$null
    $azReady = $LASTEXITCODE -eq 0
}
if (-not $azReady -and -not $WhatIfPreference) { throw 'The Azure CLI (az) is required and must be logged in: az login' }

$slotArgs = if ($Slot) { @('--slot', $Slot) } else { @() }
if ($azReady) {
    try {
        if (-not $ResourceGroup) {
            $ResourceGroup = Invoke-Az webapp list --query "[?name=='$Name'].resourceGroup | [0]" -o tsv
            if (-not $ResourceGroup) {
                $subscription = Invoke-Az account show --query name -o tsv
                throw "App '$Name' not found in subscription '$subscription'. Switch with 'az account set -s <id>' or pass -ResourceGroup."
            }
        }
        # `appsettings list` returns nothing (exit 0) for a wrong resource group, so make sure the app exists first.
        $null = Invoke-Az webapp show -g $ResourceGroup -n $Name @slotArgs --query id -o tsv
        $current = @{}
        foreach ($s in (Invoke-Az webapp config appsettings list -g $ResourceGroup -n $Name @slotArgs -o json | ConvertFrom-Json)) { $current[$s.name] = $s.value }
    }
    catch {
        if (-not $WhatIfPreference) { throw }
        Write-Warning "Not comparing with the app: $($_.Exception.Message)"
        $current = $null
    }
}

$rows = foreach ($key in $desired.Keys) {
    $status = if ($null -eq $current) { '' } elseif (-not $current.ContainsKey($key)) { 'new' } elseif ($current[$key] -cne $desired[$key]) { 'changed' } else { 'same' }
    [pscustomobject]@{ Status = $status; Name = $key; Value = Hide-Secret $key $desired[$key] }
}
$stale = if ($current) { @($current.Keys | Where-Object { $_ -like 'SIXTHSENSE_*' -and -not $desired.Contains($_) } | Sort-Object) } else { @() }

$target = if ($Slot) { "$Name/$Slot" } else { $Name }
Write-Host "Settings for $target$(if ($ResourceGroup) { " (resource group $ResourceGroup)" })" -ForegroundColor Cyan
$rows | Format-Table -AutoSize | Out-Host
if ($stale) {
    $verb = if ($Prune) { 'will be deleted' } else { 'are not in the files (use -Prune to delete them)' }
    Write-Host "On the app but $verb`: $($stale -join ', ')" -ForegroundColor Yellow
}
foreach ($w in $warnings) { Write-Warning $w }
$windowsPaths = @($desired.Keys | Where-Object { $desired[$_] -match '^[A-Za-z]:[\\/]' })
if ($windowsPaths -and -not $WhatIfPreference) { throw "Refusing to set Windows paths on a Linux app: $($windowsPaths -join ', ')." }

# --- Apply ------------------------------------------------------------------------------------------------------

$changes = @($rows | Where-Object Status -ne 'same')
if ($null -ne $current -and -not $changes -and -not ($Prune -and $stale)) {
    Write-Host 'Nothing to change.' -ForegroundColor Green
    exit 0
}

if ($PSCmdlet.ShouldProcess($target, "Set $($desired.Count) app settings")) {
    $file = Join-Path ([IO.Path]::GetTempPath()) "sixthsense-appsettings-$([guid]::NewGuid().ToString('n')).json"
    try {
        $payload = foreach ($key in $desired.Keys) { [ordered]@{ name = $key; value = $desired[$key]; slotSetting = $false } }
        ConvertTo-Json @($payload) | Set-Content $file -Encoding utf8NoBOM
        Invoke-Az webapp config appsettings set -g $ResourceGroup -n $Name @slotArgs --settings "@$file" -o none
    }
    finally { Remove-Item $file -ErrorAction SilentlyContinue }
    Write-Host "Set $($changes.Count) new or changed setting(s); the app restarts with them." -ForegroundColor Green
}

if ($Prune -and $stale -and $PSCmdlet.ShouldProcess($target, "Delete $($stale.Count) app settings")) {
    Invoke-Az webapp config appsettings delete -g $ResourceGroup -n $Name @slotArgs --setting-names @stale -o none
    Write-Host "Deleted $($stale -join ', ')." -ForegroundColor Green
}
