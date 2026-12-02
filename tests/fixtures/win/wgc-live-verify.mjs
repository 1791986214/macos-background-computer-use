import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { createConnection } from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { inflateSync } from 'node:zlib';

const execute = promisify(execFile);
const frameIntervalMs = 240;
const palette = [
  [0x1e, 0x3a, 0x5f], [0x2d, 0x5a, 0x3d], [0x5f, 0x1e, 0x3a], [0x4a, 0x3f, 0x1e],
  [0x1e, 0x4f, 0x5f], [0x3f, 0x1e, 0x5f], [0x68, 0x80, 0x4c], [0x26, 0x4d, 0x83],
];
const signature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);

export function identifyPalette(png, width, height) {
  assert.ok(Number.isInteger(width) && Number.isInteger(height) && width > 0 && height > 0
    && width <= 4096 && height <= 4096, 'invalid fixture dimensions');
  assert.ok(png.subarray(0, 8).equals(signature) && png.toString('ascii', 12, 16) === 'IHDR'
    && png.readUInt32BE(8) === 13 && png.readUInt32BE(16) === width && png.readUInt32BE(20) === height
    && png[24] === 8 && png[25] === 6 && png[28] === 0, 'unsupported or mismatched fixture PNG header');

  // The native WBCU encoder uses one zlib IDAT and unfiltered RGBA rows.
  const chunkLength = png.readUInt32BE(33);
  assert.ok(png.toString('ascii', 37, 41) === 'IDAT' && chunkLength > 0
    && 45 + chunkLength <= png.length, 'missing or incomplete fixture PNG data');
  const stride = width * 4 + 1;
  const pixels = inflateSync(png.subarray(41, 41 + chunkLength), { maxOutputLength: height * stride });
  assert.equal(pixels.length, height * stride, 'incomplete fixture pixel matrix');

  const counts = Array(palette.length).fill(0);
  let total = 0;
  for (let y = Math.floor(height / 4); y < 3 * height / 4; y += 5) {
    assert.equal(pixels[y * stride], 0, 'unexpected PNG row filter');
    for (let x = Math.floor(width / 4); x < 3 * width / 4; x += 5) {
      total++;
      const offset = y * stride + 1 + 4 * x;
      if (pixels[offset + 3] !== 255) continue;
      const color = palette.findIndex((rgb) => rgb.every((val, c) => Math.abs(val - pixels[offset + c]) <= 7));
      if (color >= 0) counts[color]++;
    }
  }
  const count = Math.max(...counts);
  assert.ok(count >= 20 && count / total > 0.9, 'PNG does not predominantly show a target palette color');
  return counts.indexOf(count);
}

function childProcess(exe, argv, env) {
  const child = spawn(exe, argv, { env, windowsHide: true, stdio: 'ignore' });
  const exited = new Promise((resolve) => {
    child.once('close', (code, signal) => resolve({ code, signal }));
    child.once('error', (error) => resolve({ error }));
  });
  return { child, exited };
}

async function waitForExit(proc, ms) {
  if (!proc) return true;
  let timer;
  try {
    return await Promise.race([
      proc.exited.then(() => true),
      new Promise((resolve) => { timer = setTimeout(() => resolve(false), ms); }),
    ]);
  } finally {
    clearTimeout(timer);
  }
}

async function stopOwned(proc) {
  if (!proc || await waitForExit(proc, 0)) return;
  proc.child.kill();
  assert.ok(await waitForExit(proc, 3000), 'owned fixture or Worker did not exit');
}

async function until(description, check, timeoutMs = 10000, signal) {
  const deadline = performance.now() + timeoutMs;
  do {
    signal?.throwIfAborted();
    const value = await check();
    if (value) return value;
    await delay(80, undefined, { signal });
  } while (performance.now() < deadline);
  throw new Error(description);
}

