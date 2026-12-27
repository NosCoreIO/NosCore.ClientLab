// MCP server (stdio) that plays the browser client through the client's own functions (control.js): walk to a cell,
// select, attack or talk, cast a skill, pick up, collect, rest, and read the character, the map and what is on it.
// Screenshots, clicks and keys are there for the windows and dialogues that have no call yet.
//
// usage: node mcp.mjs [--url http://127.0.0.1:8090/] [--params PORT_SCREEN=1280x720] [--headed]
//        node mcp.mjs --attach http://127.0.0.1:9222   (drive a running desktop app started with CLIENTLAB_DEVTOOLS_PORT=9222)
//        --log actions.jsonl   appends every action (walk, answer_dialog, ...) with its arguments and result
//        --guard guard.json    keeps the guard settings across restarts (default: next to --log)
//        --http 9300           also takes steps over HTTP from scripts, keeping one browser across shell commands
//        --steps '<json>' [--to http://127.0.0.1:9300]   runs steps (here, or in that running MCP) and prints each result
// Register it with an MCP client, for example: claude mcp add clientlab -- node /path/to/recomp/web/mcp.mjs
import { createRequire } from 'node:module';
import { appendFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import http from 'node:http';
import { createInterface } from 'node:readline';

const require = createRequire(import.meta.url);
const windows = process.platform === 'win32';
const PLAYWRIGHT = process.env.PLAYWRIGHT_PATH
  || (windows ? 'C:/Program Files/nodejs/node_modules/@playwright/cli/node_modules/playwright' : 'playwright');
const { chromium } = require(PLAYWRIGHT);
const { ws: WebSocket } = require(require.resolve('playwright-core/lib/utilsBundle', { paths: [require.resolve(PLAYWRIGHT)] }));

const arg = (name, fallback) => {
  const i = process.argv.indexOf(name);
  return i > 0 ? process.argv[i + 1] : fallback;
};
const defaults = { url: arg('--url', 'http://127.0.0.1:8090/'), params: arg('--params', ''), headed: process.argv.includes('--headed'),
  attach: arg('--attach', process.env.CLIENTLAB_ATTACH || ''), log: arg('--log', process.env.CLIENTLAB_ACTION_LOG || ''),
  slot: (arg('--slot', process.env.CLIENTLAB_SLOT || '') || null)?.split(',').map(Number) };
defaults.guard = arg('--guard', process.env.CLIENTLAB_GUARD || (defaults.log ? `${defaults.log}.guard.json` : ''));
// Reads (state, screenshots, memory) are left out of the action log.
const QUIET = new Set(['client_state', 'skills', 'inventory', 'map_grid', 'dialogs', 'screenshot', 'before_after', 'client_log', 'client_memory', 'read_memory',
  'find_signature', 'client_api', 'packets', 'wait_for', 'portals', 'quests', 'parcels', 'shop']);
function logAction(name, args, content, error) {
  if (!defaults.log || QUIET.has(name)) return;
  let result = content?.type === 'text' ? content.text : content?.type;
  try { result = JSON.parse(result); } catch { }
  try {
    appendFileSync(defaults.log, `${JSON.stringify({ time: new Date().toISOString(), tool: name, args, ...(error ? { error } : { result }) })}\n`);
  } catch (e) {
    process.stderr.write(`action log ${defaults.log}: ${e.message}\n`);
  }
}
if (defaults.log) {
  try { appendFileSync(defaults.log, ''); } catch (e) {
    process.stderr.write(`cannot write the action log ${defaults.log}: ${e.message}\n`);
    process.exit(1);
  }
}

// The argument checks the tool schemas here need: required keys and the four scalar/array types.
const TYPES = { integer: Number.isInteger, number: Number.isFinite, boolean: (v) => typeof v === 'boolean', string: (v) => typeof v === 'string',
  array: Array.isArray };
function invalidArgs(schema, args) {
  if (args === null || typeof args !== 'object' || Array.isArray(args)) return 'arguments must be an object';
  for (const key of schema.required || []) if (args[key] === undefined) return `${key} is required`;
  for (const [key, value] of Object.entries(args)) {
    const spec = schema.properties?.[key];
    if (!spec) return `unknown argument ${key}`;
    if (value === undefined || value === null) continue;
    if (TYPES[spec.type] && !TYPES[spec.type](value)) return `${key} must be ${spec.type === 'integer' ? 'an' : 'a'} ${spec.type}`;
    if (spec.enum && !spec.enum.includes(value)) return `${key} must be one of ${spec.enum.join(', ')}`;
    if (spec.type === 'array' && spec.items?.type && !value.every(TYPES[spec.items.type])) return `${key} items must be ${spec.items.type}s`;
  }
  return null;
}

// Screen positions in the 1680x1050 canvas space the page is scaled to; the login screens move at 1280x720.
const LAYOUT = {
  default: { server: [788, 422], channel: [1068, 422], slot: [1170, 70], start: [840, 965] },
  '1280x720': { server: [770, 376], channel: [1090, 376], slot: [1270, 75], start: [838, 985] },
};
const CANVAS = { width: 1680, height: 1050 };

let browser = null, page = null, attached = false, layout = LAYOUT.default;
// Browser-side errors (the renderer worker, the page) that never reach the client log.
const browserErrors = [];
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const watch = (p) => {
  const note = (text) => { browserErrors.push(text); if (browserErrors.length > 200) browserErrors.shift(); };
  p.on('pageerror', (e) => note(`pageerror: ${e.message}`));
  p.on('console', (m) => { if (m.type() === 'error' || m.type() === 'warning') note(`${m.type()}: ${m.text()}`); });
  p.on('worker', (w) => w.on('console', (m) => { if (m.type() === 'error') note(`worker: ${m.text()}`); }));
};

// Attaching leaves the app's own window and session alone: close() only disconnects.
async function attach(endpoint) {
  await close();
  try {
    browser = await chromium.connectOverCDP(endpoint);
    for (const p of browser.contexts().flatMap((c) => c.pages())) {
      if (await p.evaluate(() => !!window.clientControl).catch(() => false)) { page = p; break; }
    }
  } catch {
    // CEF in the desktop app refuses Playwright's connectOverCDP (Browser.setDownloadBehavior is not supported).
    browser = null;
    page = await cdpGamePage(endpoint);
  }
  if (!page) { await close(); throw new Error(`no game page at ${endpoint}`); }
  attached = true;
  layout = LAYOUT[/PORT_SCREEN=(\d+x\d+)/.exec(page.url())?.[1]] || LAYOUT.default;
  watch(page);
  return `attached to ${page.url()}`;
}

async function open({ url = defaults.url, params = defaults.params, headed = defaults.headed, attach: endpoint = defaults.attach } = {}) {
  if (endpoint) return attach(endpoint);
  await close();
  browser = await chromium.launch({
    headless: !headed,
    channel: process.env.DRIVE_CHANNEL || (windows ? 'chrome' : undefined),
    args: [...(windows ? ['--use-angle=d3d11'] : []), '--enable-gpu', '--ignore-gpu-blocklist', '--enable-unsafe-swiftshader',
      ...(process.env.CHROME_ARGS ? process.env.CHROME_ARGS.split(' ') : [])],
  });
  page = await browser.newPage({ viewport: { width: 1800, height: 1200 } });
  watch(page);
  layout = LAYOUT[/PORT_SCREEN=(\d+x\d+)/.exec(params)?.[1]] || LAYOUT.default;
  // Message boxes answer themselves with their default button so nothing waits on a human.
  // The packet log feeds packets and wait_for.
  const query = [params, /PORT_PACKET_LOG=/.test(params) ? '' : 'PORT_PACKET_LOG=1'].filter(Boolean).join('&');
  await page.goto(`${url}?autodismiss=1&${query}`);
  return 'client opened';
}

async function close() {
  // Closing a CDP connection only disconnects; the attached app keeps running.
  if (browser) await browser.close().catch(() => { });
  page?.disconnect?.();
  browser = page = null;
  attached = false;
}

// Raw CDP on the game page, with the page calls the tools use: evaluate, focus, url, on, screenshot, mouse and keyboard.
const NAMED_KEYS = { Escape: [27, 'Escape'], Enter: [13, 'Enter', '\r'], Tab: [9, 'Tab'], Backspace: [8, 'Backspace'],
  Delete: [46, 'Delete'], Space: [32, 'Space', ' '], ' ': [32, 'Space', ' '], ArrowLeft: [37, 'ArrowLeft'], ArrowUp: [38, 'ArrowUp'],
  ArrowRight: [39, 'ArrowRight'], ArrowDown: [40, 'ArrowDown'], Shift: [16, 'ShiftLeft'], Control: [17, 'ControlLeft'], Alt: [18, 'AltLeft'] };
function keyInfo(key) {
  const named = NAMED_KEYS[key];
  if (named) return { key: named[2] ?? key, code: named[1], vk: named[0], text: named[2] };
  const f = /^F(\d{1,2})$/.exec(key);
  if (f) return { key, code: key, vk: 111 + Number(f[1]) };
  if (key.length !== 1) throw new Error(`unknown key ${key}`);
  const upper = key.toUpperCase();
  const code = /\d/.test(key) ? `Digit${key}` : /[A-Z]/.test(upper) ? `Key${upper}` : '';
  return { key, code, vk: /[A-Z0-9]/.test(upper) ? upper.charCodeAt(0) : key.charCodeAt(0), text: key };
}

async function cdpGamePage(endpoint) {
  const targets = await (await fetch(new URL('/json/list', endpoint))).json();
  for (const t of targets.filter((t) => t.type === 'page' && t.webSocketDebuggerUrl)) {
    const p = await cdpPage(t).catch(() => null);
    if (!p) continue;
    if (await p.evaluate(() => !!window.clientControl).catch(() => false)) return p;
    p.disconnect();
  }
  return null;
}

async function cdpPage(target) {
  const ws = new WebSocket(target.webSocketDebuggerUrl, { perMessageDeflate: false, maxPayload: 256 * 1024 * 1024 });
  await new Promise((resolve, reject) => { ws.once('open', resolve); ws.once('error', reject); });
  let id = 0;
  const pending = new Map(), handlers = { console: [], pageerror: [] };
  ws.on('message', (data) => {
    const m = JSON.parse(data.toString());
    if (m.id && pending.has(m.id)) {
      const { resolve, reject } = pending.get(m.id);
      pending.delete(m.id);
      if (m.error) reject(new Error(m.error.message)); else resolve(m.result);
    } else if (m.method === 'Runtime.exceptionThrown') {
      const d = m.params.exceptionDetails;
      for (const h of handlers.pageerror) h({ message: d.exception?.description || d.text });
    } else if (m.method === 'Runtime.consoleAPICalled') {
      const type = m.params.type, text = m.params.args.map((a) => a.value ?? a.description ?? '').join(' ');
      for (const h of handlers.console) h({ type: () => type, text: () => text });
    }
  });
  ws.on('close', () => { for (const { reject } of pending.values()) reject(new Error('CDP connection closed')); pending.clear(); });
  const send = (method, params = {}) => new Promise((resolve, reject) => {
    if (ws.readyState !== ws.OPEN) return reject(new Error('CDP connection closed'));
    pending.set(++id, { resolve, reject });
    ws.send(JSON.stringify({ id, method, params }));
  });
  let mouse = { x: 0, y: 0 };
  // Every event carries the buttons still down, as a real mouse's do: a move during a drag says the button is held,
  // and a page that lets go of buttons a move no longer reports would otherwise end the drag on its first move.
  const BUTTON_BITS = { left: 1, right: 2, middle: 4 };
  let held = 0;
  const mouseEvent = (type, button = 'none', clickCount = 0) => {
    if (type === 'mousePressed') held |= BUTTON_BITS[button] ?? 0;
    if (type === 'mouseReleased') held &= ~(BUTTON_BITS[button] ?? 0);
    return send('Input.dispatchMouseEvent', { type, x: mouse.x, y: mouse.y, button, buttons: held, clickCount });
  };
  const keyEvent = (type, key) => {
    const k = keyInfo(key);
    return send('Input.dispatchKeyEvent', { type: type === 'keyDown' && !k.text ? 'rawKeyDown' : type, key: k.key, code: k.code,
      windowsVirtualKeyCode: k.vk, nativeVirtualKeyCode: k.vk, ...(type === 'keyDown' && k.text ? { text: k.text, unmodifiedText: k.text } : {}) });
  };
  const p = {
    url: () => target.url,
    disconnect: () => ws.close(),
    on: (event, handler) => handlers[event]?.push(handler),
    evaluate: async (fn, arg) => {
      const expression = typeof fn === 'function' ? `(${fn})(${arg === undefined ? '' : JSON.stringify(arg)})` : fn;
      const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, userGesture: true });
      if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
      return r.result.value;
    },
    focus: (selector) => p.evaluate((s) => document.querySelector(s)?.focus(), selector),
    screenshot: async ({ clip }) => Buffer.from((await send('Page.captureScreenshot', { format: 'png', clip: { ...clip, scale: 1 } })).data, 'base64'),
    mouse: {
      move: async (x, y, { steps = 1 } = {}) => {
        const from = mouse;
        for (let i = 1; i <= steps; i++) {
          mouse = { x: from.x + ((x - from.x) * i) / steps, y: from.y + ((y - from.y) * i) / steps };
          await mouseEvent('mouseMoved');
        }
      },
      down: ({ button = 'left' } = {}) => mouseEvent('mousePressed', button, 1),
      up: ({ button = 'left' } = {}) => mouseEvent('mouseReleased', button, 1),
    },
    keyboard: {
      down: (key) => keyEvent('keyDown', key),
      up: (key) => keyEvent('keyUp', key),
      type: async (text, { delay = 0 } = {}) => {
        for (const ch of text) { await keyEvent('keyDown', ch); await keyEvent('keyUp', ch); if (delay) await sleep(delay); }
      },
    },
  };
  await send('Runtime.enable');
  return p;
}

