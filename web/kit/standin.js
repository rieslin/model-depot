// Stand-in transport: lets a page run in a plain browser by replaying answers from a fixture (app-base 03 section 2).
// It replays; it does not imitate the app's logic. Loaded by bridge.js only when ?ab-standin=<fixture> is in the page
// address or window.__AB_STANDIN__ is set before bridge.js is imported.
//
// Fixture: { contract, commands, responses, events, settings }
//   commands   the app's commands.json, inline or as a path relative to the fixture; when given, a command not on it
//              answers bad_request, as the host does
//   responses  method -> { result | error, delay_ms } or a list of such variants, each with an optional match
//              (params fields that must be equal); the first variant that matches answers
//   events     [{ after: method, delay_ms, event, data }]: sent after that method has answered
//   settings   the starting user settings; settings.get and settings.set work on them in memory

async function load(source, base) {
  if (typeof source !== 'string') return { value: source, url: base };
  const url = new URL(source, base).href;
  const response = await fetch(url);
  if (!response.ok) throw new Error('stand-in fixture not found: ' + url);
  return { value: await response.json(), url };
}

function same(a, b) {
  return JSON.stringify(a) === JSON.stringify(b);
}

function matches(variant, params) {
  if (!variant.match) return true;
  return Object.keys(variant.match).every((key) => same(variant.match[key], params[key]));
}

export async function createStandin(source, receive) {
  const page = globalThis.location ? globalThis.location.href : 'file:///';
  const fixture = await load(source, page);
  const spec = fixture.value || {};
  let allowed = null;
  if (spec.commands) {
    const list = (await load(spec.commands, fixture.url)).value || {};
    allowed = new Set([...Object.keys(list.commands || {}), ...(list.reserved || [])]);
  }
  const settings = JSON.parse(JSON.stringify(spec.settings || {}));
  const later = (ms, action) => setTimeout(action, Math.max(0, ms || 0));

  function answer(id, method, params) {
    if (allowed && !allowed.has(method)) {
      return { reply: { id, error: { code: 'bad_request', detail: 'not on the command list: ' + method } } };
    }
    if (method === 'settings.get' && !(spec.responses && spec.responses[method])) {
      return { reply: { id, result: { settings: JSON.parse(JSON.stringify(settings)) } } };
    }
    if (method === 'settings.set' && !(spec.responses && spec.responses[method])) {
      const values = params.values;
      if (!values || typeof values !== 'object' || Array.isArray(values)) {
        return { reply: { id, error: { code: 'bad_request', detail: 'values must be an object' } } };
      }
      Object.assign(settings, values);
      const copy = JSON.parse(JSON.stringify(settings));
      return {
        reply: { id, result: { settings: copy } },
        events: [{ event: 'settings.changed', data: { settings: copy, changed: Object.keys(values) } }],
      };
    }
    const entry = spec.responses && spec.responses[method];
    if (entry === undefined) {
      return { reply: { id, error: { code: 'unavailable', detail: 'the stand-in has no answer for ' + method } } };
    }
    const variant = (Array.isArray(entry) ? entry : [entry]).find((v) => matches(v, params));
    if (!variant) {
      return { reply: { id, error: { code: 'unavailable', detail: 'no stand-in answer matches these params' } } };
    }
    const reply = variant.error ? { id, error: variant.error } : { id, result: variant.result === undefined ? {} : variant.result };
    return { reply, delay: variant.delay_ms };
  }

  return {
    send(message, files) {
      const params = Object.assign({}, message.params);
      if (files.length) params.files = files.map((file) => file.name);
      const { reply, delay, events } = answer(message.id, message.method, params);
      later(delay, () => {
        receive(reply);
        for (const e of events || []) receive(e);
        if (!('result' in reply)) return;   // scheduled events follow a successful answer only
        for (const e of spec.events || []) {
          if (e.after === message.method) later(e.delay_ms, () => receive({ event: e.event, data: e.data || {} }));
        }
      });
    },
  };
}