function requestShutdown(pipe, expectedPid) {
  return new Promise((resolve, reject) => {
    // Only the freshly created private Worker pipe is passed here.
    const stream = createConnection('\\\\.\\pipe\\' + pipe);
    let reply = '';
    const timeout = setTimeout(() => stream.destroy(new Error('private Worker shutdown timed out')), 1500);
    stream.on('connect', () => stream.write('{"op":"shutdown"}\n'));
    stream.on('data', (chunk) => {
      reply += chunk.toString('utf8');
      if (reply.length > 4096) return stream.destroy(new Error('oversized shutdown reply'));
      const newline = reply.indexOf('\n');
      if (newline < 0) return;
      try {
        assert.equal(JSON.parse(reply.slice(0, newline)).ok, true, `Worker ${expectedPid} refused shutdown`);
        resolve();
        stream.destroy();
      } catch (error) {
        stream.destroy(error);
      }
    });
    stream.once('error', reject);
    stream.once('close', () => {
      clearTimeout(timeout);
      reject(new Error('private Worker closed without confirming shutdown'));
    });
  });
}

async function fixtureStatus(file, proc, role) {
  if (!proc?.child.pid || proc.child.exitCode !== null || proc.child.signalCode !== null) return null;
  let status;
  try {
    status = JSON.parse(await readFile(file, 'utf8'));
  } catch (error) {
    if (['ENOENT', 'EPERM', 'EBUSY'].includes(error.code)) return null;
    throw error;
  }
  assert.equal(status.pid, proc.child.pid, 'fixture status did not identify the process we launched');
  assert.equal(status.role, role);
  assert.match(status.hwnd, /^0x[1-9A-F][0-9A-F]*$/, 'fixture HWND is missing or invalid');
  assert.ok(Number.isSafeInteger(status.sequence) && status.sequence >= 1);
  assert.equal(status.title, role === 'target' ? `wbcu synthetic WGC #${status.sequence}` : 'wbcu synthetic WGC cover');
  const age = Date.now() - status.observedUnixMs;
  return age >= -100 && age <= 1400 ? status : null;
}

export function verifyFrameClock(clock, frameAgeMs, prior) {
  const raw = BigInt(clock.compositorRaw);
  const qpc = BigInt(clock.qpcRaw);
  const frequency = BigInt(clock.qpcFrequency);
  const units = 10_000_000n;
  assert.ok(raw > 0n && qpc > 0n && frequency > 0n, 'invalid native/compositor timing evidence');
  const projectedDelta = qpc * units / frequency - raw;
  const scaledNativeDelta = (qpc - raw) * units;
  const nativeDelta = (scaledNativeDelta < 0n ? scaledNativeDelta - frequency + 1n : scaledNativeDelta) / frequency;
  assert.equal(projectedDelta, BigInt(clock.timeSpanDelta100ns));
  assert.equal(nativeDelta, BigInt(clock.nativeDelta100ns));
  assert.ok(['qpc_timespan_100ns', 'native_qpc_ticks'].includes(clock.basis));
  const chosen = clock.basis === 'qpc_timespan_100ns' ? projectedDelta : nativeDelta;
  assert.ok(chosen >= 0n && chosen <= 6_500_000n, 'source timestamp is outside the WGC proof age window');
  assert.equal(BigInt(clock.age100ns), chosen);
  assert.equal(BigInt(frameAgeMs), chosen / 10_000n);
  if (clock.arrivalQpcRaw !== undefined || clock.publishedQpcRaw !== undefined) {
    const arrival = BigInt(clock.arrivalQpcRaw);
    const published = BigInt(clock.publishedQpcRaw);
    assert.ok(arrival > 0n && published >= arrival && qpc >= published, 'invalid receipt/readback/publish clock ordering');
    const publishedDue = clock.basis === 'qpc_timespan_100ns' ? published * units / frequency >= raw : published >= raw;
    assert.ok(publishedDue, 'the frame was published before its compositor timestamp');
  }
  if (prior) {
    assert.equal(clock.basis, prior.basis, 'source clock basis changed midstream');
    assert.ok(raw > BigInt(prior.compositorRaw), 'compositor timestamps did not advance');
  }
}

