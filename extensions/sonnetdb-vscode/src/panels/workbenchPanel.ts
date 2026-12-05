import * as vscode from 'vscode';
import { renderWorkbenchHtml } from './workbenchHtml';

interface WorkbenchBody {
  kind: 'text' | 'base64' | 'form';
  value?: string;
  contentType?: string;
  fields?: Array<{ name: string; value: string; fileName?: string; contentType?: string }>;
}

interface WorkbenchMessage {
  type?: string;
  requestId?: string;
  streamId?: string;
  url?: string;
  method?: string;
  headers?: Record<string, string>;
  body?: WorkbenchBody;
  token?: string;
  channels?: string[];
}

const RequestType = 'sonnetdb.webview.request';
const CancelType = 'sonnetdb.webview.cancel';
const EventStartType = 'sonnetdb.webview.events.start';
const EventStopType = 'sonnetdb.webview.events.stop';
const EventResponseType = 'sonnetdb.webview.events.message';
const EventOpenType = 'sonnetdb.webview.events.open';
const EventErrorType = 'sonnetdb.webview.events.error';
const MaximumResponseBytes = 16 * 1024 * 1024;

/** Hosts the compiled Web Admin and proxies its API calls through the extension host. */
export class WorkbenchPanel {
  private static current: WorkbenchPanel | undefined;
  private readonly requests = new Map<string, AbortController>();
  private readonly eventStreams = new Map<string, AbortController>();
  private messageSubscription: vscode.Disposable | undefined;

  private constructor(private readonly panel: vscode.WebviewPanel) {
    panel.onDidDispose(() => {
      for (const controller of this.requests.values()) controller.abort();
      for (const controller of this.eventStreams.values()) controller.abort();
      this.messageSubscription?.dispose();
      if (WorkbenchPanel.current?.panel === panel) WorkbenchPanel.current = undefined;
    });
  }

  public static async show(
    context: vscode.ExtensionContext,
    apiBaseUrl: string,
    initialRoute: string,
    title: string,
  ): Promise<void> {
    const existing = WorkbenchPanel.current;
    if (existing) {
      existing.panel.title = title;
      existing.configure(context, apiBaseUrl, initialRoute);
      existing.panel.reveal(vscode.ViewColumn.One);
      return;
    }

    const panel = vscode.window.createWebviewPanel(
      'sonnetdb.workbench',
      title,
      vscode.ViewColumn.One,
      {
        enableScripts: true,
        retainContextWhenHidden: true,
        localResourceRoots: [vscode.Uri.joinPath(context.extensionUri, 'web-admin')],
      },
    );
    const workbench = new WorkbenchPanel(panel);
    WorkbenchPanel.current = workbench;
    workbench.configure(context, apiBaseUrl, initialRoute);
    context.subscriptions.push(panel);
  }

  private configure(context: vscode.ExtensionContext, apiBaseUrl: string, initialRoute: string): void {
    this.panel.webview.html = renderWorkbenchHtml(
      this.panel.webview,
      vscode.Uri.joinPath(context.extensionUri, 'web-admin'),
      apiBaseUrl,
      initialRoute,
    );
    this.messageSubscription?.dispose();
    this.messageSubscription = this.panel.webview.onDidReceiveMessage((message: WorkbenchMessage) => {
      if (message.type === RequestType) void this.handleRequest(message, apiBaseUrl);
      else if (message.type === CancelType && message.requestId) this.requests.get(message.requestId)?.abort();
      else if (message.type === EventStartType) void this.startEvents(message, apiBaseUrl);
      else if (message.type === EventStopType && message.streamId) this.eventStreams.get(message.streamId)?.abort();
    });
  }