const ensurePage = async () => { if (!page) await open(); return page; };
const control = async (req) => (await ensurePage()).evaluate((r) => window.clientControl.request(r), req);
const logText = () => page.evaluate(() => (window.allLog || []).join('\n'));

async function waitLog(re, seconds, after = 0) {
  for (let i = 0; i < seconds; i++) {
    const t = await logText();
    if (re.test(t.slice(after))) return true;
    if (/FATAL/.test(t)) throw new Error(t.split('\n').find((l) => /FATAL/.test(l)));
    await sleep(1000);
  }
  return false;
}

// Packets the client sent or received after seq, newest last, filtered by header, direction and text, at most the last
// limit of them. The filter runs in the page, so a poll copies only those lines out of the log, not the whole log.
async function packetsSince(seq, filter = {}, limit = Infinity) {
  const found = await page.evaluate(({ seq, header, direction, contains, limit }) => {
    const log = window.packetLog;
    if (!log) return null;
    const list = [];
    for (let i = log.list.length - 1; i >= 0 && log.list[i].seq > seq && (limit === null || list.length < limit); i--) {
      const p = log.list[i];
      if (direction && p.direction !== direction) continue;
      if (contains && !p.raw.includes(contains)) continue;
      if (header) { const f = p.raw.split(' ', 2); if (f[0] !== header && f[1] !== header) continue; }
      list.push(p);
    }
    return { seq: log.seq, list: list.reverse() };
  }, { seq, header: filter.header, direction: filter.direction, contains: filter.contains, limit: Number.isFinite(limit) ? limit : null });
  if (!found) throw new Error('this client keeps no packet log: open it with PORT_PACKET_LOG=1 (the launcher\'s packet logger setting)');
  return found;
}
const packetSeq = async () => (page ? (await page.evaluate(() => window.packetLog?.seq ?? 0).catch(() => 0)) : 0);
// Where wait_for starts: the packet count just before the last action, so a reply that came before the call is not missed.
let actionSeq = 0;

// A window button's result with what the client sent for it: the packets it logged since the call, after a moment for the
// send to go out. Without a packet log the result comes back alone.
async function pressed(req) {
  const result = await control(req);
  await sleep(600);
  const sent = await packetsSince(actionSeq, { direction: 'send' }).then(({ list }) => list.map((p) => p.raw), () => null);
  return sent ? { ...result, sent } : result;
}

async function waitFor({ header, direction, contains, dialog, timeout = 30 }) {
  await ensurePage();
  if (!header && !contains && !dialog) throw new Error('give a packet header, a text it contains or a dialog text');
  for (const end = Date.now() + timeout * 1000; ; await sleep(250)) {
    if (header || contains) {
      const { list } = await packetsSince(actionSeq, { header, direction, contains });
      if (list.length) return list[0];
    }
    if (dialog) {
      const box = (await control({ op: 'dialogs' })).find((d) => [d.text, d.yes, d.no].some((t) => t.toLowerCase().includes(dialog.toLowerCase())));
      if (box) return box;
    }
    if (Date.now() >= end) throw new Error(`nothing matched within ${timeout} s`);
    await guardTick();
  }
}

async function waitState(test, seconds) {
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await sleep(500)) {
    const s = await control({ op: 'state' }).catch(() => null);
    if (s && test(s)) return s;
  }
  return null;
}

// Our own browser gets the canvas at 1680x1050; an attached app keeps its window size and coordinates are scaled to it.
async function canvasOrigin() {
  return page.evaluate(({ width, height, resize }) => {
    const c = document.getElementById('screen');
    if (resize) {
      c.style.maxWidth = 'none';
      c.style.width = `${width}px`;
      c.style.height = `${height}px`;
    }
    const b = c.getBoundingClientRect(), dpr = window.devicePixelRatio || 1;
    return { x: b.left, y: b.top, sx: b.width / width, sy: b.height / height, width: b.width, height: b.height, dpr,
      shot: { width: Math.round(b.width * dpr), height: Math.round(b.height * dpr) } };
  }, { ...CANVAS, resize: !attached });
}

// The game reads one press or release per frame, so at a low frame rate typed text and clicks queue up in the page.
// The input tools return once the game has read all of it, so the next screenshot or state shows its effect.
async function settleInput(seconds = 30) {
  const started = Date.now();
  while (Date.now() - started < seconds * 1000) {
    const left = await page.evaluate(() => window.inputBacklog?.() ?? 0).catch(() => 0);
    if (left <= 0) return Date.now() - started;
    await sleep(50);
  }
  throw new Error(`the game had not read the input after ${seconds} s`);
}
const inputDone = (verb, waited) => json(waited > 1000 ? `${verb}; the game read it ${(waited / 1000).toFixed(1)} s later` : verb);

// Held for about a frame each way: the client samples input once per frame. [x,y] are screenshot pixels; the login
// layout positions pass layout: true and are in the 1680x1050 space.
async function click([x, y], { button = 'left', double = false, layout: scaled = false } = {}) {
  await ensurePage();
  const o = await canvasOrigin();
  const [px, py] = scaled ? [x * o.sx, y * o.sy] : [x / o.dpr, y / o.dpr];
  await page.mouse.move(o.x + px, o.y + py, { steps: 5 });
  await sleep(300);
  for (let k = 0; k < (double ? 2 : 1); k++) {
    await page.mouse.down({ button });
    await sleep(double ? 25 : 150);
    await page.mouse.up({ button });
    if (double) await sleep(25);
  }
}

