'use strict';

const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { createHash } = require('node:crypto');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');

const scripts = path.resolve(__dirname, '../../skills/workbuddy-third-hand/scripts');
const preflight = path.join(scripts, 'preflight.cjs');
const { check } = require(preflight);

const repo = '1791986214/macos-background-computer-use';
const raw = 'https://raw.githubusercontent.com/' + repo + '/main/';
const source = raw + 'skills/workbuddy-third-hand/SKILL.md';
const mirror = 'https://mirror.example.invalid/';
const target = '1.2.3';
const filename = 'third-hand-v' + target + '-full.zip';
const archiveUrl = 'https://github.com/' + repo + '/releases/download/v' + target + '/' + filename;
const manifest = 'updates/releases/' + target + '.json';
const cdnPin = 'https://cdn.jsdelivr.net/gh/' + repo + '@main/' + manifest;
const releaseApi = 'https://api.github.com/repos/' + repo + '/releases/tags/v' + target;
const verifiedBytes = Buffer.from('release archive fixture\x00\xff', 'latin1');
const sha256 = createHash('sha256').update(verifiedBytes).digest('hex');
const pinnedRelease = JSON.stringify({
    schema: 1, version: target, tag: 'v' + target, assets: { [filename]: sha256 }
});
const skill = '---\nname: workbuddy-third-hand\nversion: ' + target + '\n---\n# Third Hand\n';

function aligned(version) {
    return { skill: version, engine: version, helper: version };
}

async function temp(t) {
    const root = await fs.mkdtemp(path.join(os.tmpdir(), 'third-hand-preflight-test-'));
    t.after(() => fs.rm(root, { recursive: true, force: true }));
    return root;
}

async function fixture(t, initial = aligned(target)) {
    const root = await temp(t);
    const reads = [];
    const installs = [];
    const responses = new Map();
    let local = initial;
    let clock = 1_000_000;
    const config = {
        platform: 'darwin',
        arch: 'arm64',
        skillDir: path.join(root, 'skill'),
        enginePath: path.join(root, 'bin', 'wbcu'),
        cacheDir: path.join(root, 'cache'),
        mirror,
        now: () => clock,
        inspect: async () => ({ ...local }),
        async read(url, destination) {
            reads.push(url);
            if (!responses.has(url)) throw Error('simulated unavailable URL');
            const response = responses.get(url);
            if (destination) {
                assert(Buffer.isBuffer(response));
                await fs.writeFile(destination, response);
            } else {
                assert.equal(typeof response, 'string');
                return response;
            }
        },
        async install({ archive, version }) {
            installs.push({ archive, version, bytes: await fs.readFile(archive) });
            local = aligned(version);
        }
    };
    return {
        config, reads, installs, responses,
        check: options => check(config, options),
        advance: milliseconds => { clock += milliseconds; }
    };
}

test('valid mirror metadata avoids direct reads when the local copies are current', async t => {
    const f = await fixture(t);
    f.responses.set(mirror + source, skill);
    const report = await f.check();
    assert.equal(report.status, 'current');
    assert.equal(report.checkedVia, 'mirror');
    assert.deepEqual(f.reads, [mirror + source]);
    assert.deepEqual(f.installs, []);
});

for (const failure of ['unreachable', 'HTML']) {
    test('falls back to direct source when mirror metadata is ' + failure, async t => {
        const f = await fixture(t);
        if (failure === 'HTML') f.responses.set(mirror + source, '<html>gateway error</html>');
        f.responses.set(source, skill);
        const report = await f.check();
        assert.equal(report.status, 'current');
        assert.equal(report.checkedVia, 'github');
        assert.deepEqual(report.attempts, [
            { role: 'source', route: 'mirror', ok: false },
            { role: 'source', route: 'github', ok: true }
        ]);
        assert.deepEqual(f.reads, [mirror + source, source]);
    });
}

test('both source routes offline preserve a mismatched installation and retry after five minutes', async t => {
    const initial = { skill: '1.2.2', engine: '1.2.1', helper: null };
    const f = await fixture(t, initial);
    const report = await f.check();
    assert.equal(report.status, 'offline');
    assert.equal(report.upstream, null);
    assert.deepEqual(report.local, initial);
    assert.deepEqual(f.reads, [mirror + source, source]);
    f.advance(5 * 60 * 1000 - 1);
    assert.equal((await f.check()).cached, true);
    assert.equal(f.reads.length, 2);
    f.advance(1);
    assert.equal((await f.check()).cached, false);
    assert.equal(f.reads.length, 4);
    assert.deepEqual(f.installs, []);
});