  private async handleRequest(message: WorkbenchMessage, apiBaseUrl: string): Promise<void> {
    if (!message.requestId || !message.url || !message.method) return;
    let target: URL;
    try {
      target = new URL(message.url);
      const base = new URL(apiBaseUrl);
      const basePath = base.pathname.replace(/\/+$/u, '');
      if (target.origin !== base.origin || target.username || target.password
        || (basePath && target.pathname !== basePath && !target.pathname.startsWith(`${basePath}/`))) {
        throw new Error('Server target is outside the active connection.');
      }
    } catch (error) {
      await this.respondError(message.requestId, error);
      return;
    }

    const controller = new AbortController();
    this.requests.set(message.requestId, controller);
    try {
      const response = await fetch(target, {
        method: message.method,
        headers: message.headers,
        body: deserializeBody(message.body),
        signal: AbortSignal.any([controller.signal, AbortSignal.timeout(300_000)]),
        redirect: 'error',
      });
      const bytes = new Uint8Array(await response.arrayBuffer());
      if (bytes.byteLength > MaximumResponseBytes) throw new Error('Web Admin response exceeds the VS Code Webview limit.');
      await this.panel.webview.postMessage({
        type: `${RequestType}.response`,
        requestId: message.requestId,
        status: response.status,
        statusText: response.statusText,
        headers: readHeaders(response.headers),
        body: Buffer.from(bytes).toString('base64'),
        encoding: 'base64',
      });
    } catch (error) {
      await this.respondError(message.requestId, error);
    } finally {
      this.requests.delete(message.requestId);
    }
  }

  private async respondError(requestId: string, error: unknown): Promise<void> {
    await this.panel.webview.postMessage({
      type: `${RequestType}.response`,
      requestId,
      error: error instanceof Error ? error.message : String(error),
    });
  }

  private async startEvents(message: WorkbenchMessage, apiBaseUrl: string): Promise<void> {
    if (!message.streamId || typeof message.token !== 'string') return;
    const controller = new AbortController();
    this.eventStreams.set(message.streamId, controller);
    try {
      const base = new URL(apiBaseUrl);
      base.pathname = `${base.pathname.replace(/\/+$/u, '')}/v1/events`;
      base.search = '';
      base.hash = '';
      const url = base;
      url.searchParams.set('access_token', message.token);
      if (message.channels?.length) url.searchParams.set('stream', message.channels.join(','));
      const response = await fetch(url, { headers: { Accept: 'text/event-stream' }, signal: controller.signal, redirect: 'error' });
      if (!response.ok || !response.body) {
        await this.panel.webview.postMessage({ type: EventErrorType, streamId: message.streamId, status: response.status === 401 ? 'unauthorized' : 'error' });
        return;
      }
      await this.panel.webview.postMessage({ type: EventOpenType, streamId: message.streamId });
      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      let buffer = '';
      for (let count = 0; count < 100_000 && !controller.signal.aborted; count += 1) {
        const item = await reader.read();
        if (item.done) break;
        buffer += decoder.decode(item.value, { stream: true });
        const blocks = buffer.split(/\r?\n\r?\n/gu);
        buffer = blocks.pop() ?? '';
        for (const block of blocks) {
          const event = parseSseBlock(block);
          if (event) await this.panel.webview.postMessage({ type: EventResponseType, streamId: message.streamId, id: event.id, data: event.data, event: event.event });
        }
      }
      await reader.cancel();
    } catch {
      if (!controller.signal.aborted) await this.panel.webview.postMessage({ type: EventErrorType, streamId: message.streamId, status: 'error' });
    } finally {
      this.eventStreams.delete(message.streamId);
    }
  }
}

function deserializeBody(body: WorkbenchBody | undefined): BodyInit | undefined {
  if (!body) return undefined;
  if (body.kind === 'text') return body.value ?? '';
  if (body.kind === 'base64') return Buffer.from(body.value ?? '', 'base64');
  const form = new FormData();
  for (const field of body.fields ?? []) {
    if (field.fileName) form.append(field.name, new Blob([Buffer.from(field.value, 'base64')], { type: field.contentType }), field.fileName);
    else form.append(field.name, field.value);
  }
  return form;
}

function parseSseBlock(block: string): { id: string; event: string; data: string } | null {
  const data: string[] = [];
  let id = '';
  let event = 'message';
  for (const line of block.split(/\r?\n/gu)) {
    if (line.startsWith('id:')) id = line.slice(3).trim();
    else if (line.startsWith('event:')) event = line.slice(6).trim() || 'message';
    else if (line.startsWith('data:')) data.push(line.slice(5).trimStart());
  }
  return data.length ? { id, event, data: data.join('\n') } : null;
}

function readHeaders(headers: Headers): Record<string, string> {
  const result: Record<string, string> = {};
  headers.forEach((value, key) => { result[key] = value; });
  return result;
}