// Press at the first point, move there in steps with the button held, and release at the second, as a hand drags an
// item from the inventory onto a window or the floor.
async function drag([x, y], [x2, y2], { button = 'left', steps = 10 } = {}) {
  await ensurePage();
  const o = await canvasOrigin();
  const at = (px, py) => [o.x + px / o.dpr, o.y + py / o.dpr];
  await page.mouse.move(...at(x, y), { steps: 5 });
  await sleep(300);
  await page.mouse.down({ button });
  try {
    await sleep(200);
    await page.mouse.move(...at(x2, y2), { steps });
    await sleep(300);
  } finally {
    await page.mouse.up({ button });
  }
}

// The client is in the world a few seconds before it draws the map: a screenshot taken then is black.
async function waitDrawn(seconds) {
  const o = await canvasOrigin();
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await sleep(250)) {
    const jpeg = await page.screenshot({ type: 'jpeg', quality: 50, scale: 'css', clip: { x: o.x, y: o.y, width: o.width, height: o.height } });
    const brightness = await page.evaluate(async (data) => {
      const bitmap = await createImageBitmap(await (await fetch(`data:image/jpeg;base64,${data}`)).blob(), { resizeWidth: 64, resizeHeight: 40 });
      const context = new OffscreenCanvas(64, 40).getContext('2d');
      context.drawImage(bitmap, 0, 0);
      const pixels = context.getImageData(0, 0, 64, 40).data;
      let sum = 0;
      for (let i = 0; i < pixels.length; i += 4) sum += pixels[i] + pixels[i + 1] + pixels[i + 2];
      return sum / (pixels.length / 4) / 3;
    }, jpeg.toString('base64'));
    if (brightness > 8) return true;
  }
  return false;
}

function writePng(file, png) {
  const path = resolve(file);
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, png);
  return path;
}

async function screenshot({ save } = {}) {
  await ensurePage();
  const o = await canvasOrigin();
  const png = await page.screenshot({ clip: { x: o.x, y: o.y, width: o.width, height: o.height } });
  const saved = save ? `, saved to ${writePng(save, png)}` : '';
  return [{ type: 'image', data: png.toString('base64'), mimeType: 'image/png' },
    json(`${o.shot.width}x${o.shot.height}: click and enter_world's slot take these pixel coordinates${saved}`)];
}

// Two saved screenshots side by side under their captions, drawn by a throwaway headless page so the game page and
// an attached app are left alone.
async function beforeAfter({ before, after, out, labels = ['Before', 'After'] }) {
  const images = [before, after].map((file) => {
    if (!existsSync(file)) throw new Error(`no screenshot at ${file}`);
    return `data:image/png;base64,${readFileSync(file).toString('base64')}`;
  });
  const composer = await chromium.launch({ headless: true });
  try {
    const sheet = await composer.newPage();
    const png = Buffer.from(await sheet.evaluate(async ({ images, labels }) => {
      const loaded = await Promise.all(images.map((src) => new Promise((ok, fail) => {
        const img = new Image(); img.onload = () => ok(img); img.onerror = () => fail(new Error('not a PNG')); img.src = src;
      })));
      const gap = 16, caption = 40;
      const canvas = document.createElement('canvas');
      canvas.width = loaded[0].width + loaded[1].width + gap;
      canvas.height = Math.max(loaded[0].height, loaded[1].height) + caption;
      const g = canvas.getContext('2d');
      g.fillStyle = '#ffffff'; g.fillRect(0, 0, canvas.width, canvas.height);
      g.fillStyle = '#000000'; g.font = 'bold 24px sans-serif'; g.textBaseline = 'middle';
      let x = 0;
      loaded.forEach((img, i) => { g.fillText(labels[i], x + 8, caption / 2); g.drawImage(img, x, caption); x += img.width + gap; });
      return atob(canvas.toDataURL('image/png').split(',')[1]).split('').map((c) => c.charCodeAt(0));
    }, { images, labels }));
    return [{ type: 'image', data: png.toString('base64'), mimeType: 'image/png' }, json(`saved to ${writePng(out, png)}`)];
  } finally {
    await composer.close();
  }
}

async function enterWorld({ slot = defaults.slot } = {}) {
  await ensurePage();
  if (!await waitLog(/closesocket /, 240)) throw new Error('login did not complete');
  await sleep(4000);
  await click(layout.server, { layout: true });
  await sleep(2000);
  const before = (await logText()).length;
  await click(layout.channel, { layout: true });
  // The world server's address depends on the server list, so any new connection counts.
  if (!await waitLog(/connect \S+ -> ok/, 60, before)) throw new Error('no world connection');
  await sleep(3000);
  for (let attempt = 0; attempt < 2; attempt++) {
    await (slot ? click(slot) : click(layout.slot, { layout: true }));
    await sleep(2000);
    await click(layout.start, { layout: true });
    const s = await waitState((st) => st.inWorld && st.character.hp > 0, 30);
    if (s) {
      await waitDrawn(20);
      return s.character;
    }
  }
  throw new Error('did not enter the world: if the slot was empty, pass slot as the character\'s [x,y] on a character-select screenshot (or start the MCP with --slot x,y)');
}

// The guard eats or drinks below an HP or MP percentage and accepts chosen yes/no boxes. It runs before every tool,
// inside walk and wait_for loops, and once a second while the MCP is idle.
const guard = { hpBelow: null, hpItem: null, mpBelow: null, mpItem: null, foodBelow: null, foodItem: null, safeRadius: 6, accept: [],
  endTalkAfter: null, cooldown: 4, events: [], used: {} };
let talkSince = 0;
let guarding = false;
// A restart of the MCP must not leave a character unguarded mid-fight.
if (defaults.guard && existsSync(defaults.guard)) {
  try { Object.assign(guard, JSON.parse(readFileSync(defaults.guard, 'utf8'))); } catch (e) { console.error(`guard settings in ${defaults.guard} not read: ${e.message}`); }
}
async function guardTick() {
  if (!page || guarding || !(guard.hpItem || guard.mpItem || guard.foodItem || guard.accept.length || guard.endTalkAfter !== null)) return;
  guarding = true;
  try {
    const note = (event) => {
      guard.events.push({ time: new Date().toISOString(), ...event });
      guard.events.splice(0, Math.max(0, guard.events.length - 50));
      logAction('guard', {}, json(event));
    };
    const s = await control({ op: 'state', kinds: ['none'] });
    // A dead character (0 %) waits for the revive box; eating then only wastes the item.
    if (s.inWorld && s.character.hp > 0) {
      for (const [stat, below, vnum] of [['hp', guard.hpBelow, guard.hpItem], ['mp', guard.mpBelow, guard.mpItem]]) {
        if (!vnum || below === null || s.character[stat] > below || Date.now() - (guard.used[stat] || 0) < guard.cooldown * 1000) continue;
        guard.used[stat] = Date.now();
        const used = await control({ op: 'use_item', vnum }).then(() => true, (e) => { note({ stat, vnum, error: String(e?.message || e) }); return false; });
        if (used) note({ stat, percent: s.character[stat], used: vnum });
      }
      // Food sits the character down, so it waits until no monster is within safeRadius.
      const food = guard.foodItem, hp = s.character.hp;
      if (food && guard.foodBelow !== null && hp <= guard.foodBelow && !s.character.sitting
        && Date.now() - (guard.used.food || 0) >= guard.cooldown * 1000) {
        const near = (await worldState({ kinds: ['monsters'], radius: guard.safeRadius })).monsters ?? [];
        if (!near.length) {
          guard.used.food = Date.now();
          const used = await control({ op: 'use_item', vnum: food }).then(() => true, (e) => { note({ stat: 'food', vnum: food, error: String(e?.message || e) }); return false; });
          if (used) note({ stat: 'food', percent: hp, used: food });
        }
      }
    }
    // The client drops a talk window by itself after 30 s without sending its End Dialogue command, which a
    // time-space room waits for.
    if (guard.endTalkAfter !== null) {
      if (!(await control({ op: 'npc_dialog' })).open) talkSince = 0;
      else if (!talkSince) talkSince = Date.now();
      if (talkSince && Date.now() - talkSince >= guard.endTalkAfter * 1000) {
        talkSince = 0;
        const ended = await control({ op: 'close_npc_dialog' });
        note({ endedTalk: ended.closed });
      }
    }
    if (guard.accept.length) {
      for (const d of await control({ op: 'dialogs' })) {
        const rule = guard.accept.find((t) => [d.text, d.yes, d.no].some((x) => x.toLowerCase().includes(t.toLowerCase())));
        if (!rule) continue;
        await control({ op: 'answer', index: d.index, yes: true });
        note({ accepted: d.text, rule });
      }
    }
  } catch { } finally { guarding = false; }
}
function setGuard(a) {
  if (a.off) Object.assign(guard, { hpBelow: null, hpItem: null, mpBelow: null, mpItem: null, foodBelow: null, foodItem: null, accept: [], endTalkAfter: null });
  for (const [arg, key] of [['hp_below', 'hpBelow'], ['hp_item', 'hpItem'], ['mp_below', 'mpBelow'], ['mp_item', 'mpItem'], ['food_below', 'foodBelow'],
    ['food_item', 'foodItem'], ['safe_radius', 'safeRadius'], ['accept', 'accept'], ['end_talk_after', 'endTalkAfter'], ['cooldown', 'cooldown']]) if (a[arg] !== undefined && a[arg] !== null) guard[key] = a[arg];
  const { events, used, ...config } = guard;
  if (defaults.guard) writeFileSync(defaults.guard, JSON.stringify(config));
  return { ...config, events: events.slice(-10) };
}

