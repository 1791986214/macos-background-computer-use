import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import test from 'node:test';

const adapter = fileURLToPath(new URL('../../mcp/wbcu-mcp.mjs', import.meta.url));

const fakeCli = String.raw`#!/usr/bin/env node
const fs = require('node:fs');
const path = require('node:path');
const argv = process.argv.slice(2);
const [cmd, action] = argv;
const args = Object.fromEntries(argv.filter(x => x.includes('=')).map(x => x.split(/=(.*)/).slice(0, 2)));
const sessions = process.env.WBCU_SESSION_DIR;
const ghost = process.env.WBCU_GHOST_DIR;
const id = args['--id'];
const app = args['--app'];
const log = (event) => fs.appendFileSync(process.env.CLI_LOG, JSON.stringify({
  event, argv, sessions, ghost, pid: process.pid
}) + '\n');
const emit = (data) => console.log(JSON.stringify(data));
log('invoke');
if (cmd === 'session' && action === 'start') {
  const session = { id: 's' + process.pid, app };
  fs.mkdirSync(sessions, { recursive: true });
  fs.writeFileSync(path.join(sessions, session.id + '.json'), JSON.stringify(session));
  log('persisted');
  if (app === 'Slow') setInterval(() => {}, 1000);
  else if (app === 'Malformed') console.log('not JSON');
  else emit({ ok: true, reused: false, session });
} else if (cmd === 'session' && action === 'list') {
  emit({ ok: true, sessions: fs.existsSync(sessions)
    ? fs.readdirSync(sessions).filter(x => x.endsWith('.json')) : [] });
} else if (cmd === 'session') {
  const file = path.join(sessions, id + '.json');
  if (!fs.existsSync(file)) emit({ ok: false, error: 'session_not_found' });
  else if (action === 'end') {
    fs.unlinkSync(file);
    emit({ ok: true, ended: id });
  } else if (args['--expect'] === 'false') {
    emit({ ok: false, result: 'failure' });
  } else if (args['--expect'] === 'unclear') {
    emit({ ok: true, result: 'inconclusive' });
  } else {
    emit({ ok: true, session: id });
  }
} else if (cmd === 'stream') {
  if (app === 'Denied') {
    emit({ ok: false, error: 'capture_failed' });
  } else {
    if (app === 'Stubborn') process.on('SIGTERM', () => {});
    log('stream-ready');
    setInterval(() => {}, 1000);
  }
} else if (cmd === 'ghost' && action === 'start') {
  fs.mkdirSync(ghost, { recursive: true });
  emit({ ok: true, alive: true });
} else if (cmd === 'ghost' && action === 'stop') {
  emit({ ok: true, stopped: true });
} else if (cmd === 'app-state' || cmd === 'apps') {
  emit({ ok: false, error: 'denied' });
} else {
  emit({ ok: true });
}
`;

async function until(check) {
  const deadline = Date.now() + 6000;
  while (Date.now() < deadline) {
    const result = check();
    if (result) return result;
    await delay(10);
  }
  throw new Error('timed out waiting for adapter');
}

