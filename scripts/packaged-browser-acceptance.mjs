// Opt-in packaged browser smoke test. Run only in an isolated, offline Linux environment.
// Use the extracted package's Node; see docs/development/testing.md for preparation and isolation.
// Preparation downloads Chromium; acceptance itself must run offline.
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { cp, mkdtemp, readFile, readlink, readdir, rename, rm, stat, writeFile, mkdir } from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';

const model = 'fixture-model';
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));

// Match the server's resolution and cache naming, without hard-coding a revision.
function relativeChromium(staging, executable) {
  assert.ok(path.isAbsolute(executable), 'Driver returned a non-absolute executable path.');
  const relative = path.relative(staging, executable);
  const parts = relative.split(path.sep);
  assert.ok(parts.length >= 2 && /^chromium-\d+$/.test(parts[0]) && parts.every(part => part && part !== '.' && part !== '..'),
    'Driver returned an invalid Chromium executable path.');
  return relative;
}

function driverEnvironment(staging) {
  const env = { ...process.env, PLAYWRIGHT_BROWSERS_PATH: staging, CI: '1' };
  for (const key of ['PLAYWRIGHT_DOWNLOAD_HOST', 'PLAYWRIGHT_CHROMIUM_DOWNLOAD_HOST', 'PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD', 'NODE_OPTIONS', 'NODE_PATH']) delete env[key];
  return env;
}

function resolveChromium(root, staging) {
  const node = path.join(root, 'app', '.playwright', 'node', 'linux-x64', 'node');
  const packagePath = path.join(root, 'app', '.playwright', 'package');
  const result = spawnSync(node, ['-e', 'process.stdout.write(require(process.argv[1]).chromium.executablePath())', packagePath],
    { env: driverEnvironment(staging), encoding: 'utf8' });
  assert.equal(result.status, 0, `Packaged driver could not resolve Chromium: ${result.error ?? result.stderr}`);
  return relativeChromium(staging, result.stdout);
}

async function prepare(root, cache) {
  assert.ok(root && path.isAbsolute(root) && cache && path.isAbsolute(cache), 'Supply absolute package and new cache paths.');
  // mkdir is exclusive: never modify an existing cache, including a user's managed cache.
  await mkdir(cache);
  try {
    const staging = path.join(cache, 'install');
    const relative = resolveChromium(root, staging);
    const node = path.join(root, 'app', '.playwright', 'node', 'linux-x64', 'node');
    const cli = path.join(root, 'app', '.playwright', 'package', 'cli.js');
    console.log('Downloading pinned Chromium with the packaged driver into the new disposable cache.');
    const result = spawnSync(node, [cli, 'install', 'chromium', '--no-shell'], { env: driverEnvironment(staging), stdio: 'inherit' });
    assert.equal(result.status, 0, `Packaged Chromium install failed: ${result.error ?? result.status}`);
    assert.ok((await stat(path.join(staging, relative))).isFile(), 'Pinned Chromium executable missing after install.');
    const revision = relative.split(path.sep)[0].slice('chromium-'.length);
    await rename(staging, path.join(cache, `playwright-linux-x64-${revision}`));
    console.log(`Disposable seed ready: ${cache}`);
  } catch (error) {
    await rm(cache, { recursive: true, force: true });
    throw error;
  }
}