// The client walks up to the entity before it acts, so this returns once the character has stood still for a second.
async function interact({ id, kind, wait = true, timeout = 20 }) {
  await control({ op: 'interact', id, kind });
  if (!wait) return 'walking';
  let last = null, still = 0;
  for (const end = Date.now() + timeout * 1000; Date.now() < end; await sleep(250)) {
    await guardTick();
    const c = (await control({ op: 'state', kinds: ['none'] })).character;
    if (!c) break;
    still = last && last.x === c.x && last.y === c.y ? still + 1 : 0;
    if (still >= 4) return c;
    last = c;
  }
  return { ...(await control({ op: 'state', kinds: ['none'] })).character, timedOut: true };
}

// Portals of the current map: the gp packets since the last at (map change) in the packet log.
async function portals() {
  return control({ op: 'portals' });
}

// Sitting and standing take a server round trip; the character's flag flips when it lands.
async function rest({ timeout = 5 } = {}) {
  const before = (await control({ op: 'state', kinds: ['none'] })).character?.sitting;
  await control({ op: 'rest' });
  for (const end = Date.now() + timeout * 1000; Date.now() < end; await sleep(200)) {
    const c = (await control({ op: 'state', kinds: ['none'] })).character;
    if (c && c.sitting !== before) return c;
  }
  throw new Error(`still ${before ? 'sitting' : 'standing'} after ${timeout} s`);
}

// A skill still cooling down (often from the auto-attack interact starts) is waited for, up to wait seconds.
async function useSkill({ cast_id: castId, target = 0, wait = 5, self: onSelf = false }) {
  if (onSelf && target) throw new Error('give a target or self, not both');
  for (const end = Date.now() + wait * 1000; ; await sleep(200)) {
    const skill = (await control({ op: 'skills' })).find((k) => k.castId === castId);
    if (!skill || skill.ready || Date.now() >= end) break;
    await guardTick();
  }
  // The client casts at its selected target, and a selection made in the same call is not in place yet.
  if (target) {
    let s = await worldState({ kinds: ['none'] });
    if (s.target?.id !== target) {
      await control({ op: 'select', id: target });
      for (const end = Date.now() + 2000; (s = await worldState({ kinds: ['none'] })).target?.id !== target && Date.now() < end;) await sleep(100);
      if (s.target?.id !== target) throw new Error(`could not select ${target}`);
    }
  }
  const seq = await packetSeq();
  await control({ op: 'skill', castId, target, onSelf });
  // With the packet log on, the cast counts only once the client has sent it. A hit can delay or cancel the cast, so
  // it is tried once more while the skill is still off cooldown.
  // Only a u_s/u_as for this cast id counts: the client can walk up and swing the basic attack (cast id 0) instead.
  if (seq) {
    const cast = new RegExp(`^(\\d+ )?u_(s|as) ${castId} `);
    let other;
    for (let attempt = 0; attempt < 2; attempt++) {
      for (const end = Date.now() + 3000; Date.now() < end; await sleep(100)) {
        const { list } = await packetsSince(seq, { direction: 'send' });
        if (list.some((p) => cast.test(p.raw))) return attempt ? 'cast on the second try' : 'cast';
        other ??= list.find((p) => /^(\d+ )?u_(s|as) /.test(p.raw))?.raw.replace(/^\d+ /, '');
      }
      if (attempt || !(await control({ op: 'skills' })).find((k) => k.castId === castId)?.ready) break;
      await control({ op: 'skill', castId, target, onSelf });
    }
    throw new Error(`the client sent no u_s for skill ${castId}${target ? ` on ${target}` : onSelf ? ' on the character' : ''}${other ? ` (it sent ${other} instead)` : ''}`);
  }
  return 'cast';
}

// The pickup walks to the item first; done once the item has left the ground.
async function pickUp({ id, timeout = 15 }) {
  await control({ op: 'pickup', id });
  for (const end = Date.now() + timeout * 1000; Date.now() < end; await sleep(250)) {
    await guardTick();
    const s = await control({ op: 'state', kinds: ['items'] });
    if (!s.inWorld || !s.items) throw new Error(`left the world while picking up item ${id}`);
    if (!s.items.some((i) => i.id === id)) return { pickedUp: id, character: s.character };
  }
  throw new Error(`item ${id} is still on the ground after ${timeout} s`);
}

// Monsters the server has reported dead (packet log) are left out, though the client still draws them.
async function worldState(filters) {
  const s = await control({ op: 'state', ...filters });
  const dead = await page.evaluate(() => window.deadEntities ?? {});
  const alive = (e) => !(e.kind === 'monster' && dead[`3:${e.id}`]);
  if (s.monsters) s.monsters = s.monsters.filter(alive);
  if (s.target && !alive(s.target)) s.target = { ...s.target, dead: true };
  return s;
}

async function walk({ x, y, wait = true, timeout = 30, through_portal: throughPortal = false }) {
  await ensurePage();
  // A sitting character ignores floor clicks, so the walk would only report a stall: stand up first.
  if ((await control({ op: 'state', kinds: ['none'] })).character?.sitting) await rest();
  // Stepping on (or next to) a portal cell sends the character through it. Taking a portal on purpose still keeps the
  // route off every other one, such as a time-space's exit.
  const all = await portals();
  const known = throughPortal ? all.filter((p) => cells(p, { x, y }) > 1) : all;
  const near = throughPortal ? null : known.find((p) => cells(p, { x, y }) <= 1);
  if (near) throw new Error(`[${x},${y}] is on or next to portal ${near.id} at [${near.x},${near.y}] to map ${near.map}: pick another cell, or pass through_portal to take it`);
  if (!wait) {
    // Without waiting there is a single leg, so with portals around it is only sent when it cannot pass one.
    if (known.length) {
      const from = (await control({ op: 'state', kinds: ['none'] })).character;
      const grid = await control({ op: 'grid' });
      const avoid = portalAvoid(known, from);
      const path = gridPath(grid, from, { x, y }, avoid);
      if (!path) throw new Error(`no walkable path from [${from.x},${from.y}] to [${x},${y}] that keeps off the portals`);
      if (path.length < 2 && known.some((p) => p.x === from.x && p.y === from.y)) throw new Error('one step off the portal the character stands on can take it back: walk at least two cells');
      if (!legSafe(grid, from, { x, y }, avoid, path.length)) throw new Error(`the way to [${x},${y}] may pass a portal: walk with wait to follow a route around it`);
    }
    await control({ op: 'walk', x, y });
    return 'walking';
  }
  const end = Date.now() + timeout * 1000;
  // With portals around, the route is planned around them up front; otherwise the client's own walk goes first, and
  // since it gives up on long detours, a stalled walk is retried along waypoints from the map grid.
  // Read once for the whole walk: read again per leg, a move finishing between two legs would pass for the starting room.
  const room = { map: (await control({ op: 'state', kinds: ['none'] })).character?.map, portals: all };
  let c = known.length ? null : await walkLeg(x, y, end, room);
  if (c?.changedMap) return c.character;
  if (c?.arrived) return throughPortal ? afterPortal(c.character, end, room) : c.character;
  if (c?.timedOut) throw new Error(`timed out at [${c.character.x},${c.character.y}] on the way to [${x},${y}]`);
  const from = c?.character ?? (await control({ op: 'state', kinds: ['none'] })).character;
  const grid = await control({ op: 'grid' });
  // A portal's own cell can be marked blocked on the grid: the route then ends next to it and steps on last.
  const blocked = grid && grid.rows[y]?.[x] !== '.';
  if (blocked && !throughPortal) throw new Error(`[${x},${y}] is not walkable`);
  // In a narrow passage a portal's neighbours can be the only way, so a route that passes next to one is the fallback.
  const route = (avoid) => ({ avoid, path: blocked ? viaNeighbour(grid, from, { x, y }, avoid) : gridPath(grid, from, { x, y }, avoid) });
  const wide = route(portalAvoid(known, from));
  const { avoid, path } = wide.path ? wide : route(portalAvoid(known, from, 0));
  if (!path) throw new Error(`no walkable path from [${from.x},${from.y}] to [${x},${y}]${known.length ? ' that keeps off the portals' : ''}`);
  if (!path.length) return from;
  // The client picks its own route between waypoints, so near portals a leg is shortened until none of its routes
  // can pass one; a single step is always safe.
  // A walk that ends one step off the portal the character stands on can take it back, so that first leg is longer.
  const onPortal = known.some((p) => p.x === from.x && p.y === from.y);
  for (let at = from, i = Math.min(WAYPOINT, path.length) - 1; ; i = Math.min(i + WAYPOINT, path.length - 1)) {
    const first = path.indexOf(at) + 1 + (onPortal && at === from && path.length > 1 ? 1 : 0);
    while (known.length && i > first && !legSafe(grid, at, path[i], avoid, i - path.indexOf(at))) i--;
    const p = path[i];
    at = p;
    c = await walkLeg(p.x, p.y, end, room);
    if (c.changedMap) return c.character;
    if (!c.arrived) throw new Error(`stopped at [${c.character.x},${c.character.y}] on the way to [${x},${y}] (waypoint [${p.x},${p.y}]${c.timedOut ? ', timed out' : ''})`);
    if (i === path.length - 1) return throughPortal ? afterPortal(c.character, end, room) : c.character;
  }
}
const WAYPOINT = 8;

