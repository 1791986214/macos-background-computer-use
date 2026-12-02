'use strict';

const assert = require('node:assert/strict');
const { execFile, spawn } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { setTimeout: delay } = require('node:timers/promises');
const { promisify } = require('node:util');

const run = promisify(execFile);
const installer = require.resolve('../../skills/workbuddy-third-hand/scripts/install-update.cjs');
const version = '9.8.7';

async function write(root, file, body) {
    const destination = path.join(root, file);
    await fs.mkdir(path.dirname(destination), { recursive: true });
    await fs.writeFile(destination, body);
}

function metadata(ver) {
    return `---\nname: workbuddy-third-hand\nversion: ${ver}\n---\n`;
}

async function compileFixture(source, output) {
    const args = ['-arch', 'arm64', source, '-o', output];
    try {
        await run('/usr/bin/cc', args);
    } catch (error) {
        // Some mixed CLT installations select an SDK their linker cannot read.
        if (!error.stderr?.includes('unknown architecture')) throw error;
        const { stdout } = await run('/usr/bin/xcode-select', ['-p']);
        const sdks = path.join(stdout.trim(), 'SDKs');
        const alternatives = (await fs.readdir(sdks)).filter(name => /^MacOSX\d+\.\d+\.sdk$/u.test(name));
        for (const sdk of alternatives.sort().reverse()) {
            try {
                await run('/usr/bin/cc', [...args, '-isysroot', path.join(sdks, sdk)]);
                return;
            } catch (attempt) {
                if (!attempt.stderr?.includes('unknown architecture')) throw attempt;
            }
        }
        throw error;
    }
}

async function makeRelease(temporary, variant) {
    const payload = path.join(temporary, variant);
    const root = path.join(payload, 'third-hand-v' + version);
    const source = path.join(payload, 'engine.c');
    await write(payload, 'engine.c', `
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
int main(int argc, char **argv) {
    if (argc != 2 || strcmp(argv[1], "version")) return 1;
    const char *home = getenv("HOME");
    if (!strncmp(argv[0], home, strlen(home))) {
        if (${variant === 'post-check-failure' ? 1 : 0}) return 42;
        if (${variant === 'interrupt' ? 1 : 0}) {
            const char *marker = getenv("MARKER");
            FILE *file = fopen(marker, "w");
            if (file) { fprintf(file, "%d", getpid()); fclose(file); }
            sleep(15);
        }
    }
    puts("${version}");
    return 0;
}
`);
    await fs.mkdir(path.join(root, 'bin'), { recursive: true });
    const engine = path.join(root, 'bin/wbcu');
    await compileFixture(source, engine);
    const overlay = path.join(root, 'ThirdHandOverlay.app');
    await fs.mkdir(path.join(overlay, 'Contents/MacOS'), { recursive: true });
    await fs.copyFile(engine, path.join(overlay, 'Contents/MacOS/wbcu'));
    await write(overlay, 'Contents/Info.plist', `<?xml version="1.0"?>
<plist version="1.0"><dict><key>CFBundleShortVersionString</key><string>${version}</string></dict></plist>`);
    const skill = path.join(root, 'skill/workbuddy-third-hand');
    await write(skill, 'SKILL.md', metadata(version));
    for (const file of ['references/api.md', 'examples/quickstart.md', 'scripts/install-update.cjs']) {
        await write(skill, file, 'release file');
    }
    if (variant !== 'missing-script') await write(skill, 'scripts/preflight.cjs', 'release file');
    for (const file of ['harnesses/discover.py', 'harnesses/textutil.py', 'harnesses/workflow.py',
        'docs/office-harness.md', 'docs/workflow-memory.md']) {
        await write(root, file, 'release file');
    }
    if (variant === 'new-mcp') await write(root, 'mcp/wbcu-mcp.mjs', 'new mcp');
    const archive = path.join(temporary, variant + '.zip');
    await run('/usr/bin/zip', ['-qr', archive, path.basename(root)], { cwd: payload });
    return archive;
}

function launch(env, options) {
    return spawn(process.execPath, ['-e', `
require(process.argv[1]).installUpdate(JSON.parse(process.argv[2])).then(
    result => console.log(JSON.stringify(result)),
    error => { console.error(error.message); process.exitCode = 1; }
);
`, installer, JSON.stringify(options)], { env, stdio: ['ignore', 'pipe', 'pipe'] });
}

async function finish(child) {
    let output = '';
    let error = '';
    child.stdout.on('data', data => { output += data; });
    child.stderr.on('data', data => { error += data; });
    const [code] = await once(child, 'close');
    return { code, output, error };
}

