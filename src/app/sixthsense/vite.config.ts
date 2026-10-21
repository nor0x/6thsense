import { svelte } from '@sveltejs/vite-plugin-svelte'
import { defineConfig, type Plugin } from 'vite'

// The API runs via ./dev.ps1 or `dotnet run --launch-profile local` (src/api) on port 5231.
// Point the proxy elsewhere with SIXTHSENSE_API=http://127.0.0.1:6000 npm run dev
const api = process.env.SIXTHSENSE_API ?? 'http://127.0.0.1:5231'

// The hosted server answers /download with download.html; do the same in development.
const downloadPage: Plugin = {
  name: 'download-page',
  configureServer(server) {
    server.middlewares.use((req, _res, next) => {
      if (req.url && /^\/download(\?|$)/.test(req.url)) req.url = '/download.html' + req.url.slice('/download'.length)
      next()
    })
  },
}

export default defineConfig({
  plugins: [svelte(), downloadPage],
  build: {
    rolldownOptions: {
      // index.html is the app; home.html the public website, served at / to signed-out visitors of a hosted server,
      // and download.html its download page at /download.
      input: { app: 'index.html', home: 'home.html', download: 'download.html' },
    },
  },
  server: {
    proxy: {
      '/api': api,
      '/mcp': api,
      // The builds the release workflow uploads (hosted mode: Hosted:DownloadsDir).
      '/downloads': api,
    },
  },
})