test('successful source cache lasts six hours and force refreshes it', async t => {
    const f = await fixture(t);
    f.responses.set(mirror + source, skill);
    await f.check();
    f.advance(6 * 60 * 60 * 1000 - 1);
    const cached = await f.check();
    assert.equal(cached.cached, true);
    assert.deepEqual(cached.attempts, []);
    assert.equal(f.reads.length, 1);
    f.advance(1);
    assert.equal((await f.check()).cached, false);
    assert.equal((await f.check({ force: true })).cached, false);
    assert.deepEqual(f.reads, Array(3).fill(mirror + source));
});

test('refuses to downgrade when even one local component is newer', async t => {
    const initial = { skill: '1.2.2', engine: '1.2.10', helper: '1.2.3' };
    const f = await fixture(t, initial);
    f.responses.set(mirror + source, skill);
    const report = await f.check();
    assert.equal(report.status, 'local_ahead');
    assert.deepEqual(report.local, initial);
    assert.deepEqual(f.reads, [mirror + source]);
    assert.deepEqual(f.installs, []);
});

test('repairs the same skill version when engine and helper are misaligned using a verified release', async t => {
    const f = await fixture(t, { skill: target, engine: '1.2.2', helper: null });
    f.responses.set(mirror + source, skill);
    f.responses.set(cdnPin, pinnedRelease);
    f.responses.set(mirror + archiveUrl, verifiedBytes);
    const report = await f.check();
    assert.equal(report.status, 'updated');
    assert.equal(report.release, 'v' + target);
    assert.equal(report.downloadedVia, 'mirror');
    assert.deepEqual(report.local, aligned(target));
    assert.deepEqual(f.reads, [mirror + source, cdnPin, mirror + archiveUrl]);
    assert.equal(f.installs.length, 1);
    assert.equal(f.installs[0].version, target);
    assert.equal(path.basename(f.installs[0].archive), filename);
    assert.deepEqual(f.installs[0].bytes, verifiedBytes);
    await assert.rejects(fs.access(f.installs[0].archive), { code: 'ENOENT' });
    const cached = await f.check();
    assert.equal(cached.cached, true);
    assert.deepEqual(cached.local, aligned(target));
    assert.deepEqual(f.reads, [mirror + source, cdnPin, mirror + archiveUrl]);
    assert.equal(f.installs.length, 1);
});

test('upstream skill without a verified release preserves all local components', async t => {
    const initial = aligned('1.2.2');
    const f = await fixture(t, initial);
    f.responses.set(mirror + source, skill);
    f.responses.set(cdnPin, JSON.stringify({
        schema: 1, version: target, tag: 'v' + target, assets: { [filename]: 'bad digest' }
    }));
    f.responses.set(releaseApi, JSON.stringify({
        draft: true,
        tag_name: 'v' + target,
        assets: [{ name: filename, state: 'uploaded', digest: 'sha256:' + sha256 }]
    }));
    const report = await f.check();
    assert.equal(report.status, 'no_verified_release');
    assert.deepEqual(report.local, initial);
    assert.deepEqual(f.reads, [mirror + source, cdnPin, raw + manifest, releaseApi]);
    assert.deepEqual(f.installs, []);
});

for (const validDirect of [true, false]) {
    test('invalid mirror hash with ' + (validDirect ? 'valid direct archive installs' : 'invalid direct archive leaves local intact'), async t => {
        const initial = aligned('1.2.2');
        const f = await fixture(t, initial);
        f.responses.set(mirror + source, skill);
        f.responses.set(cdnPin, pinnedRelease);
        f.responses.set(mirror + archiveUrl, Buffer.from('invalid mirror bytes'));
        f.responses.set(archiveUrl, validDirect ? verifiedBytes : Buffer.from('invalid direct bytes'));
        const report = await f.check();
        assert.deepEqual(f.reads, [mirror + source, cdnPin, mirror + archiveUrl, archiveUrl]);
        assert.deepEqual(report.attempts.slice(-2), [
            { role: 'package', route: 'mirror', ok: false },
            { role: 'package', route: 'github', ok: validDirect }
        ]);
        if (validDirect) {
            assert.equal(report.status, 'updated');
            assert.equal(report.downloadedVia, 'github');
            assert.equal(f.installs.length, 1);
            assert.deepEqual(f.installs[0].bytes, verifiedBytes);
        } else {
            assert.equal(report.status, 'package_unavailable_or_invalid');
            assert.deepEqual(report.local, initial);
            assert.deepEqual(f.installs, []);
        }
    });
}