// Every room of a time-space can use the same map number, and portal ids are unique within a run: a portal list that
// shares no id with the one before is another room. A list still empty while the room loads says nothing.
async function leftRoom(before, c) {
  if (c.map !== before.map) return true;
  if (!before.portals.length) return false;
  const now = await portals();
  return now.length > 0 && !now.some((p) => before.portals.some((b) => b.id === p.id));
}

// The server moves the character a moment after it steps on a portal; until then the client still shows the old room.
async function afterPortal(arrived, end, room) {
  for (const stop = Math.min(end, Date.now() + 10000); Date.now() < stop; await sleep(250)) {
    const c = (await control({ op: 'state', kinds: ['none'] })).character;
    if (c && await leftRoom(room, c)) return settled(c);
  }
  return arrived;
}

// After a map change, the character's cell once it has stopped moving on the new map. The client keeps walking toward
// the old target on the new map, so it is stopped as soon as the new map's cell shows up: the first one read can still
// be the old map's for a moment, and is trusted only once it has held for a second and a half.
async function settled(c) {
  const first = { x: c.x, y: c.y };
  let stopped = false;
  for (let i = 0; i < 24; i++) {
    await sleep(250);
    const n = (await control({ op: 'state', kinds: ['none'] })).character;
    if (!n || n.map !== c.map) { if (n) c = n; continue; }
    if (!stopped && (n.x !== first.x || n.y !== first.y || i >= 5)) {
      stopped = true;
      await stopWalk(n);
    } else if (stopped && n.x === c.x && n.y === c.y) return { ...n, changedMap: true };
    c = n;
  }
  return { ...c, changedMap: true };
}

// A walk that ends on or next to a portal arms the client's portal request, so the character standing on an arrival
// portal would go straight back. Near a portal it is stopped on the closest cell two away from every portal instead,
// on the side where the map goes on and reached in one leg no route of which passes another portal; elsewhere on its own cell.
async function stopWalk(at) {
  const known = await portals();
  if (!known.some((p) => cells(p, at) <= 1)) return control({ op: 'walk', x: at.x, y: at.y });
  const grid = await control({ op: 'grid' });
  const to = clearOfPortals(grid, at, known);
  if (to) await control({ op: 'walk', x: to.x, y: to.y });
}

// A portal at the mouth of a dead end has clear cells on both sides: the side with the most room is where the map goes on.
function clearOfPortals(grid, from, known) {
  if (!grid) return null;
  const avoid = portalAvoid(known, from);
  const room = roomOffPortals(grid, known);
  let best = null;
  for (let d = 2; d <= 6; d++)
    for (let cy = from.y - d; cy <= from.y + d; cy++)
      for (let cx = from.x - d; cx <= from.x + d; cx++) {
        const c = { x: cx, y: cy, room: room(cx, cy), far: Math.abs(cx - from.x) + Math.abs(cy - from.y) };
        if (cells(c, from) !== d || !c.room) continue;
        if (best && (c.room < best.room || (c.room === best.room && (cells(best, from) < d || best.far <= c.far)))) continue;
        const path = gridPath(grid, from, c, avoid);
        if (path && legSafe(grid, from, c, avoid, path.length)) best = c;
      }
  return best;
}

// How many cells can be walked to from a cell without coming next to a portal; 0 for a cell that is blocked or next to one.
function roomOffPortals({ width: w, height: h, rows }, known) {
  const open = (x, y) => x >= 0 && y >= 0 && x < w && y < h && rows[y][x] === '.' && !known.some((p) => cells(p, { x, y }) < 2);
  const sizes = new Map();
  return (x, y) => {
    if (!open(x, y)) return 0;
    if (!sizes.has(y * w + x)) {
      const seen = new Set([y * w + x]);
      for (const n of seen) {
        const nx = n % w, ny = (n / w) | 0;
        for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1]])
          if (open(nx + dx, ny + dy)) seen.add((ny + dy) * w + nx + dx);
      }
      for (const n of seen) sizes.set(n, seen.size);
    }
    return sizes.get(y * w + x);
  };
}

// Leaving an arrival portal is allowed: around the portal the character stands next to, only its own cell is avoided.
function portalAvoid(known, from, margin = 1) {
  const start = new Set(known.filter((p) => cells(p, from) <= 1));
  return (cx, cy) => known.some((p) => cells(p, { x: cx, y: cy }) <= (start.has(p) ? 0 : margin));
}

const cells = (a, b) => Math.max(Math.abs(a.x - b.x), Math.abs(a.y - b.y));

// Every shortest eight-direction route from a to b stays on cells c with |a,c| + |c,b| = |a,b|. A leg is safe when it
// takes steps = |a,b| cells, so the client's shortest route stays in that area, and no walkable cell there is near a
// portal.
function legSafe(grid, a, b, avoid, steps) {
  const d = cells(a, b);
  if (!grid || steps !== d) return false;
  for (let cy = Math.min(a.y, b.y) - d; cy <= Math.max(a.y, b.y) + d; cy++)
    for (let cx = Math.min(a.x, b.x) - d; cx <= Math.max(a.x, b.x) + d; cx++) {
      const c = { x: cx, y: cy };
      if ((cx === a.x && cy === a.y) || cells(a, c) + cells(c, b) !== d) continue;
      if (grid.rows[cy]?.[cx] === '.' && avoid(cx, cy)) return false;
    }
  return true;
}

async function walkLeg(x, y, end, room) {
  if (Date.now() >= end) return { arrived: false, timedOut: true, character: (await control({ op: 'state', kinds: ['none'] })).character };
  await control({ op: 'walk', x, y });
  let last = null, still = 0, c = null, away = 0;
  for (; Date.now() < end; await sleep(500)) {
    await guardTick();
    c = (await control({ op: 'state', kinds: ['none'] })).character;
    // A portal on the way loads another map; the character is missing from the state while it loads.
    if (!c) { if (++away > 20) throw new Error('not in the world'); continue; }
    if (await leftRoom(room, c)) return { arrived: false, changedMap: true, character: await settled(c) };
    if (c.x === x && c.y === y) return { arrived: true, character: c };
    still = last && last.x === c.x && last.y === c.y ? still + 1 : 0;
    if (still >= 6) return { arrived: false, character: c };
    last = c;
  }
  return { arrived: false, timedOut: true, character: c ?? (await control({ op: 'state', kinds: ['none'] })).character };
}

function viaNeighbour(grid, from, to, avoid) {
  let best = null;
  for (let dy = -1; dy <= 1; dy++)
    for (let dx = -1; dx <= 1; dx++) {
      if (!dx && !dy) continue;
      const n = { x: to.x + dx, y: to.y + dy };
      const path = n.x === from.x && n.y === from.y ? [] : gridPath(grid, from, n, avoid);
      if (path && (!best || path.length < best.length)) best = path;
    }
  return best && [...best, to];
}

// Breadth-first search over the walkability grid, eight directions, no corner cutting.
function gridPath(grid, from, to, avoid = () => false) {
  if (!grid) return null;
  const { width: w, height: h, rows } = grid;
  const open = (x, y) => x >= 0 && y >= 0 && x < w && y < h && rows[y][x] === '.' && !avoid(x, y);
  if (!open(to.x, to.y)) return null;
  const prev = new Int32Array(w * h).fill(-1), start = from.y * w + from.x, goal = to.y * w + to.x;
  prev[start] = start;
  for (let queue = [start], head = 0; head < queue.length;) {
    const cur = queue[head++];
    if (cur === goal) break;
    const cx = cur % w, cy = (cur / w) | 0;
    for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1], [1, 1], [1, -1], [-1, 1], [-1, -1]]) {
      const nx = cx + dx, ny = cy + dy, n = ny * w + nx;
      if (!open(nx, ny) || prev[n] >= 0 || (dx && dy && (!open(cx + dx, cy) || !open(cx, cy + dy)))) continue;
      prev[n] = cur;
      queue.push(n);
    }
  }
  if (prev[goal] < 0) return null;
  const path = [];
  for (let n = goal; n !== start; n = prev[n]) path.unshift({ x: n % w, y: (n / w) | 0 });
  return path;
}

const json = (v) => ({ type: 'text', text: typeof v === 'string' ? v : JSON.stringify(v, null, 1) });
const id = { type: 'integer', description: 'Entity id, from client_state' };
const kind = { type: 'string', enum: ['monster', 'npc', 'player'], description: 'Which list the id is in, when a monster, an NPC and a player share it; the first match otherwise' };
const obj = (properties = {}, required = []) => ({ type: 'object', properties, required });

