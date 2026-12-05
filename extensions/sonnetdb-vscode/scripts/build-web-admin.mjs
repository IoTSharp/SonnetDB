import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const extensionRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const webRoot = path.resolve(extensionRoot, '..', '..', 'web');
const npmCommand = 'npm';
const environment = { ...process.env, VITE_VSCODE_WEBVIEW: 'true' };
const result = spawnSync(npmCommand, ['run', 'build', '--', '--mode', 'e2e'], {
  cwd: webRoot,
  env: environment,
  stdio: 'inherit',
  shell: true,
  timeout: 300_000,
  windowsHide: true,
});

if (result.error) throw result.error;
if (result.status !== 0) throw new Error(`Web Admin build failed with exit code ${result.status ?? 'unknown'}.`);
