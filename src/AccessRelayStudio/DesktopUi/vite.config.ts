import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import { buildChangeLog } from '../../../scripts/change-log.mjs';

// Shipped as data, not code. Release notes can name add-ons, which the bundle check rejects in scripts.
const changeLogFile = 'change-log.json';
const changeLog = (local: boolean) => JSON.stringify(buildChangeLog({ local }));
export default defineConfig({
  base: './',
  plugins: [react(), {
    name: 'production-csp',
    transformIndexHtml: {
      order: 'post',
      handler(html, context) {
        return context.server ? html : html.replace(' ws://127.0.0.1:5197', '');
      }
    }
  }, {
    name: 'change-log',
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: changeLogFile, source: changeLog(process.env.STUDIO_LOCAL_STAGE === '1') });
    },
    configureServer(server) {
      server.middlewares.use(`/${changeLogFile}`, (_, response) => {
        response.setHeader('Content-Type', 'application/json');
        response.end(changeLog(true));
      });
    }
  }],
  build: { target: 'es2022', sourcemap: false, outDir: 'dist', emptyOutDir: true },
  server: { host: '127.0.0.1', port: 5197, strictPort: true },
  preview: { host: '127.0.0.1', port: 5198, strictPort: true }
});
