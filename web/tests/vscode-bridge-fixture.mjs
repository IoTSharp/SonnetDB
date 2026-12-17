import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { stripTypeScriptTypes } from 'node:module';
import { SourceTextModule, SyntheticModule } from 'node:vm';
import { AxiosHeaders } from 'axios';

const source = stripTypeScriptTypes(
  readFileSync(new URL('../src/bridge/vscodeBridge.ts', import.meta.url), 'utf8'),
  { mode: 'transform' },
);

// Execute the real bridge in each fixture's realm so browser fallbacks use its fetch and window.
export async function loadVscodeBridge(context) {
  const bridge = new SourceTextModule(source, { context, identifier: '@/bridge/vscodeBridge' });
  await bridge.link((name) => {
    assert.equal(name, 'axios');
    return new SyntheticModule(['AxiosHeaders'], function () {
      this.setExport('AxiosHeaders', AxiosHeaders);
    }, { context });
  });
  return bridge;
}
