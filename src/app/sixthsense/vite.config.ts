import { svelte } from '@sveltejs/vite-plugin-svelte'
import { defineConfig } from 'vite'

// The API runs via ./dev.ps1 or `dotnet run --launch-profile local` (src/api) on port 5231.
// Point the proxy elsewhere with SIXTHSENSE_API=http://127.0.0.1:6000 npm run dev
const api = process.env.SIXTHSENSE_API ?? 'http://127.0.0.1:5231'

export default defineConfig({
  plugins: [svelte()],
  server: {
    proxy: {
      '/api': api,
      '/mcp': api,
    },
  },
})
