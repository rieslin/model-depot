// The page's only channel to its host (app-base 03). The page imports call and on; nothing else in the page touches
// the shell's own messaging. Upper part: request pairing, events, errors, time limits. Lower part: the transports.
// The host injects window.__abHost before any page script runs; without it the page is in a plain browser.

const CONTRACT = 1;
const NAME = /^[a-z][a-z0-9]*\.[a-z][A-Za-z0-9]*$/;

export class BridgeError extends Error {
  constructor(code, detail, data, method) {
    super(detail || code);
    this.name = 'BridgeError';
    this.code = code;
    this.detail = detail || '';
    this.data = data;
    this.method = method;
  }
}

const pending = new Map();      // id -> { resolve, reject, timer, method }
const listeners = new Map();    // event name -> Set of handlers
let nextId = 1;

// ---- receiving ---------------------------------------------------------------------------------------------------
function receive(message) {
  if (!message || typeof message !== 'object') return drop(message);
  if (typeof message.event === 'string') {
    const handlers = listeners.get(message.event);
    if (!handlers) return;
    const data = message.data && typeof message.data === 'object' ? message.data : {};
    for (const handler of [...handlers]) {
      try { handler(data); } catch (error) { console.error('[bridge] handler of ' + message.event + ' failed', error); }
    }
    return;
  }
  if (typeof message.id !== 'number') return drop(message);
  const waiting = pending.get(message.id);
  if (!waiting) return;           // answered after its time limit, or not ours
  pending.delete(message.id);
  clearTimeout(waiting.timer);
  if (message.error && typeof message.error === 'object') {
    const e = message.error;
    waiting.reject(new BridgeError(typeof e.code === 'string' && e.code ? e.code : 'internal', e.detail, e.data, waiting.method));
  } else if ('result' in message) {
    waiting.resolve(message.result);
  } else {
    waiting.reject(new BridgeError('internal', 'answer without result or error', undefined, waiting.method));
  }
}

function drop(message) {
  console.warn('[bridge] message of unknown shape dropped', message);
}

// ---- the interface -----------------------------------------------------------------------------------------------
export function call(method, params, options) {
  const opts = options || {};
  if (typeof method !== 'string' || !NAME.test(method)) {
    return Promise.reject(new BridgeError('bad_request', 'not a command name: ' + String(method), undefined, method));
  }
  if (params !== undefined && (params === null || typeof params !== 'object' || Array.isArray(params))) {
    return Promise.reject(new BridgeError('bad_request', 'params must be an object', undefined, method));
  }
  // the transport fills params.files from options.files; a page cannot name files there itself
  if (params !== undefined && Object.prototype.hasOwnProperty.call(params, 'files')) {
    return Promise.reject(new BridgeError('bad_request', 'params.files comes from options.files', undefined, method));
  }
  return ready.then((transport) => new Promise((resolve, reject) => {
    if (!transport) {
      reject(new BridgeError('unavailable', 'no host', undefined, method));
      return;
    }
    const id = nextId++;
    const waiting = { resolve, reject, method, timer: undefined };
    if (opts.timeoutMs > 0) {
      waiting.timer = setTimeout(() => {
        if (pending.delete(id)) reject(new BridgeError('timeout', method + ' took longer than ' + opts.timeoutMs + ' ms', undefined, method));
      }, opts.timeoutMs);
    }
    pending.set(id, waiting);
    const files = opts.files ? Array.from(opts.files) : [];
    try {
      transport.send({ id, method, params: params || {} }, files);
    } catch (error) {
      pending.delete(id);
      clearTimeout(waiting.timer);
      reject(new BridgeError('internal', String(error && error.message || error), undefined, method));
    }
  }));
}

export function on(event, handler) {
  if (typeof handler !== 'function') throw new TypeError('handler must be a function');
  if (!listeners.has(event)) listeners.set(event, new Set());
  listeners.get(event).add(handler);
  return () => {
    const handlers = listeners.get(event);
    if (handlers) handlers.delete(handler);
  };
}

// ---- transports --------------------------------------------------------------------------------------------------
function webview2(channel) {
  channel.addEventListener('message', (e) => receive(e.data));
  // The host queues its events until this arrives: a post made before the page listens would be lost.
  channel.postMessage({ hello: { contract: CONTRACT } });
  return {
    send(message, files) {
      if (files.length) channel.postMessageWithAdditionalObjects(message, files);
      else channel.postMessage(message);
    },
  };
}

function standinSource() {
  if (globalThis.__AB_STANDIN__) return globalThis.__AB_STANDIN__;
  const search = globalThis.location && globalThis.location.search;
  if (!search) return null;
  return new URLSearchParams(search).get('ab-standin');
}

async function choose() {
  const host = globalThis.__abHost;
  const channel = globalThis.chrome && globalThis.chrome.webview;
  if (host && host.transport === 'webview2' && channel) return webview2(channel);
  const source = standinSource();
  if (source) {
    const { createStandin } = await import('./standin.js');
    return createStandin(source, receive);
  }
  return null;
}

const ready = choose().catch((error) => {
  console.error('[bridge] no transport', error);
  return null;
});