function diagnosticReply(reply) {
  if (!reply || typeof reply !== 'object') return undefined;
  const data = reply.data ?? {};
  return {
    ok: reply.ok,
    method: reply.method,
    errorCode: reply.errorCode,
    failureReason: typeof reply.failureReason === 'string' ? reply.failureReason.slice(0, 360) : undefined,
    warnings: Array.isArray(reply.warnings) ? reply.warnings.filter((warning) => typeof warning === 'string')
      .slice(0, 6).map((warning) => warning.slice(0, 360)) : undefined,
    targetHwnd: data.targetHwnd,
    targetPid: data.targetPid,
    frameId: data.frameId,
    captureGeneration: data.captureGeneration,
    frameTimestamp: data.frameTimestamp,
    frameClock: data.frameClock,
    frameAgeMs: data.frameAgeMs,
    isStale: data.isStale,
    captureMs: data.captureMs,
    width: data.width,
    height: data.height,
    dpi: data.dpi,
  };
}

export function verifyFixtureWindow(state, role, legacyTargetStyle) {
  const window = state.window;
  assert.ok(window, 'fixture is missing native window metadata; update the candidate fixture DLL');
  assert.match(window.style, /^0x[0-9A-F]{8}$/);
  assert.match(window.extendedStyle, /^0x[0-9A-F]{8}$/);
  const style = Number.parseInt(window.style, 16);
  const extended = Number.parseInt(window.extendedStyle, 16);
  assert.equal(style & 0x40000000, 0, 'fixture must not be a WS_CHILD window');
  assert.equal(style & 0x00cf0000, 0x00cf0000, 'fixture must have standard overlapped-window styles');
  assert.equal(window.rootHwnd, state.hwnd, 'fixture is not its own root');
  assert.equal(window.ownerHwnd, '0x0', 'fixture is not unowned');
  assert.equal(window.visible, true, 'fixture is not shown');
  assert.equal(window.minimized, false, 'fixture is minimized');
  assert.equal(window.activatedAtShow, false, 'fixture activated when shown');
  assert.ok(window.bounds?.width > 0 && window.bounds.height > 0, 'fixture bounds are invalid');

  const noActivate = 0x08000000;
  const topmost = 0x00000008;
  const toolWindow = 0x00000080;
  const layered = 0x00080000;
  const noRedirectionBitmap = 0x00200000;
  const distinguishingBits = noActivate | topmost | toolWindow | layered | noRedirectionBitmap;
  const expectedBits = role === 'cover' ? noActivate | topmost | toolWindow : legacyTargetStyle ? noActivate : 0;
  assert.equal(extended & distinguishingBits, expectedBits, 'fixture extended styles do not match the chosen A/B condition');
}

function diagnosticScene(state) {
  return state && {
    targetHwnd: state.hwnd, targetPid: state.pid, sequence: state.sequence,
    coveredByHwnd: state.coveredByHwnd, coveredByPid: state.coveredByPid,
    window: state.window,
  };
}

function startupFramePending(report) {
  return Array.isArray(report.warnings) && report.warnings.some((warning) =>
    typeof warning === 'string' && /持久会话未取到帧：TimeoutException: 首帧超时/.test(warning));
}

