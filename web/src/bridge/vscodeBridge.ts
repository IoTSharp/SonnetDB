import { AxiosHeaders, type AxiosAdapter, type AxiosResponse, type InternalAxiosRequestConfig } from 'axios';

const RequestType = 'sonnetdb.webview.request';
const CancelType = 'sonnetdb.webview.cancel';
const EventStartType = 'sonnetdb.webview.events.start';
const EventStopType = 'sonnetdb.webview.events.stop';
const EventMessageType = 'sonnetdb.webview.events.message';
const EventOpenType = 'sonnetdb.webview.events.open';
const EventErrorType = 'sonnetdb.webview.events.error';

interface VsCodeApi {
  postMessage(message: unknown): void;
}

interface WebviewConfig {
  apiBaseUrl: string;
  initialRoute: string;
}

interface PendingRequest {
  resolve: (response: BridgeResponse) => void;
  reject: (error: Error) => void;
}

interface BridgeResponse {
  status: number;
  statusText: string;
  headers: Record<string, string>;
  body: string;
  encoding: 'text' | 'base64';
}

interface SerializedBody {
  kind: 'text' | 'base64' | 'form';
  value?: string;
  contentType?: string;
  fields?: Array<{ name: string; value: string; fileName?: string; contentType?: string }>;
}

interface WindowWithSonnetDbBridge extends Window {
  acquireVsCodeApi?: () => VsCodeApi;
  __SONNETDB_WEBVIEW_CONFIG__?: WebviewConfig;
}

const pending = new Map<string, PendingRequest>();
const eventSubscriptions = new Map<string, {
  onEvent: (event: MessageEvent) => void;
  onOpen?: () => void;
  onError?: (status: 'error' | 'unauthorized') => void;
}>();
let vscodeApi: VsCodeApi | null | undefined;
let listenerInstalled = false;

export function isVscodeWebview(): boolean {
  return getVscodeApi() !== null && Boolean(getWebviewConfig()?.apiBaseUrl);
}

export function getVscodeApiBaseUrl(): string | undefined {
  return getWebviewConfig()?.apiBaseUrl;
}

function getVscodeApi(): VsCodeApi | null {
  if (vscodeApi !== undefined) return vscodeApi;
  const browser = typeof window === 'undefined' ? undefined : window as WindowWithSonnetDbBridge;
  if (!browser || typeof browser.acquireVsCodeApi !== 'function') {
    vscodeApi = null;
    return vscodeApi;
  }
  try {
    vscodeApi = browser.acquireVsCodeApi();
  } catch {
    vscodeApi = null;
  }
  return vscodeApi;
}

function getWebviewConfig(): WebviewConfig | undefined {
  if (typeof window === 'undefined') return undefined;
  const config = (window as WindowWithSonnetDbBridge).__SONNETDB_WEBVIEW_CONFIG__;
  if (!config || typeof config.apiBaseUrl !== 'string' || !config.apiBaseUrl) return undefined;
  return config;
}

function installListener(): void {
  if (listenerInstalled || typeof window === 'undefined') return;
  listenerInstalled = true;
  window.addEventListener('message', (event) => {
    const message = event.data as Record<string, unknown> | undefined;
    if (!message || typeof message.type !== 'string') return;
    if (message.type === `${RequestType}.response` && typeof message.requestId === 'string') {
      const request = pending.get(message.requestId);
      if (!request) return;
      pending.delete(message.requestId);
      if (typeof message.error === 'string') {
        request.reject(new Error(message.error));
      } else {
        request.resolve({
          status: typeof message.status === 'number' ? message.status : 0,
          statusText: typeof message.statusText === 'string' ? message.statusText : '',
          headers: isStringRecord(message.headers) ? message.headers : {},
          body: typeof message.body === 'string' ? message.body : '',
          encoding: message.encoding === 'base64' ? 'base64' : 'text',
        });
      }
      return;
    }
    if (message.type === EventMessageType && typeof message.streamId === 'string') {
      eventSubscriptions.get(message.streamId)?.onEvent(new MessageEvent(
        typeof message.event === 'string' ? message.event : 'message',
        { data: message.data, lastEventId: String(message.id ?? '') },
      ));
      return;
    }
    if (message.type === EventOpenType && typeof message.streamId === 'string') {
      eventSubscriptions.get(message.streamId)?.onOpen?.();
      return;
    }
    if (message.type === EventErrorType && typeof message.streamId === 'string') {
      const subscription = eventSubscriptions.get(message.streamId);
      if (subscription) subscription.onError?.(message.status === 'unauthorized' ? 'unauthorized' : 'error');
    }
  });
}

