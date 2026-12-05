import { fileURLToPath, URL } from 'node:url';
import fs from 'node:fs';
import path from 'node:path';
import childProcess from 'node:child_process';
import { env } from 'node:process';
import { defineConfig } from 'vite';
import vue from '@vitejs/plugin-vue';
import { normalizeWebBasePath } from './src/utils/workbenchNavigation';
import { workbenchModuleInventory } from './build/workbenchModuleInventory';

const baseFolder =
  env.APPDATA && env.APPDATA !== ''
    ? path.join(env.APPDATA, 'ASP.NET', 'https')
    : path.join(env.HOME ?? '.', '.aspnet', 'https');

const certificateName = 'sonnetdb-admin';
const certFilePath = path.join(baseFolder, `${certificateName}.pem`);
const keyFilePath = path.join(baseFolder, `${certificateName}.key`);

const target =
  env.SONNETDB_PROXY_TARGET && env.SONNETDB_PROXY_TARGET !== ''
    ? env.SONNETDB_PROXY_TARGET
    : env.ASPNETCORE_HTTPS_PORT && env.ASPNETCORE_HTTPS_PORT !== ''
    ? `https://localhost:${env.ASPNETCORE_HTTPS_PORT}`
    : env.ASPNETCORE_URLS
      ? env.ASPNETCORE_URLS.split(';')[0]
      : 'http://localhost:5080';

export default defineConfig(({ mode }) => {
  const vscodeWebview = env.VITE_VSCODE_WEBVIEW === 'true';
  const base = vscodeWebview ? './' : normalizeWebBasePath(env.SONNETDB_WEB_BASE_PATH);
  const useHttps = mode !== 'e2e';
  if (useHttps) {
    if (!fs.existsSync(baseFolder)) {
      fs.mkdirSync(baseFolder, { recursive: true });
    }

    if (!fs.existsSync(certFilePath) || !fs.existsSync(keyFilePath)) {
      const result = childProcess.spawnSync(
        'dotnet',
        ['dev-certs', 'https', '--export-path', certFilePath, '--format', 'Pem', '--no-password'],
        { stdio: 'inherit' },
      );

      if (result.status !== 0) {
        throw new Error('Could not create HTTPS certificate for SonnetDB Admin.');
      }
    }
  }

  return {
    base,
    plugins: [vue(), workbenchModuleInventory(fileURLToPath(new URL('.', import.meta.url)))],
    resolve: {
      alias: {
        '@': fileURLToPath(new URL('./src', import.meta.url)),
        'vdirs': fileURLToPath(new URL('./src/utils/overlayDirectives.mjs', import.meta.url)),
      },
    },
    build: {
      target: 'es2022',
      outDir: vscodeWebview
        ? path.resolve(fileURLToPath(new URL('../extensions/sonnetdb-vscode/web-admin', import.meta.url)))
        : 'dist',
      emptyOutDir: true,
      sourcemap: false,
      rollupOptions: {
        output: {
          manualChunks: {
            vue: ['vue', 'vue-router', 'pinia'],
            naive: ['naive-ui'],
            editor: ['codemirror', '@codemirror/lang-sql'],
            visualization: ['echarts', 'maplibre-gl'],
            content: ['marked'],
          },
        },
      },
    },
    server: {
      port: Number.parseInt(env.DEV_SERVER_PORT ?? '5173', 10),
      strictPort: true,
      // OAuth callback query parameters must not reach Vite's injected client
      // before the HTML referrer meta tag is parsed.
      headers: { 'Referrer-Policy': 'no-referrer' },
      https: useHttps ? {
        cert: fs.readFileSync(certFilePath),
        key: fs.readFileSync(keyFilePath),
      } : undefined,
      proxy: {
        [`^${base.replace(/[.*+?^${}()|[\]\\]/gu, '\\$&')}(v1|healthz|metrics|help|mcp)`]: {
          target,
          secure: false,
          rewrite: (requestPath) => base === '/' ? requestPath : requestPath.slice(base.length - 1),
        },
      },
    },
  };
});