export async function verify(candidateDir, bench, legacyTargetStyle = false) {
  assert.equal(process.platform, 'win32', 'requires the Windows interactive desktop');
  const engine = path.join(candidateDir, 'wbcu.exe');
  const fast = path.join(candidateDir, 'wbcuf.exe');
  const packagedFixture = path.join(candidateDir, 'testapps', 'wbcu-testapp-win32.exe');
  const fixture = await stat(packagedFixture).then((entry) => entry.isFile(), (error) => {
    if (error.code !== 'ENOENT') throw error;
    return false;
  }) ? packagedFixture : path.join(candidateDir, 'wbcu-testapp-win32.exe');
  for (const executable of [engine, fast, fixture]) {
    const entry = await stat(executable).catch((error) => {
      if (error.code === 'ENOENT') throw new Error(`missing candidate executable ${executable}`);
      throw error;
    });
    assert.ok(entry.isFile(), `candidate path is not a file: ${executable}`);
  }
  const directory = await mkdtemp(path.join(tmpdir(), 'wbcu-wgc-'));
  const pipe = `wbcu-wgc-${randomUUID()}`;
  const env = { ...process.env, WBCU_WORKER_PIPE: pipe };
  const targetFile = path.join(directory, 'target.json');
  const coverFile = path.join(directory, 'cover.json');
  let target;
  let cover;
  let worker;
  let workerAttested = false;
  let sid;
  let failure;
  const targetStyle = legacyTargetStyle ? 'legacy-noactivate' : 'standard';
  const evidence = { stage: 'startup', targetStyle, frames: [], startupRejected: [] };
  const abort = new AbortController();
  const cancel = () => abort.abort(new Error('verification interrupted'));
  process.once('SIGINT', cancel);
  process.once('SIGTERM', cancel);
  const wait = (message, check, timeout) => until(message, check, timeout, abort.signal);
  const pause = (ms) => delay(ms, undefined, { signal: abort.signal });

  async function command(exe, argv, cleanup = false) {
    const signal = cleanup ? undefined : abort.signal;
    try {
      const { stdout } = await execute(exe, argv, { env, signal, windowsHide: true, timeout: 20000, maxBuffer: 1024 * 1024 });
      const result = JSON.parse(stdout);
      if (result.ok === true) return result;
      const error = new Error(`${path.basename(exe)} ${argv[0]} did not succeed`);
      error.nativeReply = diagnosticReply(result);
      throw error;
    } catch (error) {
      if (typeof error.stdout === 'string') {
        try { error.nativeReply ??= diagnosticReply(JSON.parse(error.stdout)); } catch { /* Only JSON fields are emitted. */ }
      }
      if (error.nativeReply) {
        const failure = new Error(`${path.basename(exe)} ${argv[0]} failed (${error.nativeReply.errorCode ?? 'native_error'})`);
        failure.nativeReply = error.nativeReply;
        failure.code = error.code;
        throw failure;
      }
      throw error;
    }
  }

  try {
    const targetArgs = ['--animate', '--status-file', targetFile];
    if (legacyTargetStyle) targetArgs.push('--legacy-target-style');
    target = childProcess(fixture, targetArgs, env);
    const first = await wait('the synthetic animation window did not become visible', async () => {
      const state = await fixtureStatus(targetFile, target, 'target');
      return state && state.coveredByPid === state.pid && state.coveredByHwnd === state.hwnd && state;
    });
    evidence.target = diagnosticScene(first);
    verifyFixtureWindow(first, 'target', legacyTargetStyle);
    evidence.stage = 'worker_start';
    worker = childProcess(engine, ['__worker', '--pipe', pipe], env);
    await wait('the private candidate Worker did not become ready', async () => {
      let status;
      try {
        status = await command(fast, ['status']);
      } catch (error) {
        if (worker.child.exitCode === null && (error.code === 2 || error.nativeReply?.errorCode === 'worker_request_failed')) return null;
        throw error;
      }
      assert.equal(status.data?.pid, worker.child.pid, 'private Worker PID does not match the process we just launched');
      assert.equal(status.transport?.pipe, pipe);
      workerAttested = true;
      evidence.workerPid = worker.child.pid;
      return status;
    });
    evidence.stage = 'attach';
    const attached = await command(engine, ['attach', '--app', String(first.pid), '--hwnd', first.hwnd, '--new', '--no-ghost', '--json']);
    const session = attached.data?.session;
    assert.notEqual(attached.method, 'reuse');
    assert.equal(session?.pid, first.pid);
    assert.equal(session?.hwnd, first.hwnd);
    assert.match(session.id, /^s[0-9]{15}(?:[0-9a-f]{4}|[0-9a-f]{16})$/);
    sid = session.id;

    const rows = evidence.frames;
    const capture = async (phase, coverState) => {
      evidence.stage = 'capture';
      const sample = { phase, index: rows.length, expectedCoverPid: coverState?.pid ?? null };
      evidence.sample = sample;
      const readScene = () => wait(`fixture ownership or ${phase} visibility was lost`, async () => {
        const state = await fixtureStatus(targetFile, target, 'target');
        return state && state.pid === first.pid && state.hwnd === first.hwnd
          && state.coveredByPid === (coverState?.pid ?? first.pid)
          && state.coveredByHwnd === (coverState?.hwnd ?? first.hwnd) && state;
      }, 2500);
      let before;
      let after;
      let report;
      let filename;
      for (let attempt = 0; attempt < 2; attempt++) {
        sample.attempt = attempt + 1;
        sample.before = diagnosticScene(before = await readScene());
        filename = path.join(directory, `frame-${rows.length}-${attempt}.png`);
        report = await command(fast, ['capture', '--id', sid, '--out', filename]);
        sample.reply = diagnosticReply(report);
        sample.after = diagnosticScene(after = await readScene());
        assert.equal(report.transport?.pipe, pipe);
        if (report.method === 'graphics_capture_live' || phase !== 'visible' || rows.length || attempt || !startupFramePending(report)) break;
        // A known cold-start first-frame timeout is allowed one independent
        // retry. The rejected fallback and its PNG are never proof.
        evidence.startupRejected.push({ ...sample });
        await rm(filename, { force: true });
        await pause(320);
      }
      if (report.method !== 'graphics_capture_live') {
        // Compare the identical fixture HWND through the standalone engine.
        // This is diagnostic only and cannot satisfy the Worker proof.
        const direct = path.join(directory, 'direct-comparison.png');
        try {
          const result = await command(engine, ['capture', '--id', sid, '--out', direct, '--no-worker', '--json']);
          sample.directComparison = diagnosticReply(result);
        } catch (error) {
          sample.directComparison = error.nativeReply ?? { ok: false, error: String(error.message).split('\n')[0] };
        } finally {
          await rm(direct, { force: true });
        }
      }
      assert.equal(report.method, 'graphics_capture_live', 'proof requires fresh WGC, including during occlusion');
      const frame = report.data;
      assert.equal(frame.targetHwnd, first.hwnd);
      assert.equal(frame.targetPid, first.pid);
      assert.equal(frame.isStale, false);
      assert.ok(Number.isSafeInteger(frame.frameAgeMs) && frame.frameAgeMs >= 0 && frame.frameAgeMs <= 650);
      assert.ok(Number.isSafeInteger(frame.frameId) && frame.frameId > 0);
      assert.ok(Number.isSafeInteger(frame.captureGeneration) && frame.captureGeneration > 0);
      assert.ok(Number.isFinite(Date.parse(frame.frameTimestamp)) && frame.dpi > 0);
      assert.ok((await stat(filename)).size <= 32 * 1024 * 1024);
      const color = identifyPalette(await readFile(filename), frame.width, frame.height);
      const minimum = Math.max(1, before.sequence - Math.ceil(frame.frameAgeMs / frameIntervalMs) - 1);
      assert.ok(after.sequence - minimum < palette.length, 'application counter interval too wide to distinguish colors');
      const possible = [];
      for (let seq = minimum; seq <= after.sequence; seq++) {
        if ((seq - 1) % palette.length === color) possible.push(seq);
      }
      assert.equal(possible.length, 1, 'pixel palette did not identify one application paint in the observed counter interval');
      const sequence = possible[0];
      const previous = rows.at(-1);
      if (frame.frameClock) verifyFrameClock(frame.frameClock, frame.frameAgeMs, previous?.frameClock);
      if (previous) {
        assert.equal(frame.captureGeneration, previous.generation, 'target WGC stream was rebuilt');
        assert.ok(frame.frameId > previous.frameId && sequence > previous.sequence, 'frames or painted application counters did not advance');
      }
      rows.push({ phase, frameId: frame.frameId, generation: frame.captureGeneration, frameAgeMs: frame.frameAgeMs,
        frameClock: frame.frameClock, sequence, targetCaptionAfter: after.title,
        coverPid: coverState?.pid ?? null, color: palette[color] });
      await rm(filename);
    };

    for (let index = 0; index < 3; index++) {
      await capture('visible');
      await pause(350);
    }
    evidence.stage = 'cover_start';
    cover = childProcess(fixture, ['--animate', '--cover', '--status-file', coverFile], env);
    const coverState = await wait('synthetic occluder not available', () => fixtureStatus(coverFile, cover, 'cover'));
    assert.notEqual(coverState.hwnd, first.hwnd);
    assert.notEqual(coverState.pid, first.pid);
    evidence.cover = diagnosticScene(coverState);
    verifyFixtureWindow(coverState, 'cover', legacyTargetStyle);
    const targetBounds = first.window.bounds;
    const coverBounds = coverState.window.bounds;
    assert.ok(coverBounds.Left <= targetBounds.Left && coverBounds.Top <= targetBounds.Top
      && coverBounds.Left + coverBounds.width >= targetBounds.Left + targetBounds.width
      && coverBounds.Top + coverBounds.height >= targetBounds.Top + targetBounds.height,
    'synthetic cover bounds do not contain the target bounds');
    for (let index = 0; index < 3; index++) {
      await capture('occluded', coverState);
      await pause(350);
    }

    const result = { ok: true, targetStyle, targetWindow: first.window, coverWindow: coverState.window, workerPid: worker.child.pid, targetPid: first.pid,
      targetHwnd: first.hwnd, coverPid: coverState.pid, coverHwnd: coverState.hwnd,
      frames: rows, startupRejected: evidence.startupRejected };
    if (bench) {
      evidence.stage = 'benchmark';
      result.bench = [];
      for (const [op, connection] of [['ping', 'reuse'], ['ping', 'reconnect'], ['capture', 'reuse']]) {
        const args = ['bench', '--n', '100', '--op', op, '--connection', connection];
        if (op === 'capture') args.push('--id', sid);
        result.bench.push((await command(fast, args)).data);
      }
    }
    return result;
  } catch (error) {
    failure = error;
    evidence.nativeReply = error.nativeReply;
    error.evidence = evidence;
    throw error;
  } finally {
    let cleanupError;
    try {
      if (sid) {
        const end = await command(engine, ['session', 'end', '--id', sid, '--json'], true);
        assert.equal(end.endedSession, sid);
        assert.equal(end.ghostStopped, true);
      }
    } catch (error) {
      cleanupError = error;
    }
    try {
      if (workerAttested && !await waitForExit(worker, 0)) await requestShutdown(pipe, worker.child.pid);
    } catch (error) {
      cleanupError ??= error;
    }
    const stopped = await Promise.allSettled([
      stopOwned(cover), stopOwned(target), (async () => {
        if (!await waitForExit(worker, 2000)) await stopOwned(worker);
      })(),
    ]);
    cleanupError ??= stopped.find(({ status }) => status === 'rejected')?.reason;
    process.off('SIGINT', cancel);
    process.off('SIGTERM', cancel);
    await rm(directory, { recursive: true, force: true, maxRetries: 5 });
    if (cleanupError) {
      evidence.cleanupError = cleanupError.message;
      if (!failure) {
        cleanupError.evidence = evidence;
        throw cleanupError;
      }
    }
  }
}