export async function vscodeRequest(
  url: string,
  init: { method?: string; headers?: HeadersInit; body?: BodyInit | null; signal?: AbortSignal } = {},
): Promise<BridgeResponse> {
  const api = getVscodeApi();
  if (!api || !getWebviewConfig()?.apiBaseUrl) throw new Error('VS Code Webview bridge is unavailable.');
  installListener();
  const requestId = `request-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
  const body = await serializeBody(init.body);
  return new Promise<BridgeResponse>((resolve, reject) => {
    const onAbort = () => {
      pending.delete(requestId);
      api.postMessage({ type: CancelType, requestId });
      reject(new DOMException('The operation was aborted.', 'AbortError'));
    };
    if (init.signal?.aborted) {
      onAbort();
      return;
    }
    pending.set(requestId, { resolve, reject });
    init.signal?.addEventListener('abort', onAbort, { once: true });
    api.postMessage({
      type: RequestType,
      requestId,
      url,
      method: (init.method ?? 'GET').toUpperCase(),
      headers: headersToRecord(init.headers),
      body,
    });
  });
}

export async function vscodeFetch(input: RequestInfo | URL, init: RequestInit = {}): Promise<Response> {
  const config = getWebviewConfig();
  if (!config) return fetch(input, init);
  const url = new URL(typeof input === 'string' ? input : input instanceof URL ? input.href : input.url, config.apiBaseUrl).toString();
  const response = await vscodeRequest(url, { ...init, signal: init.signal ?? undefined });
  const bytes = response.encoding === 'base64' ? decodeBase64(response.body) : new TextEncoder().encode(response.body);
  return new Response(bytes, {
    status: response.status,
    statusText: response.statusText,
    headers: response.headers,
  });
}

export const vscodeAxiosAdapter: AxiosAdapter = async (config: InternalAxiosRequestConfig): Promise<AxiosResponse> => {
  const baseUrl = config.baseURL ?? getWebviewConfig()?.apiBaseUrl ?? '/';
  const url = new URL(config.url ?? '', baseUrl);
  appendParams(url, config.params);
  const response = await vscodeRequest(url.toString(), {
    method: (config.method ?? 'get').toUpperCase(),
    headers: config.headers?.toJSON() as Record<string, string> | undefined,
    body: config.data as BodyInit | null | undefined,
    signal: config.signal as AbortSignal | undefined,
  });
  let data: unknown;
  if (config.responseType === 'blob') {
    data = new Blob([decodeBase64(response.body)], { type: response.headers['content-type'] ?? '' });
  } else if (config.responseType === 'arraybuffer') {
    data = decodeBase64(response.body).buffer;
  } else {
    data = response.encoding === 'base64' ? new TextDecoder().decode(decodeBase64(response.body)) : response.body;
  }
  return {
    data,
    status: response.status,
    statusText: response.statusText,
    headers: AxiosHeaders.from(response.headers),
    config,
    request: undefined,
  };
};

export function subscribeVscodeServerEvents(
  token: string,
  options: { channels?: string[]; onEvent: (event: MessageEvent) => void; onError?: (status: 'error' | 'unauthorized') => void; onOpen?: () => void },
): (() => void) | null {
  const api = getVscodeApi();
  const config = getWebviewConfig();
  if (!api || !config) return null;
  installListener();
  const streamId = `events-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
  eventSubscriptions.set(streamId, options);
  api.postMessage({ type: EventStartType, streamId, token, channels: options.channels ?? [] });
  return () => {
    eventSubscriptions.delete(streamId);
    api.postMessage({ type: EventStopType, streamId });
  };
}

async function serializeBody(body: BodyInit | null | undefined): Promise<SerializedBody | undefined> {
  if (body === undefined || body === null) return undefined;
  if (typeof body === 'string') return { kind: 'text', value: body };
  if (body instanceof FormData) {
    const fields: SerializedBody['fields'] = [];
    for (const [name, value] of body.entries()) {
      if (typeof value === 'string') fields.push({ name, value });
      else fields.push({ name, value: encodeBase64(new Uint8Array(await value.arrayBuffer())), fileName: value.name, contentType: value.type });
    }
    return { kind: 'form', fields };
  }
  if (body instanceof Blob) return { kind: 'base64', value: encodeBase64(new Uint8Array(await body.arrayBuffer())), contentType: body.type };
  if (body instanceof ArrayBuffer) return { kind: 'base64', value: encodeBase64(new Uint8Array(body)) };
  if (ArrayBuffer.isView(body)) return { kind: 'base64', value: encodeBase64(new Uint8Array(body.buffer, body.byteOffset, body.byteLength)) };
  return { kind: 'text', value: String(body) };
}

function headersToRecord(headers: HeadersInit | undefined): Record<string, string> {
  const result: Record<string, string> = {};
  new Headers(headers).forEach((value, key) => { result[key] = value; });
  return result;
}

function appendParams(url: URL, params: unknown): void {
  if (!params || typeof params !== 'object') return;
  for (const [key, value] of Object.entries(params as Record<string, unknown>)) {
    if (value === undefined || value === null) continue;
    if (Array.isArray(value)) for (const item of value) url.searchParams.append(key, String(item));
    else url.searchParams.set(key, String(value));
  }
}

function encodeBase64(bytes: Uint8Array): string {
  let binary = '';
  for (let index = 0; index < bytes.length; index += 0x8000) binary += String.fromCharCode(...bytes.subarray(index, index + 0x8000));
  return btoa(binary);
}

function decodeBase64(value: string): Uint8Array {
  const binary = atob(value);
  const bytes = new Uint8Array(binary.length);
  for (let index = 0; index < binary.length; index += 1) bytes[index] = binary.charCodeAt(index);
  return bytes;
}

function isStringRecord(value: unknown): value is Record<string, string> {
  return Boolean(value && typeof value === 'object' && Object.values(value).every((item) => typeof item === 'string'));
}