const TOOLS = [
  { name: 'client_open', description: 'Open the browser client on the login screen (closes a running one). Other tools open it on demand.',
    inputSchema: obj({ url: { type: 'string' }, params: { type: 'string', description: 'Extra page query, e.g. PORT_SCREEN=1280x720' }, headed: { type: 'boolean' },
      attach: { type: 'string', description: 'DevTools endpoint of a running desktop app (CLIENTLAB_DEVTOOLS_PORT), e.g. http://127.0.0.1:9222' } }),
    run: (a) => open(a).then(json) },
  { name: 'client_close', description: 'Close the browser client, or disconnect from an attached desktop app without closing it.', inputSchema: obj(), run: () => close().then(() => json('closed')) },
  { name: 'enter_world', description: 'Pick the first server and channel and enter the world with a character slot. Returns the character.',
    inputSchema: obj({ slot: { type: 'array', items: { type: 'integer' }, description: 'The character\'s [x,y] on a character-select screenshot; defaults to --slot, else the first NosCore slot' } }),
    run: (a) => enterWorld(a).then(json) },
  { name: 'client_state', description: 'Frames shown per second, the character (id, name, map, cell, level, HP/MP, sitting), current target, and the monsters, NPCs, players and ground items the client knows on this map.',
    inputSchema: obj({ radius: { type: 'integer', description: 'Only entities within this many cells of the character' },
      vnums: { type: 'array', items: { type: 'integer' }, description: 'Only these monster, NPC or item vnums' },
      kinds: { type: 'array', items: { type: 'string' }, description: 'Only these lists: monsters, npcs, players, items' } }),
    run: async (a) => {
      const s = await worldState({ radius: a.radius, vnums: a.vnums, kinds: a.kinds });
      // Frames shown per second: input and animations run at this pace, so a low value explains a slow client.
      const fps = await page.evaluate(() => window.gameStats?.fps).catch(() => undefined);
      return json(fps === undefined ? s : { fps, ...s });
    } },
  { name: 'skills', description: 'Learned skills with cast id, range, area, MP cost and whether each is off cooldown.', inputSchema: obj(), run: () => control({ op: 'skills' }).then(json) },
  { name: 'inventory', description: 'Items of every inventory pocket: 0 equipment, 1 main, 2 etc, 3 miniland, 6 specialist, 7 costume, 9 mount, 10 raid (vnum, pocket, slot, amount, name).', inputSchema: obj(), run: () => control({ op: 'inventory' }).then(json) },
  { name: 'map_grid', description: 'The walkability grid of the current map: one row string per y, "." walkable, "#" blocked.', inputSchema: obj(), run: () => control({ op: 'grid' }).then(json) },
  { name: 'walk', description: 'Walk to a cell like a floor click (standing up first if sitting); the mates in control (clicked on, see pet_select) are ordered along as a click orders them. Waits for arrival unless wait is false.',
    inputSchema: obj({ x: { type: 'integer' }, y: { type: 'integer' }, wait: { type: 'boolean' }, timeout: { type: 'number', description: 'Seconds' },
      through_portal: { type: 'boolean', description: 'Allow a cell on or next to a portal (refused otherwise)' } }, ['x', 'y']),
    run: (a) => walk(a).then(json) },
  { name: 'select', description: 'Select a monster, NPC or player as the target, like clicking it once.', inputSchema: obj({ id, kind }, ['id']), run: (a) => control({ op: 'select', id: a.id, kind: a.kind }).then(json) },
  { name: 'interact', description: 'Act on an entity like clicking it: walk up to it, then attack a monster with the armed skill or talk to an NPC. Waits until the character has stopped walking unless wait is false.',
    inputSchema: obj({ id, kind, wait: { type: 'boolean' }, timeout: { type: 'number', description: 'Seconds' } }, ['id']), run: (a) => interact(a).then(json) },
  { name: 'use_skill', description: 'Arm a skill by cast id (0 is the basic attack) and use it on a target or with self on your own character, like the skill bar.',
    inputSchema: obj({ cast_id: { type: 'integer' }, target: id, self: { type: 'boolean', description: 'Cast at your own character (a heal or buff that takes a target), as a click on yourself with the skill armed' }, wait: { type: 'number', description: 'Seconds to wait for the skill to come off cooldown, default 5' } }, ['cast_id']),
    run: (a) => useSkill(a).then(json) },
  { name: 'pick_up', description: 'Pick up a ground item by id: walks to it and waits until it has left the ground.',
    inputSchema: obj({ id, timeout: { type: 'number', description: 'Seconds' } }, ['id']), run: (a) => pickUp(a).then(json) },
  { name: 'portals', description: 'Portals of the current map as the client keeps them: id, cell, destination map, type.', inputSchema: obj(),
    run: async () => { await ensurePage(); return json(await portals()); } },
  { name: 'collect', description: 'Collect from a collectable map object (an NPC entry).', inputSchema: obj({ id }, ['id']), run: (a) => control({ op: 'collect', id: a.id }).then(json) },
  { name: 'use_item', description: 'Use an inventory item the way a double click does (wear equipment; potion, scroll, wing, box, quest item), by vnum or by pocket and slot.',
    inputSchema: obj({ vnum: { type: 'integer' }, pocket: { type: 'integer' }, slot: { type: 'integer' } }),
    run: (a) => control({ op: 'use_item', vnum: a.vnum, pocket: a.pocket, slot: a.slot }).then(json) },
  { name: 'dialogs', description: 'Open yes/no boxes (questions, confirmations, revive, teleport offers): their text and what Yes and No would answer. Info boxes (a message with one Confirm button) are listed with info: true.',
    inputSchema: obj(), run: async () => {
      const boxes = await control({ op: 'dialogs' });
      for (const info of await control({ op: 'info_boxes' })) boxes.push({ info: true, ...info, hint: 'info box: info_confirm presses Confirm' });
      const talk = await control({ op: 'npc_dialog' });
      if (talk.open) boxes.push({ talk: true, text: `an NPC talk window is open on page ${talk.page} of ${talk.pages}: talk_page turns it, talk_choose presses a line, close_talk presses the last (End Dialogue)`, options: talk.options });
      const offer = await control({ op: 'offer' });
      if (offer.open) boxes.push({ offer: true, text: `an offer window waits to send "${offer.command}": answer_offer accepts or goes back`, command: offer.command });
      const reward = await control({ op: 'reward_window' });
      if ((await control({ op: 'time_space_window' })).open) boxes.push({ timeSpace: true, text: 'the time-space window is open: time_space_start presses START' });
      if (reward.open && !reward.drawn) boxes.push({ reward: true, text: 'the reward window is open: draw_item presses Draw Item' });
      return json(boxes);
    } },
  { name: 'info_confirm', description: 'Press Confirm on an open info box (a message such as "Your inventory is full!" or "Enter the price."), as its button does: the one whose text contains text, else the one at index, else the first.',
    inputSchema: obj({ text: { type: 'string' }, index: { type: 'integer' } }),
    run: (a) => pressed({ op: 'info_confirm', text: a.text, index: a.index }).then(json) },
  { name: 'close_talk', description: 'End the NPC talk by pressing its last line (End Dialogue), turning to the last page first, which sends what the server waits for, such as the n_run that starts a time-space room. A window whose last page has no line is just closed. interact and draw_item do this first.',
    inputSchema: obj(), run: () => pressed({ op: 'close_npc_dialog' }).then(json) },
  { name: 'answer_offer', description: 'Answer the offer window some talk lines open (Get Quest): accept sends the line\'s command, as its first button does; otherwise it goes back to the talk.',
    inputSchema: obj({ accept: { type: 'boolean' } }, ['accept']), run: (a) => pressed({ op: 'answer_offer', accept: a.accept }).then(json) },
  { name: 'talk_choose', description: 'Press a line of the NPC talk window, by index or by part of its text, as a click on it does; dialogs lists the lines with the command each sends. A line such as Get Quest opens an offer window instead (reported as offer): answer_offer then sends it.',
    inputSchema: obj({ index: { type: 'integer' }, text: { type: 'string' } }), run: (a) => pressed({ op: 'talk_choose', index: a.index ?? 0, text: a.text }).then(json) },
  { name: 'talk_page', description: 'Turn the NPC talk window to its next page (its ▶ button, like a click on the text), or with last to its last page (▶|, like Escape), where End Dialogue and the other lines appear. Returns the page before and after and the lines now shown.',
    inputSchema: obj({ last: { type: 'boolean' } }), run: (a) => pressed({ op: 'talk_page', last: !!a.last }).then(json) },
  { name: 'answer_dialog', description: 'Press Yes or No on an open yes/no box: the one whose text or answers contain text, else the one at index, else the first.',
    inputSchema: obj({ yes: { type: 'boolean' }, text: { type: 'string', description: 'Part of the box text or of its answers, e.g. "Continue here" or "#revival"' },
      index: { type: 'integer' } }, ['yes']),
    run: (a) => pressed({ op: 'answer', yes: a.yes, text: a.text, index: a.index }).then(json) },
  { name: 'guard', description: 'Keep the character alive between calls: use hp_item (a potion) when HP is at or below hp_below percent, the same for MP, eat food_item out of combat, and press Yes on any box whose text or answers contain one of accept (e.g. "Teleport", "#revival^0"), and end a talk window left open end_talk_after seconds. Checked before every tool, during walk and wait_for, and every second when idle. No arguments returns the settings and the last things it did; off clears it.',
    inputSchema: obj({ hp_below: { type: 'integer' }, hp_item: { type: 'integer' }, mp_below: { type: 'integer' }, mp_item: { type: 'integer' },
      accept: { type: 'array', items: { type: 'string' } },
      food_item: { type: 'integer', description: 'Food to eat at or below food_below percent HP, only with no monster within safe_radius cells (it sits the character down)' },
      food_below: { type: 'integer' }, safe_radius: { type: 'integer', description: 'Default 6' }, cooldown: { type: 'number', description: 'Seconds between two uses, default 4' },
      end_talk_after: { type: 'number', description: 'End any NPC talk window open this many seconds through its End Dialogue line (0 = at once); the client drops it after 30 s without sending it' },
      off: { type: 'boolean' } }),
    run: async (a) => json(setGuard(a)) },
  { name: 'wait_for', description: 'Wait for a packet (by header, direction and/or text) sent or received since the last action, or for a yes/no box whose text contains dialog. Returns the packet or the box.',
    inputSchema: obj({ header: { type: 'string', description: 'Packet header, e.g. at, c_info, sayi' }, direction: { type: 'string', enum: ['send', 'recv'] },
      contains: { type: 'string' }, dialog: { type: 'string' }, timeout: { type: 'number', description: 'Seconds, default 30' } }),
    run: (a) => waitFor(a).then(json) },
  { name: 'packets', description: 'The last packets the client sent and received (newest last), optionally filtered by header, direction and text.',
    inputSchema: obj({ header: { type: 'string' }, direction: { type: 'string', enum: ['send', 'recv'] }, contains: { type: 'string' },
      last: { type: 'integer', description: 'How many, default 30' } }),
    run: async (a) => { await ensurePage(); return json((await packetsSince(0, a, a.last > 0 ? a.last : 30)).list.map((p) => `${p.direction} ${p.raw}`)); } },
  { name: 'draw_item', description: 'Press Draw Item on the reward window (time-space score, raid box), as its button does: the client sends rsel and the server answers with repay. Closes a talk window first.',
    inputSchema: obj(), run: () => pressed({ op: 'draw_item' }).then(json) },
  { name: 'time_space_start', description: 'Press START on the time-space window a stone opens (rbr), as its button does; the client picks the request it sends (the result lists it). record presses the record-attempt button instead.',
    inputSchema: obj({ record: { type: 'boolean' } }), run: (a) => pressed({ op: 'time_space_start', record: !!a.record }).then(json) },
  { name: 'quests', description: 'The quests of the quest panel: index, slot (what qt sends), quest id, and which is selected.',
    inputSchema: obj(), run: () => control({ op: 'quests' }).then(json) },
  { name: 'quest_reward_or_give_up', description: 'Select a quest in the quest panel (by quest id or slot) and press the panel\'s quest button, as the clicks do. The client asks to confirm, and the box text in the result says which: for a quest whose objectives the client counts as done it asks to collect the reward (answer_dialog yes sends qt 4 <slot>), otherwise to give the quest up (yes sends qt 3 <slot>). In slot 5 it only ever offers the reward.',
    inputSchema: obj({ quest: { type: 'integer' }, slot: { type: 'integer' } }),
    run: (a) => { if (a.quest === undefined && a.slot === undefined) throw new Error('give a quest id or a slot'); return pressed({ op: 'quest_button', quest: a.quest, slot: a.slot }).then(json); } },
  { name: 'bazaar_search', description: 'Search the open NosBazaar window: type name into its Name field (empty lists everything), then for page 0 press Search, or for a later page do what its page arrows do. The client builds and sends c_blist (listed under sent) and refuses a one-letter name with a message; received holds the rc_blist answer when it came within 5 s.',
    inputSchema: obj({ name: { type: 'string' }, page: { type: 'integer', description: 'Page counted from 0, default 0' } }),
    run: async (a) => {
      const result = await pressed({ op: 'bazaar_search', name: a.name ?? '', page: a.page ?? 0 });
      if (!result.sent?.length) return json(result);
      const answer = await waitFor({ header: 'rc_blist', direction: 'recv', timeout: 5 }).catch(() => null);
      return json({ ...result, received: answer?.raw ?? null });
    } },
  { name: 'bazaar_list', description: 'List an inventory item on the open NosBazaar window as a player does: open its List tab and the item\'s inventory pocket, drop the item on the List tab\'s slot, enter the amount in the box a stack opens, type the price per unit and press List. The client checks them and sends c_reg (listed under sent); dialogs holds any box it opened instead, such as a refusal.',
    inputSchema: obj({ pocket: { type: 'integer', description: 'Inventory pocket: 0 equipment, 1 main, 2 etc' }, slot: { type: 'integer' },
      amount: { type: 'integer', description: 'Units of a stack to list, default 1' }, price: { type: 'integer', description: 'Gold per unit' } }, ['pocket', 'slot', 'price']),
    run: (a) => pressed({ op: 'bazaar_list', pocket: a.pocket, slot: a.slot, amount: a.amount ?? 1, price: a.price }).then(json) },
  { name: 'parcels', description: 'The received parcels the Postbox lists, by parcel id, and whether the Postbox is open.',
    inputSchema: obj(), run: () => control({ op: 'parcels' }).then(json) },
  { name: 'parcel_receive', description: 'Press Receive on a received parcel of the Postbox, as its button does (the client sends pcl 4 then pcl 2 with the parcel id). remove presses the row\'s delete button instead, which opens a Delete? box: answer_dialog yes sends pcl 5.',
    inputSchema: obj({ id: { type: 'integer', description: 'Parcel id, from parcels' }, remove: { type: 'boolean' } }, ['id']),
    run: (a) => pressed({ op: 'parcel_button', id: a.id, remove: !!a.remove }).then(json) },
  { name: 'shop', description: 'What the open NPC shop windows offer, read by scrolling their grids as the scroll bar does: the items (shop slot, which buy sends, vnum and name), the skills of a skill shop or of the Academy\'s class skills tab (vnum, name, whether the client lets the character learn it), and that tab\'s plus skills with the basic skill each upgrades.',
    inputSchema: obj(), run: () => control({ op: 'shop' }).then(json) },
  { name: 'shop_buy', description: 'Buy an item of the open NPC shop window by shop slot through its own amount box: the shop slot opens the box, the amount is typed into it and its OK is pressed, and the client sends buy (listed under sent).',
    inputSchema: obj({ slot: { type: 'integer', description: 'Shop slot, from shop' }, amount: { type: 'integer', description: 'Default 1' } }, ['slot']),
    run: (a) => pressed({ op: 'shop_buy', slot: a.slot, amount: a.amount ?? 1 }).then(json) },
  { name: 'shop_learn', description: 'Click a skill of the open skill shop window or of the Academy\'s class skills tab by skill vnum, as the player does (a plus skill after selecting its basic skill). The client asks to confirm a skill the character may learn (answer_dialog yes plays the learning bar, then sends buy with the skill) and does nothing for one it may not.',
    inputSchema: obj({ vnum: { type: 'integer', description: 'Skill vnum, from shop' } }, ['vnum']),
    run: (a) => pressed({ op: 'shop_learn', vnum: a.vnum }).then(json) },
  { name: 'pets', description: 'The mates (pets and partners) the client drives: id, vnum, name, cell, HP %, current order, stance, and inControl (the player clicked on it, so floor clicks and walk move it).',
    inputSchema: obj(), run: () => control({ op: 'mates' }).then(json) },
  { name: 'pet_attack', description: 'Order the mates to attack a monster, as a click on it with the mates in control does (the client then sends suctl). A monster with a dialog is hit this way only.',
    inputSchema: obj({ target: id, pet: { type: 'integer', description: 'Click on this mate first (it then stays in control for later walks); the mates already in control when left out' } }, ['target']),
    run: (a) => control({ op: 'pet_attack', target: a.target, pet: a.pet }).then(json) },
  { name: 'pet_select', description: 'Click on one of the player\'s own mates, which puts it in control: walk then moves it along, as a floor click does.',
    inputSchema: obj({ pet: { type: 'integer', description: 'Mate id, from pets' } }, ['pet']),
    run: (a) => control({ op: 'pet_select', pet: a.pet }).then(json) },
  { name: 'pet_move', description: 'Order the mates to walk to a cell, as a floor click with the mates in control does (the client sends ptctl).',
    inputSchema: obj({ x: { type: 'integer' }, y: { type: 'integer' }, pet: { type: 'integer', description: 'Click on this mate first (it then stays in control for later walks); the mates already in control when left out' } }, ['x', 'y']),
    run: (a) => control({ op: 'pet_move', x: a.x, y: a.y, pet: a.pet }).then(json) },
  { name: 'rest', description: 'Sit down or stand up; returns once the server has confirmed it.', inputSchema: obj({ timeout: { type: 'number', description: 'Seconds' } }),
    run: (a) => rest(a).then(json) },
  { name: 'screenshot', description: 'The game screen, with its size in pixels; click takes the same pixel coordinates. save also writes the PNG to that file.',
    inputSchema: obj({ save: { type: 'string', description: 'PNG file to write (folders are created)' } }), run: (a) => screenshot(a) },
  { name: 'before_after', description: 'Put two saved screenshots side by side under captions (Before and After by default) and write the PNG to out, for a pull request.',
    inputSchema: obj({ before: { type: 'string' }, after: { type: 'string' }, out: { type: 'string' },
      labels: { type: 'array', items: { type: 'string' }, description: 'The two captions' } }, ['before', 'after', 'out']),
    run: (a) => beforeAfter(a) },
  { name: 'click', description: 'Click the game screen at [x,y] in screenshot pixels, for windows and dialogues.',
    inputSchema: obj({ x: { type: 'integer' }, y: { type: 'integer' }, button: { type: 'string', enum: ['left', 'right'] }, double: { type: 'boolean' } }, ['x', 'y']),
    run: (a) => click([a.x, a.y], a).then(() => settleInput()).then((w) => inputDone('clicked', w)) },
  { name: 'drag', description: 'Drag with the mouse from [x,y] to [x2,y2] in screenshot pixels, the button held all the way, as for an item moved from the inventory onto a window, a slot or the floor. With the right button it turns the camera, and dragging down tilts it to look from higher up: do that where a front wall hides the room, as in many cave rooms.',
    inputSchema: obj({ x: { type: 'integer' }, y: { type: 'integer' }, x2: { type: 'integer' }, y2: { type: 'integer' },
      button: { type: 'string', enum: ['left', 'right'] }, steps: { type: 'integer', description: 'Moves between the two points (10 by default)' } }, ['x', 'y', 'x2', 'y2']),
    run: (a) => drag([a.x, a.y], [a.x2, a.y2], a).then(() => settleInput()).then((w) => inputDone('dragged', w)) },
  { name: 'press_key', description: 'Press a key (Playwright key name, e.g. i, Escape, Enter, F1), or a combination held together such as Shift+KeyQ for the partner skill bar.',
    inputSchema: obj({ key: { type: 'string' } }, ['key']),
    run: async (a) => { await ensurePage(); await page.focus('#screen'); const keys = a.key.length > 1 ? a.key.split('+').filter(Boolean) : [a.key]; for (const k of keys) await page.keyboard.down(k); await sleep(120); for (const k of keys.reverse()) await page.keyboard.up(k); return inputDone('pressed', await settleInput()); } },
  { name: 'type_text', description: 'Type text into the focused game field (open the chat with Enter first).',
    inputSchema: obj({ text: { type: 'string' } }, ['text']),
    run: async (a) => { await ensurePage(); await page.focus('#screen'); await typeText(a.text); return inputDone('typed', await settleInput()); } },
  { name: 'client_log', description: 'The last lines of the client log, then recent browser errors.', inputSchema: obj({ lines: { type: 'integer' } }),
    run: async (a) => {
      await ensurePage();
      const lines = (await logText()).split('\n').slice(-(a.lines || 50));
      return json([...lines, ...browserErrors.slice(-20).map((e) => `browser ${e}`)].join('\n'));
    } },
  { name: 'client_memory', description: 'What the running game holds, in bytes: the size of its heap, what is allocated and free in it, and the parts of the game files kept. For watching a long session.',
    inputSchema: obj(), run: () => control({ op: 'memory' }).then(json) },
  { name: 'read_memory', description: 'Read client memory (for finding new structures).',
    inputSchema: obj({ address: { type: 'integer' }, length: { type: 'integer' } }, ['address', 'length']),
    run: async (a) => json(Buffer.from((await control({ op: 'read', address: a.address, length: a.length })).bytes).toString('hex')) },
  { name: 'find_signature', description: 'Find a byte pattern ("55 8B EC ?? ..") in the client code; returns its address or 0.',
    inputSchema: obj({ signature: { type: 'string' } }, ['signature']), run: (a) => control({ op: 'scan', signature: a.signature }).then(json) },
  { name: 'call_function', description: 'Call a client function with Delphi\'s register convention (EAX, EDX, ECX, then up to three stack arguments) on the game thread.',
    inputSchema: obj({ address: { type: 'integer' }, eax: { type: 'integer' }, edx: { type: 'integer' }, ecx: { type: 'integer' }, stack: { type: 'array', items: { type: 'integer' } } }, ['address']),
    run: (a) => control({ op: 'call', address: a.address, eax: a.eax ?? 0, edx: a.edx ?? 0, ecx: a.ecx ?? 0, stack: a.stack ?? [] }).then(json) },
  { name: 'client_api', description: 'Addresses the client functions and globals resolved to in this build (0 = not found).', inputSchema: obj(), run: () => control({ op: 'api' }).then(json) },
];