if (process.argv[1] && pathToFileURL(path.resolve(process.argv[1])).href === import.meta.url) {
  let reportPath;
  let result;
  try {
    const args = process.argv.slice(2);
    const reportIndex = args.indexOf('--report');
    if (reportIndex >= 0) {
      assert.ok(args[reportIndex + 1] && !args[reportIndex + 1].startsWith('--'), '--report needs a path');
      reportPath = path.resolve(args.splice(reportIndex, 2)[1]);
    }
    const flags = ['--bench', '--legacy-target-style'];
    const positional = args.filter((arg) => !arg.startsWith('--'));
    assert.ok(positional.length <= 1 && args.every((arg) => !arg.startsWith('--') || flags.includes(arg)),
      'usage: node wgc-live-verify.mjs [candidate-directory] [--bench] [--legacy-target-style] [--report path]');
    const candidateDir = positional[0] || fileURLToPath(new URL('../', import.meta.url));
    result = await verify(path.resolve(candidateDir), args.includes('--bench'), args.includes('--legacy-target-style'));
  } catch (error) {
    result = { ok: false, error: String(error.message).split('\n')[0], evidence: error.evidence };
    process.exitCode = 1;
  }
  const json = JSON.stringify(result, null, 2) + '\n';
  if (reportPath) {
    try { await writeFile(reportPath, json, { encoding: 'utf8', flag: 'wx' }); }
    catch (error) {
      console.error(`Could not create the new report file: ${error.code}`);
      process.exitCode = 1;
    }
  }
  process.stdout.write(json);
}