async function launch(t) {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'wbcu-mcp-test-'));
  const native = path.join(dir, 'wbcu');
  const external = path.join(dir, 'external');
  const externalGhost = path.join(dir, 'ghost');
  const log = path.join(dir, 'calls.jsonl');
  mkdirSync(external);
  mkdirSync(externalGhost);
  writeFileSync(path.join(external, 'legacy.json'), '{}');
  writeFileSync(path.join(external, 'explicit-end.json'), '{}');
  writeFileSync(path.join(externalGhost, 'sentinel'), '');
  writeFileSync(native, fakeCli, { mode: 0o700 });
  writeFileSync(log, '');
  const proc = spawn(process.execPath, [adapter], {
    stdio: ['pipe', 'pipe', 'pipe'],
    env: { ...process.env, WBCU_BIN: native, WBCU_SESSION_DIR: external, WBCU_GHOST_DIR: externalGhost, CLI_LOG: log },
  });
  const exit = once(proc, 'close');
  const responses = new Map();
  createInterface({ input: proc.stdout }).on('line', (line) => {
    const reply = JSON.parse(line);
    responses.set(reply.id, reply);
  });
  let stderr = '';
  proc.stderr.on('data', (chunk) => { stderr += chunk; });
  t.after(async () => {
    if (proc.exitCode === null && proc.signalCode === null) {
      proc.kill('SIGTERM');
      await exit;
    }
    rmSync(dir, { recursive: true, force: true });
  });
  let id = 0;
  const send = (msg) => proc.stdin.write(JSON.stringify({ jsonrpc: '2.0', ...msg }) + '\n');
  const request = (method, params) => {
    const requestId = ++id;
    send({ id: requestId, method, params });
    return requestId;
  };
  const receive = (requestId) => until(() => responses.get(requestId));
  const invoke = (name, args) => request('tools/call', { name, arguments: args });
  const call = async (name, args) => (await receive(invoke(name, args))).result;
  const session = (action, args) => call('cu_session', { action, ...args });
  const records = () => readFileSync(log, 'utf8').trim().split('\n').filter(Boolean).map(x => JSON.parse(x));
  const cancel = (requestId) => send({ method: 'notifications/cancelled', params: { requestId } });
  return { proc, exit, external, externalGhost, responses, request, receive, invoke, call,
    session, records, cancel, diagnostics: () => stderr };
}

function payload(result) {
  assert.equal(result.isError, undefined, result.content[0].text);
  return JSON.parse(result.content[0].text);
}

function alive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    if (error.code === 'ESRCH') return false;
    throw error;
  }
}

test('stdio MCP keeps IDs scoped and forwards session selectors and verification', async (t) => {
  const client = await launch(t);
  const { receive, request, session, call, records, external, externalGhost } = client;
  assert.equal((await receive(request('initialize'))).result.serverInfo.version, '0.6.8');
  const tools = (await receive(request('tools/list'))).result.tools;
  const fields = tools.find((tool) => tool.name === 'cu_session').inputSchema.properties;
  for (const field of ['window_id', 'identifier', 'expect_el', 'idempotent', 'expect_timeout']) {
    assert.ok(fields[field], field);
  }
  const [first, second] = await Promise.all([
    session('start', { app: 'Example', window_id: 123, no_ghost: true }),
    session('start', { app: 'Example' }),
  ]);
  const firstId = payload(first).session.id;
  const secondId = payload(second).session.id;
  assert.notEqual(firstId, secondId);
  const startCalls = records().filter((record) => record.event === 'invoke' && record.argv[1] === 'start');
  assert.ok(startCalls.every((record) => record.argv.includes('--new') && record.sessions !== external));
  assert.ok(startCalls[0].argv.includes('--window=123'));
  assert.ok(startCalls[0].argv.includes('--no-ghost'));

  const click = await session('click', {
    session_id: firstId, identifier: 'One', exact: true, expect: '--all', expect_el: 'role:AXStaticText',
    match: 'equals', idempotent: true, expect_timeout: 1200, no_verify: true,
  });
  assert.equal(payload(click).session, firstId);
  const clickArgs = records().find((record) => record.argv[1] === 'click').argv;
  for (const flag of ['--identifier=One', '--expect=--all', '--expect-el=role:AXStaticText',
    '--match=equals', '--idempotent', '--expect-timeout=1200', '--exact']) assert.ok(clickArgs.includes(flag));
  assert.ok(!clickArgs.includes('--all'));
  assert.ok(!clickArgs.includes('--no-verify'));

  assert.equal((await session('verify', { session_id: firstId, expect: 'false' })).isError, true);
  assert.equal((await session('click', { session_id: firstId, identifier: 'One', expect: 'unclear' })).isError, true);
  assert.equal((await call('cu_list_apps')).isError, true);
  assert.equal((await call('cu_get_app_state', { app: 'Example' })).isError, true);
  assert.equal((await call('cu_click', { app: 'Example', x: 1, y: 2, mode: 'global' })).isError, true);
  assert.equal((await session('end')).isError, true);
  assert.equal((await session('click', { identifier: 'One' })).isError, true);

  assert.equal(payload(await session('state', { session_id: 'legacy' })).session, 'legacy');
  assert.equal(payload(await session('end', { session_id: 'explicit-end' })).ended, 'explicit-end');
  assert.ok(existsSync(path.join(external, 'legacy.json')));
  assert.equal(payload(await session('end', { session_id: firstId })).ended, firstId);
  assert.equal(payload(await session('state', { session_id: secondId })).session, secondId);
  assert.equal(payload(await session('list')).sessions.length, 1);

  assert.equal(payload(await call('cu_ghost', { action: 'start' })).alive, true);
  assert.deepEqual((await receive(request('shutdown'))).result, {});
  const ghostStop = records().find((record) => record.argv[0] === 'ghost' && record.argv[1] === 'stop');
  assert.ok(ghostStop);
  assert.notEqual(ghostStop.ghost, externalGhost);
  assert.ok(!existsSync(startCalls[0].sessions));
  assert.ok(existsSync(path.join(external, 'legacy.json')));
  assert.ok(existsSync(path.join(externalGhost, 'sentinel')));
});