test('check-only resolves a release without downloading it or caching away the real update', async t => {
    const f = await fixture(t, aligned('1.2.2'));
    f.responses.set(mirror + source, skill);
    f.responses.set(cdnPin, pinnedRelease);
    f.responses.set(mirror + archiveUrl, verifiedBytes);
    const probe = await f.check({ checkOnly: true });
    assert.equal(probe.status, 'update_available');
    assert.equal(probe.release, 'v' + target);
    assert.deepEqual(f.reads, [mirror + source, cdnPin]);
    assert.deepEqual(f.installs, []);
    await assert.rejects(fs.access(path.join(f.config.cacheDir, 'last.json')), { code: 'ENOENT' });
    const update = await f.check();
    assert.equal(update.status, 'updated');
    assert.equal(update.cached, false);
    assert.deepEqual(f.reads, [mirror + source, cdnPin, mirror + source, cdnPin, mirror + archiveUrl]);
    assert.equal(f.installs.length, 1);
});

test('check-only before publication does not suppress an update after publication', async t => {
    const f = await fixture(t, aligned('1.2.2'));
    f.responses.set(mirror + source, skill);
    assert.equal((await f.check({ checkOnly: true })).status, 'no_verified_release');
    assert.deepEqual(f.installs, []);
    f.responses.set(cdnPin, pinnedRelease);
    f.responses.set(mirror + archiveUrl, verifiedBytes);
    const report = await f.check();
    assert.equal(report.status, 'updated');
    assert.equal(report.cached, false);
    assert.equal(f.installs.length, 1);
});

const commandEntries = [
    ['Node preflight', process.execPath, [preflight, '--']],
    ['POSIX shell entry', '/bin/sh', [path.join(scripts, 'enter.sh'), '--']]
];

for (const [entry, executable, prefix] of commandEntries) {
    test(entry + ' preserves engine stdout, arguments and exit codes when offline', {
        skip: process.platform === 'win32' ? 'requires a local POSIX engine fixture' : false
    }, async t => {
        const root = await temp(t);
        const engine = path.join(root, 'wbcu');
        const offlineHook = path.join(root, 'offline.cjs');
        const home = path.join(root, 'home');
        await fs.mkdir(home);
        await fs.writeFile(engine, [
            '#!/bin/sh',
            'if [ "$1" = version ]; then',
            '    printf "%s\\n" 1.2.2',
            '    exit 0',
            'fi',
            'printf "<%s>\\n" "$@"',
            '[ "$1" != fail ] || exit 37',
            'exit 0',
            ''
        ].join('\n'), { mode: 0o700 });
        await fs.writeFile(offlineHook, [
            "const cp = require('node:child_process');",
            "const path = require('node:path');",
            'const original = cp.execFile;',
            'cp.execFile = (file, args, options, callback) => {',
            "    if (path.basename(file) !== 'curl') return original(file, args, options, callback);",
            "    process.nextTick(callback, new Error('simulated offline'), '', '');",
            '};',
            ''
        ].join('\n'));
        const env = {
            ...process.env,
            HOME: home,
            NODE_OPTIONS: '--require=' + JSON.stringify(offlineHook),
            PATH: [path.dirname(process.execPath), process.env.PATH].join(path.delimiter),
            WB_NODE: process.execPath,
            WBCU_BIN: engine,
            WBCU_UPDATE_MIRROR: mirror,
            WBCU_UPDATE_STATE_DIR: path.join(root, 'state')
        };
        for (const [verb, status] of [['query', 0], ['fail', 37]]) {
            const args = [verb, '--name', 'two words', '', '--', '--force'];
            const result = spawnSync(executable, [...prefix, ...args], { encoding: 'utf8', env, timeout: 5000 });
            assert.ifError(result.error);
            assert.equal(result.status, status, result.stderr);
            assert.equal(result.stdout, args.map(arg => '<' + arg + '>\n').join(''));
            assert.match(result.stderr, /\[Third Hand\].*"status":"offline"/);
        }
    });
}
