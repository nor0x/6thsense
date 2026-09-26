#!/usr/bin/env bash
# Runs SixthSense locally for development: the API (dotnet watch, hot reload) and the Svelte dev server.
#   ./dev.sh                      API on :5231 using data/dev.db, UI on :5173
#   ./dev.sh data/other.db        use another knowledge file
#   ./dev.sh --hosted             multi-user hosted mode (magic-link sign-in; links are printed to the API log)
#   ./dev.sh --container          build and run the production image with `podman compose` (:8080, needs .env)
#   API_PORT=6000 ./dev.sh        another API port (remember to update the Vite proxy)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
app="$root/src/app/sixthsense"
if [ "${1:-}" = "--container" ]; then
  command -v podman >/dev/null || { echo "Podman is required for --container (https://podman.io)." >&2; exit 1; }
  [ -f "$root/.env" ] || { cp "$root/.env.example" "$root/.env"; echo "Created .env from .env.example; add your Resend and AI keys there."; }
  echo "App  → http://localhost:8080  (Ctrl+C stops it; data persists in the sixthsense-data volume)"
  exec podman compose -f "$root/compose.yaml" up --build
fi

hosted=false
if [ "${1:-}" = "--hosted" ]; then hosted=true; shift; fi
file="${1:-data/dev.db}"
port="${API_PORT:-5231}"

command -v dotnet >/dev/null || { echo "The .NET 10 SDK (dotnet) is required." >&2; exit 1; }
command -v npm >/dev/null || { echo "Node.js (npm) is required." >&2; exit 1; }

[ -d "$app/node_modules" ] || { echo "Installing web app dependencies…"; npm ci --prefix "$app"; }

case "$file" in /*|?:*) db="$file" ;; *) db="$root/$file" ;; esac

if $hosted; then
  export SIXTHSENSE_Storage__Root="$root/data/hosted/users" SIXTHSENSE_Hosted__UsersFile="$root/data/hosted/users.db" SIXTHSENSE_Hosted__KeysDir="$root/data/hosted/keys"
  echo "API  → http://127.0.0.1:$port  (hosted mode, data in $root/data/hosted; sign-in links appear in this log)"
  run_args=(host --port "$port")
else
  echo "API  → http://127.0.0.1:$port  (knowledge file: $db)"
  run_args=(serve "$db" --port "$port" --no-open)
fi
ASPNETCORE_ENVIRONMENT=Development dotnet watch run --non-interactive --project "$root/src/api" -- "${run_args[@]}" &
api_pid=$!
stop_api() {
  echo "Stopping API…"
  # Git Bash/MSYS: bash's kill doesn't reach the native Windows process tree (dotnet watch → app).
  if [ -r "/proc/$api_pid/winpid" ]; then taskkill //PID "$(cat "/proc/$api_pid/winpid")" //T //F >/dev/null 2>&1 || true; fi
  kill "$api_pid" 2>/dev/null || true
  wait "$api_pid" 2>/dev/null || true
}
trap stop_api EXIT
trap 'exit 130' INT TERM

echo "UI   → http://localhost:5173  (Ctrl+C stops both)"
npm run dev --prefix "$app"