test('Mac full ZIP updates the actual entry, preserves extra files and rolls back failures', {
    skip: process.platform !== 'darwin' || process.arch !== 'arm64'
}, async t => {
    const temporary = await fs.mkdtemp(path.join(await fs.realpath(os.tmpdir()), 'third-hand-update-test-'));
    t.after(() => fs.rm(temporary, { recursive: true, force: true }));
    const home = path.join(temporary, 'home');
    const enginePath = path.join(home, '.local/bin/wbcu');
    const skillDir = path.join(home, '.workbuddy/skills/workbuddy-third-hand');
    const share = path.join(home, '.local/share/wbcu');
    const env = { ...process.env, HOME: home, MARKER: path.join(temporary, 'installed-started') };
    const options = { version, platform: process.platform, arch: process.arch, enginePath, skillDir };
    const update = archive => finish(launch(env, { ...options, archive }));

    await write(home, '.local/bin/wbcu', 'old engine');
    await write(home, '.local/bin/unrelated', 'user executable');
    await write(share, 'ThirdHandOverlay.app/Contents/old', 'old overlay');
    await write(share, 'wbcu-mcp.mjs', 'old mcp');
    await write(skillDir, 'SKILL.md', metadata('9.8.6'));
    await write(skillDir, 'user-note.txt', 'user content');

    const assertOriginals = async () => {
        assert.equal(await fs.readFile(enginePath, 'utf8'), 'old engine');
        assert.equal(await fs.readFile(path.join(skillDir, 'SKILL.md'), 'utf8'), metadata('9.8.6'));
        assert.equal(await fs.readFile(path.join(share, 'ThirdHandOverlay.app/Contents/old'), 'utf8'), 'old overlay');
    };

    const missing = await makeRelease(temporary, 'missing-script');
    assert.match((await update(missing)).error, /missing the skill entry point: preflight/);
    await assertOriginals();

    const failed = await makeRelease(temporary, 'post-check-failure');
    assert.match((await update(failed)).error, /Command failed/);
    await assertOriginals();
    await assert.rejects(fs.access(path.join(skillDir, 'scripts/preflight.cjs')), { code: 'ENOENT' });

    const interrupt = await makeRelease(temporary, 'interrupt');
    const child = launch(env, { ...options, archive: interrupt });
    const stopped = finish(child);
    let activeEngine;
    try {
        for (let attempt = 0; attempt < 200 && !activeEngine; attempt++) {
            if (child.exitCode !== null) assert.fail((await stopped).error);
            activeEngine = Number(await fs.readFile(env.MARKER, 'utf8').catch(() => ''));
            if (!activeEngine) await delay(25);
        }
        assert.ok(activeEngine, 'installed engine must start before the simulated crash');
        assert.match((await update(missing)).error, /update is already running/);
        child.kill('SIGKILL');
        process.kill(activeEngine, 'SIGKILL');
        activeEngine = undefined;
        await stopped;
    } finally {
        if (activeEngine) process.kill(activeEngine, 'SIGKILL');
        if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL');
    }
    assert.match((await update(missing)).error, /missing the skill entry point/);
    await assertOriginals();

    const good = await makeRelease(temporary, 'preserve-mcp');
    const unsafe = path.join(temporary, 'unsafe.zip');
    const unsafeBytes = await fs.readFile(good);
    const oldName = Buffer.from('third-hand-v9.8.7/');
    const traversing = Buffer.from('../somewhere-else/');
    assert.equal(oldName.length, traversing.length);
    for (let offset = unsafeBytes.indexOf(oldName); offset !== -1;
        offset = unsafeBytes.indexOf(oldName, offset + oldName.length)) {
        traversing.copy(unsafeBytes, offset);
    }
    await fs.writeFile(unsafe, unsafeBytes);
    assert.match((await update(unsafe)).error, /Unsafe ZIP path/);
    await assertOriginals();

    // Reinstall the same complete package to repair a missing standard entry.
    await fs.unlink(enginePath);
    const result = await update(good);
    assert.equal(result.code, 0, result.error);
    assert.deepEqual(JSON.parse(result.output), { version, enginePath, skillDir });
    assert.equal((await run(enginePath, ['version'])).stdout.trim(), version);
    assert.equal(await fs.readFile(path.join(skillDir, 'user-note.txt'), 'utf8'), 'user content');
    assert.equal(await fs.readFile(path.join(home, '.local/bin/unrelated'), 'utf8'), 'user executable');
    assert.equal(await fs.readFile(path.join(share, 'wbcu-mcp.mjs'), 'utf8'), 'old mcp');

    const withMcp = await makeRelease(temporary, 'new-mcp');
    const refreshed = await update(withMcp);
    assert.equal(refreshed.code, 0, refreshed.error);
    assert.equal(await fs.readFile(path.join(share, 'wbcu-mcp.mjs'), 'utf8'), 'new mcp');
    const names = await fs.readdir(path.dirname(enginePath));
    assert.ok(names.every(name => !name.startsWith('.wbcu-')));
});
