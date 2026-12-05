import * as fs from 'node:fs';
import * as path from 'node:path';
import * as vscode from 'vscode';

/** Render the compiled Web Admin SPA as local VS Code Webview resources. */
export function renderWorkbenchHtml(
  webview: vscode.Webview,
  webRoot: vscode.Uri,
  apiBaseUrl: string,
  initialRoute: string,
): string {
  const target = new URL(apiBaseUrl);
  if (target.protocol !== 'http:' && target.protocol !== 'https:') {
    throw new Error('Web Admin requires an HTTP(S) Server URL.');
  }

  const indexPath = path.join(webRoot.fsPath, 'index.html');
  if (!fs.existsSync(indexPath)) {
    throw new Error('The VS Code package does not contain the compiled Web Admin.');
  }

  const nonce = createNonce();
  let html = fs.readFileSync(indexPath, 'utf8');
  html = rewriteAssetUrls(html, webview, webRoot);
  const config = `window.__SONNETDB_WEBVIEW_CONFIG__=${JSON.stringify({ apiBaseUrl: target.href.replace(/\/+$/u, ''), initialRoute })};`;
  const bootstrap = `<script nonce="${nonce}">${config}if (!window.location.hash) window.location.hash = ${JSON.stringify(initialRoute)};</script>`;
  const csp = `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src ${webview.cspSource} data: blob: http: https:; style-src ${webview.cspSource} 'unsafe-inline'; script-src ${webview.cspSource} 'nonce-${nonce}'; font-src ${webview.cspSource} data:; connect-src ${webview.cspSource} http: https:;" />`;
  html = html.replace('<head>', `<head>${csp}${bootstrap}`);
  return html;
}

function rewriteAssetUrls(html: string, webview: vscode.Webview, webRoot: vscode.Uri): string {
  return html.replace(/(src|href)="\.\/([^"#?]+)"/gu, (_match, attribute: string, relativePath: string) => {
    const asset = webview.asWebviewUri(vscode.Uri.joinPath(webRoot, ...relativePath.split('/')));
    return `${attribute}="${asset.toString()}"`;
  });
}

function createNonce(): string {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
  let nonce = '';
  for (let index = 0; index < 32; index += 1) {
    nonce += alphabet[Math.floor(Math.random() * alphabet.length)];
  }
  return nonce;
}