// Playwright has no key for a letter outside the US layout, so it is pressed as Windows does it: with VK_PACKET.
async function typeText(text) {
  const unknown = [...text].find((ch) => ch.length > 1);
  if (unknown) throw new Error(`the client has no character ${unknown}`);
  for (const ch of text) {
    if (/[\n\x20-\x7e]/.test(ch)) { await page.keyboard.type(ch, { delay: 100 }); continue; }
    await page.evaluate((key) => {
      const press = (type) => document.getElementById('screen').dispatchEvent(new KeyboardEvent(type, { key, keyCode: 0xe7, bubbles: true, cancelable: true }));
      press('keydown');
      press('keyup');
    }, ch);
    await sleep(100);
  }
}

// One tool call, as both the MCP and the step runner make it: { invalid } for a call that never ran, else the MCP result.
async function callTool(name, args) {
  const tool = TOOLS.find((t) => t.name === name);
  if (!tool) return { invalid: `unknown tool ${name}` };
  const invalid = invalidArgs(tool.inputSchema, args);
  if (invalid) return { invalid: `${tool.name}: ${invalid}` };
  try {
    if (tool.name !== 'guard' && tool.name !== 'client_close' && tool.name !== 'client_open') await guardTick();
    if (!QUIET.has(tool.name)) actionSeq = await packetSeq();
    const content = await tool.run(args);
    logAction(tool.name, args, content);
    return { content: [content].flat() };
  } catch (e) {
    logAction(tool.name, args, null, String(e?.message || e));
    return { content: [json(String(e?.message || e))], isError: true };
  }
}