// The provider refuses to progress unless the actual prior browser tool output matches.
function answer(input, pageUrl) {
  const tools = new Set((input.tools || []).map(t => t.function.name));
  const messages = input.messages || [];
  // A title request may offer read and bash; only the main execution offers web_read.
  if (!tools.has('web_read')) {
    const pruning = messages.some(m => JSON.stringify(m.content).includes('Candidates:'));
    return { text: pruning ? '{"keptIds":["browser"]}' : 'Browser acceptance' };
  }
  assert.ok(tools.has('browser'), 'The main chat was not offered the browser tool.');
  const lastUser = messages.findLastIndex(m => m.role === 'user');
  const results = messages.slice(lastUser + 1).filter(m => m.role === 'tool');
  const text = result => typeof result.content === 'string' ? result.content : JSON.stringify(result.content);
  if (!results.length)
    return { id: 'navigate', args: { action: 'navigate', url: pageUrl } };
  if (results.length === 1) {
    const output = text(results[0]);
    assert.match(output, /Before action/);
    const ref = output.match(/button\s+["']?Change["']?[^\n]*\[ref=(e\d+)\]/i)?.[1];
    assert.ok(ref, `button ref not found: ${output}`);
    return { id: 'click', args: { action: 'click', ref } };
  }
  assert.match(text(results[1]), /After action/);
  if (results.length === 2) {
    assert.ok(tools.has('web_read'));
    return { id: 'read', tool: 'web_read', args: { url: pageUrl.replace('/page', '/blocked') } };
  }
  assert.equal(results.length, 3);
  assert.match(text(results[2]), /destination was refused by the public-web egress restriction/i);
  return { text: 'Browser acceptance complete' };
}

function stream(res, result) {
  res.writeHead(200, { 'Content-Type': 'text/event-stream' });
  const chunk = (delta, finish_reason) => res.write(`data: ${JSON.stringify({ id: 'fixture', object: 'chat.completion.chunk', created: 1700000000, model, choices: [{ index: 0, delta, finish_reason }] })}\n\n`);
  if (result.id) {
    chunk({ role: 'assistant', tool_calls: [{ index: 0, id: `call_${result.id}`, type: 'function', function: { name: result.tool || 'browser', arguments: JSON.stringify(result.args) } }] }, null);
    chunk({}, 'tool_calls');
  } else chunk({ role: 'assistant', content: result.text }, 'stop');
  res.end('data: [DONE]\n\n');
}

if (process.argv[2] === '--self-test') {
  const staging = path.join(os.tmpdir(), 'staging');
  assert.equal(relativeChromium(staging, path.join(staging, 'chromium-123', 'chrome-linux', 'chrome')), path.join('chromium-123', 'chrome-linux', 'chrome'));
  assert.throws(() => relativeChromium(staging, path.join(os.tmpdir(), 'elsewhere', 'chromium-123', 'chrome')));
  assert.throws(() => relativeChromium(staging, path.join(staging, 'chromium-x', 'chrome')));
  assert.throws(() => relativeChromium(staging, 'chromium-123/chrome'));
  assert.throws(() => resolveChromium(path.join(staging, 'missing-package'), staging));
  const existing = await mkdtemp(path.join(os.tmpdir(), 'urd-browser-seed-test-'));
  try {
    await writeFile(path.join(existing, 'keep'), 'untouched');
    await assert.rejects(prepare(staging, existing), { code: 'EEXIST' });
    assert.equal(await readFile(path.join(existing, 'keep'), 'utf8'), 'untouched');
    const failed = path.join(existing, 'failed');
    await assert.rejects(prepare(path.join(staging, 'missing-package'), failed));
    await assert.rejects(stat(failed), { code: 'ENOENT' });
  } finally {
    await rm(existing, { recursive: true, force: true });
  }
  const base = { tools: [{ function: { name: 'browser' } }, { function: { name: 'web_read' } }], messages: [{ role: 'user', content: 'test' }] };
  const auxiliary = { tools: [{ function: { name: 'read' } }, { function: { name: 'bash' } }] };
  assert.equal(answer({ ...auxiliary, messages: base.messages }, '').text, 'Browser acceptance');
  assert.deepEqual(JSON.parse(answer({ ...auxiliary, messages: [{ role: 'user', content: 'Candidates: browser' }] }, '').text).keptIds, ['browser']);
  assert.equal(answer(base, 'http://127.0.0.1/').id, 'navigate');
  base.messages.push({ role: 'tool', content: '- text: Before action\n- button "Change" [ref=e3]' });
  assert.deepEqual(answer(base, '').args, { action: 'click', ref: 'e3' });
  base.messages.push({ role: 'tool', content: 'After action' });
  assert.equal(answer(base, 'http://127.0.0.1/page').tool, 'web_read');
  base.messages.push({ role: 'tool', content: 'The destination was refused by the public-web egress restriction.' });
  assert.equal(answer(base, '').text, 'Browser acceptance complete');
  assert.throws(() => answer({ ...base, messages: [base.messages[0], { role: 'tool', content: 'failure' }] }, ''));
  const testServer = http.createServer((req, res) => stream(res, answer(base, 'http://127.0.0.1/page')));
  await new Promise(resolve => testServer.listen(0, '127.0.0.1', resolve));
  const response = await fetch(`http://127.0.0.1:${testServer.address().port}/`);
  assert.equal(response.headers.get('content-type'), 'text/event-stream');
  assert.match(await response.text(), /Browser acceptance complete/);
  testServer.closeAllConnections();
  await new Promise(resolve => testServer.close(resolve));
  console.log('Fixture state machine and HTTP stream passed.');
  process.exit(0);
}

assert.equal(process.platform, 'linux', 'This check currently supports Linux only.');
assert.equal(process.arch, 'x64', 'This check currently supports Linux x64 only.');
assert.notEqual(process.getuid(), 0, 'Run this check as an ordinary user.');
if (process.argv[2] === '--prepare') {
  assert.equal(process.env.URD_BROWSER_PREPARE, '1', 'Set URD_BROWSER_PREPARE=1 to permit a Chromium download.');
  await prepare(process.argv[3], process.argv[4]);
  process.exit(0);
}
assert.equal(process.env.URD_BROWSER_ACCEPTANCE, '1', 'Set URD_BROWSER_ACCEPTANCE=1 in an isolated offline Linux environment.');
assert.ok(Object.values(os.networkInterfaces()).flat().every(address => address.internal),
  'Disconnect non-loopback interfaces in the disposable environment before running this offline check.');
const root = process.argv[2];
const cache = process.env.URD_BROWSER_CACHE_SOURCE;
assert.ok(root && path.isAbsolute(root) && cache && path.isAbsolute(cache), 'Supply absolute package and URD_BROWSER_CACHE_SOURCE paths.');
const relative = resolveChromium(root, path.join(os.tmpdir(), 'urd-browser-resolution'));
const revision = relative.split(path.sep)[0].slice('chromium-'.length);
const executable = path.join(cache, `playwright-linux-x64-${revision}`, relative);
assert.ok((await stat(executable)).isFile(), 'The disposable seed does not contain this package’s pinned Chromium executable.');
const trial = await mkdtemp(path.join(os.tmpdir(), 'urd-browser-acceptance-'));
const home = path.join(trial, 'home');
const profile = path.join(trial, 'profile');
const work = path.join(trial, 'work');
const data = path.join(home, '.local', 'share');
let server;
let serverExited = false;
let spawnError;
let fixture;
let serverLog = '';
const seen = new Map();

async function recordBrowserTree(serverPid) {
  const children = new Map();
  for (const entry of await readdir('/proc')) {
    if (!/^\d+$/.test(entry)) continue;
    try {
      const stat = await readFile(`/proc/${entry}/stat`, 'utf8');
      const fields = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
      const parent = Number(fields[1]);
      if (!children.has(parent)) children.set(parent, []);
      children.get(parent).push({ pid: Number(entry), start: fields[19] });
    } catch (error) { if (error.code !== 'ENOENT' && error.code !== 'ESRCH') throw error; }
  }
  const managedCache = path.join(data, 'Urd', 'browser') + '/';
  async function recordDescendants(parent, insideBrowser) {
    for (const { pid, start } of children.get(parent) || []) {
      let managed = insideBrowser;
      if (!managed) {
        try { managed = (await readlink(`/proc/${pid}/exe`)).startsWith(managedCache); } catch (error) {
          if (!['ENOENT', 'ESRCH', 'EACCES', 'EPERM'].includes(error.code)) throw error;
        }
      }
      if (managed) seen.set(pid, start);
      await recordDescendants(pid, managed);
    }
  }
  await recordDescendants(serverPid, false);
}

try {
  await Promise.all([mkdir(profile, { recursive: true }), mkdir(work, { recursive: true }), mkdir(path.join(data, 'Urd'), { recursive: true })]);
  await cp(cache, path.join(data, 'Urd', 'browser'), { recursive: true });
  const capturedAt = new Date().toISOString();
  await mkdir(path.join(profile, 'bitwarden'));
  await writeFile(path.join(profile, 'bitwarden', 'disabled'), '');
  await writeFile(path.join(profile, 'model-prices.json'), JSON.stringify({ version: 2, capturedAt, rates: [{ model: 'fixture/' + model, source: 'fixture', capturedAt, input: 0, output: 0, cachedInput: 0 }], aliases: [{ scope: '', label: model, model: 'fixture/' + model, isId: true }] }));
  let accepted = false;
  let blockedRequests = 0;
  let fixtureError;
  fixture = http.createServer(async (req, res) => {
    try {
      if (req.url === '/blocked') blockedRequests++;
      if (req.method === 'GET' && req.url === '/page') {
        res.writeHead(200, { 'Content-Type': 'text/html' });
        return res.end('<!doctype html><p id="status">Before action</p><button onclick="document.querySelector(\'#status\').textContent=\'After action\'">Change</button>');
      }
      if (req.method === 'GET' && req.url === '/v1/models') {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        return res.end(JSON.stringify({ object: 'list', data: [{ id: model, object: 'model', owned_by: 'fixture', created: 1700000000 }] }));
      }
      if (req.method === 'POST' && req.url === '/v1/chat/completions') {
        const chunks = [];
        for await (const chunk of req) chunks.push(chunk);
        const input = JSON.parse(Buffer.concat(chunks).toString());
        assert.equal(input.model, model);
        assert.equal(input.stream, true);
        const result = answer(input, `http://127.0.0.1:${fixture.address().port}/page`);
        if (result.text === 'Browser acceptance complete') {
          await recordBrowserTree(server.pid);
          assert.ok(seen.size > 0, 'No Chromium executable from the disposable managed cache was observed.');
          accepted = true;
        }
        return stream(res, result);
      }
      res.writeHead(404).end();
    } catch (error) {
      fixtureError = error;
      res.writeHead(500).end(String(error));
    }
  });
  await new Promise(resolve => fixture.listen(0, '127.0.0.1', resolve));
  server = spawn(path.join(root, 'app', 'Urd.Server'), ['--data-root', profile, '--port', '0', '--no-tray'], {
    cwd: work, env: { HOME: home, PATH: '/usr/bin:/bin', LANG: 'C.UTF-8', XDG_DATA_HOME: data, XDG_CONFIG_HOME: path.join(home, '.config'), XDG_CACHE_HOME: path.join(home, '.cache'), TMPDIR: trial, NO_PROXY: '127.0.0.1', no_proxy: '127.0.0.1' }, stdio: ['ignore', 'pipe', 'pipe']
  });
  server.on('error', error => { spawnError = error; serverExited = true; });
  server.on('exit', () => { serverExited = true; });
  server.stdout.on('data', b => { serverLog += b; });
  server.stderr.on('data', b => { serverLog += b; });
  let origin;
  for (let i = 0; i < 100 && !origin; i++) {
    if (serverExited) throw Error(`server exited: ${spawnError ?? serverLog}`);
    const record = serverLog.match(/^\{"event":"urd-ready","origin":"(http:\/\/127\.0\.0\.1:\d+)"\}$/m);
    if (record) origin = record[1];
    else await pause(100);
  }
  assert.ok(origin, `server did not report readiness: ${serverLog}`);
  const api = async (route, body) => {
    const response = await fetch(origin + route, { method: body === undefined ? 'GET' : 'POST', headers: { 'X-Urd-Client': 'browser', Origin: origin, ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) }, ...(body === undefined ? {} : { body: JSON.stringify(body) }), signal: AbortSignal.timeout(10000) });
    const text = await response.text();
    assert.ok(response.ok, `${route}: ${response.status} ${text}`);
    return text ? JSON.parse(text) : null;
  };
  let ready = false;
  for (let i = 0; i < 100 && !ready; i++) {
    if (serverExited) throw Error(`server exited: ${spawnError ?? serverLog}`);
    try { await api('/api/setup'); ready = true; } catch { await pause(100); }
  }
  assert.ok(ready, `server did not start: ${serverLog}`);
  const connection = await api('/api/providers/custom', { name: 'Local fixture', endpoint: `http://127.0.0.1:${fixture.address().port}/v1/`, authentication: 'none', api: 'openAIChatCompletions' });
  const catalog = await api(`/api/providers/${connection.id}/models/refresh`, {});
  assert.deepEqual(catalog.models.map(item => item.id), [model]);
  await api(`/api/providers/${connection.id}/model-settings`, { connectionId: connection.id, modelId: model, family: 'other', supportsImages: false, contextWindow: 32768, familyExplicit: true });
  for (const bucket of ['small', 'medium', 'large']) await api('/api/preferences/model-bucket', { bucket, models: [{ connectionId: connection.id, modelId: model }] });
  await api('/api/preferences/working-directory', { workingDirectory: work });
  await api('/api/setup/complete', {});
  const { sessionId } = await api('/api/sessions', {});
  const state = await api(`/api/sessions/${sessionId}/snapshot`);
  const llmSelection = { connection, modelId: model, reasoningEffort: 'high', family: 'other', supportsImages: false, contextWindow: 32768 };
  const receipt = await api(`/api/sessions/${sessionId}/message-submissions`, {
    submissionId: randomUUID(), expectedHistoryRevision: state.historyRevision, llmSelection,
    text: 'Exercise the local browser fixture.'
  });
  assert.equal(receipt.acceptance, 'accepted');
  let settled;
  for (let i = 0; i < 600; i++) {
    if (fixtureError) throw fixtureError;
    settled = await api(`/api/sessions/${sessionId}/snapshot`);
    if (settled.lastSettlement?.executionId === receipt.executionId) break;
    await pause(100);
  }
  assert.equal(settled.lastSettlement?.executionId, receipt.executionId, 'The chat did not settle within the deadline.');
  assert.equal(settled.lastSettlement.outcome, 'completed', JSON.stringify(settled.lastSettlement));
  assert.ok(accepted, 'Fixture did not observe both browser actions and web_read refusal.');
  assert.equal(blockedRequests, 0, 'web_read reached the non-public fixture.');
  assert.ok(seen.size > 0, 'No managed Chromium process observed.');
  console.log('Packaged chat: navigation, click, changed text and loopback web_read refusal passed.');
} catch (error) {
  console.error('Acceptance failed:', error, '\nServer output:', serverLog);
  process.exitCode = 1;
} finally {
  if (server && !serverExited) {
    server.kill('SIGTERM');
    await Promise.race([new Promise(resolve => server.once('exit', resolve)), new Promise(resolve => setTimeout(resolve, 15000).unref())]);
    if (!serverExited) {
      server.kill('SIGKILL');
      await new Promise(resolve => server.once('exit', resolve));
      process.exitCode = 1;
      console.error('Server did not stop gracefully.');
    }
  }
  if (fixture) {
    fixture.closeAllConnections();
    await new Promise(resolve => fixture.close(resolve));
  }
  for (const [pid, start] of seen) {
    try {
      const stat = await readFile(`/proc/${pid}/stat`, 'utf8');
      const fields = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
      if (fields[19] === start) { console.error(`Chromium process ${pid} survived shutdown (state ${fields[0]})`); process.exitCode = 1; }
    } catch (error) { if (error.code !== 'ENOENT' && error.code !== 'ESRCH') throw error; }
  }
  await rm(trial, { recursive: true, force: true });
  if (!process.exitCode) console.log('Observed Chromium processes exited; disposable profile removed.');
}
