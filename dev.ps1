#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Runs SixthSense locally for development: the API (dotnet watch, hot reload) and the Svelte dev server.

.EXAMPLE
  ./dev.ps1                      # API on :5231 using data/dev.db, UI on :5173
  ./dev.ps1 -File data/other.db  # use another knowledge file
  ./dev.ps1 -NoWatch             # plain `dotnet run` instead of `dotnet watch`
  ./dev.ps1 -Hosted              # multi-user hosted mode (magic-link sign-in; links are printed to the API log)
  ./dev.ps1 -Container           # build and run the production image with `podman compose` (:8080, needs .env)
#>
param(
    [string]$File = 'data/dev.db',
    [int]$ApiPort = 5231,
    [switch]$NoWatch,
    [switch]$Hosted,
    [switch]$Container
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if ($Container) {
    if (-not (Get-Command podman -ErrorAction SilentlyContinue)) { throw 'Podman is required for -Container (https://podman.io).' }
    $envFile = Join-Path $root '.env'
    if (-not (Test-Path $envFile)) {
        Copy-Item (Join-Path $root '.env.example') $envFile
        Write-Host 'Created .env from .env.example; add your Resend and AI keys there.' -ForegroundColor Yellow
    }
    Write-Host 'App  → http://localhost:8080  (Ctrl+C stops it; data persists in the sixthsense-data volume)' -ForegroundColor Cyan
    podman compose -f (Join-Path $root 'compose.yaml') up --build
    exit $LASTEXITCODE
}
$app = Join-Path $root 'src/app/sixthsense'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'The .NET 10 SDK (dotnet) is required.' }
if (-not (Get-Command npm -ErrorAction SilentlyContinue)) { throw 'Node.js (npm) is required.' }

if (-not (Test-Path (Join-Path $app 'node_modules'))) {
    Write-Host 'Installing web app dependencies…' -ForegroundColor Cyan
    npm ci --prefix $app
}

$project = @('--project', (Join-Path $root 'src/api'), '--')
if ($Hosted) {
    $hostedDir = [IO.Path]::GetFullPath((Join-Path $root 'data/hosted'))
    $env:SIXTHSENSE_Storage__Root = Join-Path $hostedDir 'users'
    $env:SIXTHSENSE_Hosted__UsersFile = Join-Path $hostedDir 'users.db'
    $env:SIXTHSENSE_Hosted__KeysDir = Join-Path $hostedDir 'keys'
    $runArgs = $project + @('host', '--port', $ApiPort)
    Write-Host "API  → http://127.0.0.1:$ApiPort  (hosted mode, data in $hostedDir; sign-in links appear in this log)" -ForegroundColor Cyan
}
else {
    $dbPath = [IO.Path]::GetFullPath((Join-Path $root $File))
    $runArgs = $project + @('serve', $dbPath, '--port', $ApiPort, '--no-open')
    Write-Host "API  → http://127.0.0.1:$ApiPort  (knowledge file: $dbPath)" -ForegroundColor Cyan
}
$dotnetArgs = if ($NoWatch) { @('run') + $runArgs } else { @('watch', 'run', '--non-interactive') + $runArgs }

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$api = Start-Process dotnet -ArgumentList $dotnetArgs -NoNewWindow -PassThru

try {
    Write-Host 'UI   → http://localhost:5173  (Ctrl+C stops both)' -ForegroundColor Cyan
    npm run dev --prefix $app
}
finally {
    Write-Host 'Stopping API…' -ForegroundColor Cyan
    if (-not $api.HasExited) {
        if ($IsWindows -or $env:OS -eq 'Windows_NT') { taskkill /PID $api.Id /T /F *> $null }
        else { Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue }
    }
}