// ---- steps for shell scripts: [tool, args] pairs (or { tool, args }), plus ['sleep', { ms }] ----
// Each step prints one line; images are left out, so a screenshot a script needs is saved with `save`.
// The steps stop at the first failure, so a script does not click on through a screen it never reached.
function parseSteps(text) {
  const steps = JSON.parse(text);
  if (!Array.isArray(steps)) throw new Error('steps must be a JSON array');
  return steps.map((step) => {
    const [tool, args = {}] = Array.isArray(step) ? step : [step?.tool, step?.args];
    if (typeof tool !== 'string') throw new Error(`a step needs a tool name: ${JSON.stringify(step)}`);
    return [tool, args];
  });
}
async function runSteps(steps, print) {
  for (const [tool, args] of steps) {
    const started = Date.now();
    if (tool === 'sleep') {
      if (!Number.isFinite(args.ms)) { print(`sleep: ms is required`); return false; }
      await sleep(args.ms);
      continue;
    }
    const called = await callTool(tool, args);
    const text = called.invalid ?? called.content.filter((c) => c.type === 'text').map((c) => c.text).join('\n');
    const failed = !!(called.invalid || called.isError);
    print(`${failed ? 'FAILED ' : ''}${tool} ${JSON.stringify(args)} (${Date.now() - started} ms): ${text}`);
    if (failed) return false;
  }
  return true;
}
const stepsArg = arg('--steps', '');
const stepsText = stepsArg.startsWith('@') ? readFileSync(stepsArg.slice(1), 'utf8') : stepsArg;
if (stepsText && arg('--to', '')) {
  // A client of a running MCP's --http port: it keeps the browser, this process only prints.
  const response = await fetch(new URL('/steps', arg('--to')), { method: 'POST', body: stepsText }).catch((e) => {
    process.stderr.write(`no MCP answers at ${arg('--to')}: ${e.message}\n`);
    process.exit(2);
  });
  process.stdout.write(await response.text());
  process.exit(response.ok ? 0 : 1);
}

// ---- JSON-RPC over stdio, one message per line ----
const send = (m) => process.stdout.write(`${JSON.stringify({ jsonrpc: '2.0', ...m })}\n`);
async function handle(m) {
  if (m === null || typeof m !== 'object' || Array.isArray(m)) return send({ id: null, error: { code: -32600, message: 'invalid request' } });
  if (m.id === undefined) return;
  try {
    switch (m.method) {
      case 'initialize':
        return send({ id: m.id, result: { protocolVersion: m.params?.protocolVersion || '2025-06-18', capabilities: { tools: {} },
          serverInfo: { name: 'clientlab', version: '1.0.0' } } });
      case 'ping': return send({ id: m.id, result: {} });
      case 'tools/list':
        return send({ id: m.id, result: { tools: TOOLS.map(({ name, description, inputSchema }) => ({ name, description, inputSchema })) } });
      case 'tools/call': {
        const called = await callTool(m.params?.name, m.params?.arguments || {});
        return send({ id: m.id, ...(called.invalid ? { error: { code: -32602, message: called.invalid } } : { result: called }) });
      }
      default: return send({ id: m.id, error: { code: -32601, message: `unknown method ${m.method}` } });
    }
  } catch (e) {
    send({ id: m.id, error: { code: -32603, message: String(e?.message || e) } });
  }
}

// Tool calls run one after another: they share one page and one game thread.
let queue = Promise.resolve(), pending = 0, idleTick = false;
setInterval(() => {
  if (pending || idleTick) return;
  idleTick = true;
  queue = queue.then(guardTick).catch(() => { }).finally(() => { idleTick = false; });
}, 1000).unref();
const enqueue = (work) => {
  pending++;
  const run = queue.then(work);
  queue = run.catch(() => { }).finally(() => pending--);
  return run;
};
const httpPort = arg('--http', '');
if (httpPort) {
  // Loopback only: these steps click, type and read the game's memory.
  http.createServer(async (req, res) => {
    if (req.method !== 'POST' || new URL(req.url, 'http://x').pathname !== '/steps') { res.writeHead(404).end('POST a JSON array of steps to /steps\n'); return; }
    let body = '';
    for await (const chunk of req) body += chunk;
    let steps;
    try { steps = parseSteps(body); } catch (e) { res.writeHead(400).end(`${e.message}\n`); return; }
    const lines = [];
    const ok = await enqueue(() => runSteps(steps, (line) => lines.push(line))).catch((e) => { lines.push(String(e?.message || e)); return false; });
    res.writeHead(ok ? 200 : 422, { 'content-type': 'text/plain' }).end(`${lines.join('\n')}\n`);
  }).listen(Number(httpPort), '127.0.0.1', () => process.stderr.write(`clientlab MCP takes steps at http://127.0.0.1:${httpPort}/steps\n`));
}
if (stepsText) {
  let ok = false;
  try { ok = await enqueue(() => runSteps(parseSteps(stepsText), (line) => process.stdout.write(`${line}\n`))); }
  catch (e) { process.stderr.write(`${e.message}\n`); }
  if (!httpPort) { await close(); process.exit(ok ? 0 : 1); }
}
createInterface({ input: process.stdin }).on('line', (line) => {
  if (!line.trim()) return;
  let m;
  try { m = JSON.parse(line); } catch { return send({ id: null, error: { code: -32700, message: 'parse error' } }); }
  enqueue(() => handle(m)).catch(() => { });
}).on('close', () => { if (!httpPort) queue.then(close).then(() => process.exit(0)); });
process.on('SIGTERM', () => close().then(() => process.exit(0)));