test('cancellation interrupts an active command, removes an unannounced start and skips queued work', async (t) => {
  const { invoke, request, receive, records, session, cancel, responses } = await launch(t);
  const start = invoke('cu_session', { action: 'start', app: 'Slow' });
  const inFlight = await until(() => records().find((entry) => entry.event === 'persisted'));
  const queued = invoke('cu_type_text', { app: 'Example', text: 'should never be sent' });
  assert.deepEqual((await receive(request('ping'))).result, {});
  cancel(queued);
  cancel(start);
  assert.deepEqual(payload(await session('list')).sessions, []);
  assert.equal(alive(inFlight.pid), false);
  assert.equal(records().filter((record) => record.argv[0] === 'type').length, 0);
  assert.equal(responses.has(start), false);
  assert.equal(responses.has(queued), false);

  assert.equal((await session('start', { app: 'Malformed' })).isError, true);
  assert.deepEqual(payload(await session('list')).sessions, []);
});

test('cancelled capture is reaped and EOF clears only connection-owned resources', async (t) => {
  const { invoke, call, session, records, cancel, proc, exit, external, externalGhost, diagnostics } = await launch(t);
  assert.equal((await call('cu_start_capture', { app: 'Denied' })).isError, true);
  const capture = invoke('cu_start_capture', { app: 'Cancelled' });
  const cancelled = await until(() => records().find((entry) =>
    entry.event === 'stream-ready' && entry.argv.includes('--app=Cancelled')));
  cancel(capture);
  assert.equal(payload(await session('start', { app: 'Example' })).ok, true);
  assert.equal(alive(cancelled.pid), false);

  const captureResult = await call('cu_start_capture', { app: 'Stubborn' });
  assert.equal(captureResult.isError, undefined);
  assert.match(captureResult.content[0].text, /尚未确认/);
  assert.equal((await call('cu_start_capture', { app: 'Stubborn' })).isError, true);
  const activeStream = records().find((entry) => entry.event === 'stream-ready' && entry.argv.includes('--app=Stubborn'));
  await call('cu_ghost', { action: 'start' });
  invoke('cu_session', { action: 'start', app: 'Slow' });
  const activeStart = await until(() => records().find((entry) =>
    entry.event === 'persisted' && entry.argv.includes('--app=Slow')));
  proc.stdin.end();
  assert.deepEqual(await exit, [0, null], diagnostics());
  assert.equal(alive(activeStream.pid), false);
  assert.equal(alive(activeStart.pid), false);
  assert.ok(!existsSync(activeStart.sessions));
  assert.ok(existsSync(path.join(external, 'legacy.json')));
  assert.ok(existsSync(path.join(externalGhost, 'sentinel')));
});

test('output pipe failure ends the connection and clears private sessions', async (t) => {
  const { proc, request, session, records, exit, external } = await launch(t);
  assert.equal(payload(await session('start', { app: 'Example' })).ok, true);
  const start = records().find((entry) => entry.event === 'persisted');
  proc.stdout.destroy();
  request('ping');
  assert.deepEqual(await exit, [1, null]);
  assert.ok(!existsSync(start.sessions));
  assert.ok(existsSync(path.join(external, 'legacy.json')));
});
