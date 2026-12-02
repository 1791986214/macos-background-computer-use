'use strict';

const { randomUUID } = require('node:crypto');
const { execFile } = require('node:child_process');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const { promisify } = require('node:util');
const { inflateRawSync } = require('node:zlib');

const run = promisify(execFile);
const skillName = 'workbuddy-third-hand';
const overlayName = 'ThirdHandOverlay.app';
const limit = 512 * 1024 * 1024;

function assert(condition, message) {
    if (!condition) throw new Error(message);
}

async function statIfPresent(file) {
    try {
        return await fs.lstat(file);
    } catch (error) {
        if (error.code !== 'ENOENT') throw error;
    }
}

async function checkPath(file) {
    const parent = path.dirname(file);
    if (parent !== file) await checkPath(parent);
    const stat = await statIfPresent(file);
    assert(!stat?.isSymbolicLink(), `Installation path contains a link: ${file}`);
    return stat;
}

function zipEntries(zip) {
    // Both pack scripts produce a single-disk Info-ZIP archive with no comment.
    const end = zip.length - 22;
    assert(end >= 0 && zip.readUInt32LE(end) === 0x06054b50 &&
        zip.readUInt32LE(end + 4) === 0 && zip.readUInt16LE(end + 20) === 0,
    'Unsupported release ZIP footer');
    const count = zip.readUInt16LE(end + 10);
    const start = zip.readUInt32LE(end + 16);
    assert(count && count === zip.readUInt16LE(end + 8) &&
        start + zip.readUInt32LE(end + 12) === end, 'Invalid ZIP directory');

    const entries = [];
    const seen = new Set();
    let total = 0;
    let position = start;
    for (let index = 0; index < count; index++) {
        assert(position + 46 <= end && zip.readUInt32LE(position) === 0x02014b50, 'Invalid ZIP entry');
        const method = zip.readUInt16LE(position + 10);
        const compressed = zip.readUInt32LE(position + 20);
        const size = zip.readUInt32LE(position + 24);
        const length = zip.readUInt16LE(position + 28);
        const flags = zip.readUInt16LE(position + 8);
        const mode = zip.readUInt32LE(position + 38) >>> 16;
        const header = zip.readUInt32LE(position + 42);
        const name = zip.subarray(position + 46, position + 46 + length);
        position += 46 + length + zip.readUInt16LE(position + 30) + zip.readUInt16LE(position + 32);
        assert(position <= end && !(flags & ~0x80e) && [0, 8].includes(method), 'Unsupported ZIP entry');
        const decoded = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(name);
        const directory = decoded.endsWith('/');
        const parts = (directory ? decoded.slice(0, -1) : decoded).split('/');
        assert(parts.every(part => part && part !== '.' && part !== '..' &&
            !/[\\:*?"<>|\x00-\x1f]/u.test(part) && !/[. ]$/u.test(part) &&
            !/^(?:con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|$)/iu.test(part)),
        `Unsafe ZIP path: ${JSON.stringify(decoded)}`);
        const key = parts.join('/').normalize('NFC').toLowerCase();
        const type = mode & 0o170000;
        assert(!seen.has(key) && (!type || type === (directory ? 0o040000 : 0o100000)),
            `Invalid ZIP entry type or duplicate path: ${decoded}`);
        seen.add(key);
        assert(header + 30 <= start && zip.readUInt32LE(header) === 0x04034b50 &&
            zip.readUInt16LE(header + 6) === flags && zip.readUInt16LE(header + 8) === method &&
            zip.readUInt16LE(header + 26) === length &&
            zip.subarray(header + 30, header + 30 + length).equals(name), 'Invalid ZIP local header');
        const data = header + 30 + length + zip.readUInt16LE(header + 28);
        total += size;
        assert(data + compressed <= start && total <= limit &&
            (!directory || (!size && !compressed)), 'Invalid ZIP entry size');
        if (!directory) entries.push({ parts, mode, method, size, data, compressed });
    }
    assert(position === end, 'Unexpected data in ZIP directory');
    return entries;
}

async function unpack(archive, directory) {
    assert((await fs.stat(archive)).size <= limit, 'Release ZIP exceeds size limit');
    const zip = await fs.readFile(archive);
    for (const entry of zipEntries(zip)) {
        const destination = path.join(directory, ...entry.parts);
        const data = zip.subarray(entry.data, entry.data + entry.compressed);
        const content = entry.method === 0 ? data :
            inflateRawSync(data, { maxOutputLength: entry.size || 1 });
        assert(content.length === entry.size, 'ZIP entry size mismatch');
        await fs.mkdir(path.dirname(destination), { recursive: true });
        await fs.writeFile(destination, content, { flag: 'wx', mode: entry.mode & 0o111 ? 0o755 : 0o644 });
    }
}

async function skillVersion(directory, expected) {
    const metadata = path.join(directory, 'SKILL.md');
    assert((await checkPath(metadata))?.isFile(), `Missing skill metadata: ${metadata}`);
    const body = await fs.readFile(metadata, 'utf8');
    const frontMatter = /^---\r?\n([\s\S]*?)\r?\n---(?:\r?\n|$)/u.exec(body)?.[1] || '';
    const names = [...frontMatter.matchAll(/^name:[ \t]*([^\r\n]+)$/gmu)];
    const versions = [...frontMatter.matchAll(/^version:[ \t]*([^\r\n]+)$/gmu)];
    assert(names.length === 1 && names[0][1].trim() === skillName &&
        versions.length === 1 && (!expected || versions[0][1].trim() === expected),
    `Skill version or identity check failed: ${metadata}`);
    if (expected) {
        for (const file of ['references/api.md', 'examples/quickstart.md']) {
            assert((await checkPath(path.join(directory, file)))?.isFile(), `Missing skill file: ${file}`);
        }
    }
}

async function requireVersion(executable, version, arch) {
    assert((await checkPath(executable))?.isFile(), `Missing executable: ${executable}`);
    const file = await fs.open(executable, 'r');
    try {
        const header = Buffer.alloc(64);
        assert((await file.read(header, 0, header.length, 0)).bytesRead === header.length,
            `Invalid executable: ${executable}`);
        if (process.platform === 'darwin') {
            const cpu = 0x0100000c;
            const magic = header.readUInt32BE(0);
            let matches = magic === 0xcffaedfe && header.readUInt32LE(4) === cpu;
            if (magic === 0xcafebabe || magic === 0xcafebabf) {
                const size = magic === 0xcafebabe ? 20 : 32;
                const count = header.readUInt32BE(4);
                assert(count > 0 && count <= 32, `Invalid universal executable: ${executable}`);
                const slices = Buffer.alloc(count * size);
                assert((await file.read(slices, 0, slices.length, 8)).bytesRead === slices.length,
                    `Invalid universal executable: ${executable}`);
                for (let offset = 0; offset < slices.length; offset += size) {
                    if (slices.readUInt32BE(offset) === cpu) matches = true;
                }
            }
            assert(matches, `Executable architecture mismatch: ${executable}`);
        } else {
            assert(header.readUInt16LE(0) === 0x5a4d, `Invalid executable: ${executable}`);
            const pe = Buffer.alloc(6);
            assert((await file.read(pe, 0, pe.length, header.readUInt32LE(60))).bytesRead === pe.length &&
                pe.readUInt32LE(0) === 0x00004550 &&
                pe.readUInt16LE(4) === (arch === 'x64' ? 0x8664 : 0xaa64),
            `Executable architecture mismatch: ${executable}`);
        }
    } finally {
        await file.close();
    }
    const { stdout } = await run(executable, ['version'], { timeout: 15000, windowsHide: true });
    assert(stdout.trim() === version, `Executable version mismatch: ${executable}`);
}

async function verifyOverlay(overlay, version, arch) {
    const plist = path.join(overlay, 'Contents', 'Info.plist');
    assert((await checkPath(plist))?.isFile(), `Missing overlay metadata: ${plist}`);
    const { stdout } = await run('/usr/bin/plutil',
        ['-extract', 'CFBundleShortVersionString', 'raw', plist], { timeout: 10000 });
    assert(stdout.trim() === version, `Overlay version mismatch: ${plist}`);
    await requireVersion(path.join(overlay, 'Contents', 'MacOS', 'wbcu'), version, arch);
}

async function enumerate(source, target) {
    const plan = [];
    for (const entry of await fs.readdir(source, { withFileTypes: true })) {
        const from = path.join(source, entry.name);
        const to = path.join(target, entry.name);
        if (entry.isDirectory()) plan.push(...await enumerate(from, to));
        else plan.push({ from, to });
    }
    return plan;
}

async function absentParents(directory, created) {
    const stat = await checkPath(directory);
    if (stat) {
        assert(stat.isDirectory(), `Installation parent is not a directory: ${directory}`);
        return;
    }
    await absentParents(path.dirname(directory), created);
    created.add(directory);
}

async function writeJournal(file, state) {
    const temporary = file + '.next';
    const handle = await fs.open(temporary, 'wx', 0o600);
    try {
        await handle.writeFile(JSON.stringify(state));
        await handle.sync();
    } finally {
        await handle.close();
    }
    await fs.rename(temporary, file);
}

async function recover(file, allowed) {
    const pending = file + '.next';
    const temporary = await checkPath(pending);
    if (temporary) {
        assert(temporary.isFile(), `Invalid update journal: ${pending}`);
        await fs.unlink(pending);
    }
    const journal = await checkPath(file);
    if (!journal) return;
    assert(journal.isFile(), `Invalid update journal: ${file}`);
    const state = JSON.parse(await fs.readFile(file, 'utf8'));
    assert(Array.isArray(state.items) && Array.isArray(state.created) &&
        ['staging', 'prepared', 'committed'].includes(state.phase), `Invalid update journal: ${file}`);
    for (const item of state.items) {
        assert(typeof item.to === 'string' && path.resolve(item.to) === item.to && allowed(item.to) &&
            path.dirname(item.scratch) === path.dirname(item.to) &&
            /^\.wbcu-update-[0-9a-f-]{36}$/u.test(path.basename(item.scratch)),
        `Unsafe update journal destination: ${file}`);
        await checkPath(item.to);
        await checkPath(item.scratch);
    }
    for (const directory of state.created) {
        assert(typeof directory === 'string' && path.resolve(directory) === directory &&
            state.items.some(item => item.to.startsWith(directory + path.sep)),
        `Unsafe update journal directory: ${file}`);
        await checkPath(directory);
    }

    if (state.phase === 'prepared') {
        for (const item of [...state.items].reverse()) {
            const next = path.join(item.scratch, 'next');
            const backup = path.join(item.scratch, 'backup');
            const nextExists = await checkPath(next);
            const backupExists = await checkPath(backup);
            if (item.directory && backupExists) {
                if (!nextExists && await checkPath(item.to)) await fs.rename(item.to, next);
                await fs.rename(backup, item.to);
            } else if (!nextExists && backupExists) {
                await fs.rename(backup, item.to);
            } else if (!nextExists && !item.original && await checkPath(item.to)) {
                if (item.directory) await fs.rename(item.to, next);
                else await fs.unlink(item.to);
            }
        }
    }
    for (const item of state.items) await fs.rm(item.scratch, { recursive: true, force: true });
    if (state.phase !== 'committed') {
        for (const directory of [...state.created].reverse()) {
            await fs.rmdir(directory).catch(error => {
                if (!['ENOENT', 'ENOTEMPTY'].includes(error.code)) throw error;
            });
        }
    }
    await fs.unlink(file);
}

async function apply(plan, file, allowed, verify) {
    const created = new Set();
    const items = [];
    const targets = new Set();
    for (const item of plan) {
        const targetKey = item.to.normalize('NFC').toLowerCase();
        assert(allowed(item.to) && !targets.has(targetKey), `Unexpected or duplicate destination: ${item.to}`);
        targets.add(targetKey);
        const from = await checkPath(item.from);
        const original = await checkPath(item.to);
        assert(from && (item.directory ? from.isDirectory() : from.isFile()), `Missing release file: ${item.from}`);
        assert(!original || (item.directory ? original.isDirectory() : original.isFile()),
            `Unexpected destination type: ${item.to}`);
        await absentParents(path.dirname(item.to), created);
        const scratch = path.join(path.dirname(item.to), '.wbcu-update-' + randomUUID());
        items.push({ ...item, scratch, original: Boolean(original) });
    }

    const state = { items, created: [...created], phase: 'staging' };
    try {
        await writeJournal(file, state);
        for (const directory of created) await fs.mkdir(directory);
        for (const item of items) {
            await fs.mkdir(item.scratch, { mode: 0o700 });
            const next = path.join(item.scratch, 'next');
            if (item.directory) await fs.cp(item.from, next, { recursive: true, errorOnExist: true });
            else {
                await fs.copyFile(item.from, next);
                if (item.original) await fs.copyFile(item.to, path.join(item.scratch, 'backup'));
            }
        }

        state.phase = 'prepared';
        await writeJournal(file, state);
        for (const item of items) {
            await checkPath(item.to);
            if (item.directory && item.original) await fs.rename(item.to, path.join(item.scratch, 'backup'));
            await fs.rename(path.join(item.scratch, 'next'), item.to);
        }
        await verify();
        state.phase = 'committed';
        await writeJournal(file, state);
    } catch (failure) {
        try {
            await recover(file, allowed);
        } catch (error) {
            throw new Error(`${failure.message}; rollback needs recovery at ${file}: ${error.message}`,
                { cause: failure });
        }
        throw failure;
    }
    await recover(file, allowed);
}

function running(pid) {
    try {
        process.kill(pid, 0);
        return true;
    } catch (error) {
        if (error.code === 'ESRCH') return false;
        if (error.code === 'EPERM') return true;
        throw error;
    }
}

async function acquireLock(lock) {
    const token = `${process.pid}-${randomUUID()}`;
    const claim = await fs.mkdtemp(path.join(path.dirname(lock), '.wbcu-lock-claim-'));
    try {
        await fs.writeFile(path.join(claim, token), '', { flag: 'wx', mode: 0o600 });
        // A populated directory can be published with one rename. Existing owners
        // remain visible until their unique token is removed and the directory is empty.
        for (let attempt = 0; attempt < 4; attempt++) {
            const existing = await checkPath(lock);
            if (!existing) {
                try {
                    await fs.rename(claim, lock);
                    return async () => {
                        await fs.unlink(path.join(lock, token));
                        await fs.rmdir(lock).catch(error => {
                            if (!['ENOENT', 'ENOTEMPTY'].includes(error.code)) throw error;
                        });
                    };
                } catch (error) {
                    if (!(await statIfPresent(lock))) throw error;
                    continue;
                }
            }
            assert(existing.isDirectory(), `Invalid update lock: ${lock}`);
            const owners = await fs.readdir(lock).catch(error => {
                if (error.code === 'ENOENT') return [];
                throw error;
            });
            assert(owners.length <= 1, `Invalid update lock: ${lock}`);
            if (owners.length) {
                const owner = owners[0];
                const match = /^([1-9]\d*)-[a-f0-9-]{36}$/u.exec(owner);
                assert(match, `Invalid update lock owner: ${lock}`);
                assert(!running(Number(match[1])), 'Another Third Hand update is already running');
                await fs.unlink(path.join(lock, owner)).catch(error => {
                    if (error.code !== 'ENOENT') throw error;
                });
            }
            await fs.rmdir(lock).catch(error => {
                if (!['ENOENT', 'ENOTEMPTY'].includes(error.code)) throw error;
            });
        }
        throw new Error('Could not acquire Third Hand update lock');
    } finally {
        await fs.rm(claim, { recursive: true, force: true });
    }
}

function overlap(left, right) {
    const a = left.normalize('NFC').toLowerCase();
    const b = right.normalize('NFC').toLowerCase();
    return a === b || a.startsWith(b + path.sep) || b.startsWith(a + path.sep);
}

function layout({platform, arch, skillDir, enginePath}) {
    const mac = platform === 'darwin' && arch === 'arm64';
    const windows = platform === 'win32' && ['x64', 'arm64'].includes(arch);
    assert((mac || windows) && platform === process.platform && arch === process.arch,
        `Unsupported update target: ${platform}/${arch}`);
    const home = os.homedir();
    const local = process.env.LOCALAPPDATA;
    assert(!windows || (local && path.isAbsolute(local)), 'LOCALAPPDATA is unavailable');
    const bin = mac ? path.join(home, '.local', 'bin') : path.join(local, 'Programs', 'wbcu');
    const share = path.join(home, '.local', 'share', 'wbcu');
    const engine = path.join(bin, mac ? 'wbcu' : 'wbcu.exe');
    assert(path.isAbsolute(enginePath) && path.isAbsolute(skillDir), 'Absolute installation paths required');
    const normalizedEngine = path.resolve(enginePath);
    assert(mac ? normalizedEngine === engine : normalizedEngine.toLowerCase() === engine.toLowerCase(),
        `Unsupported engine installation path: ${enginePath}`);
    const targetSkill = path.resolve(skillDir);
    const installedSkillName = path.basename(targetSkill);
    assert((windows ? installedSkillName.toLowerCase() : installedSkillName) === skillName &&
        !overlap(targetSkill, bin) &&
        (!mac || !overlap(targetSkill, share)), `Unsupported skill installation path: ${skillDir}`);
    const lock = path.join(bin, '.wbcu-update.lock');
    const journal = path.join(bin, '.wbcu-update-journal.json');
    const allowed = target => {
        const name = path.basename(target);
        if (/^\.wbcu-(?:update|lock)/iu.test(name)) return false;
        if (target.startsWith(targetSkill + path.sep)) return true;
        if (windows) return target.startsWith(bin + path.sep);
        return (path.dirname(target) === bin && /^wbcu(?:-(?:discover|textutil|workflow))?$/u.test(name)) ||
            (path.dirname(target) === share && [overlayName, 'wbcu-mcp.mjs'].includes(name)) ||
            (path.dirname(target) === path.join(share, 'docs') && ['office-harness.md', 'workflow-memory.md'].includes(name));
    };
    return {mac,windows,bin,share,engine,targetSkill,lock,journal,allowed};
}

// Recover interrupted installs before trusting even a cached or seemingly aligned local version.
async function recoverUpdate(options) {
    const directory = path.dirname(options.enginePath);
    const journal = path.join(directory,'.wbcu-update-journal.json');
    if (!(await statIfPresent(journal)) && !(await statIfPresent(journal + '.next'))) return;
    const target = layout(options);
    // Only an actual file transaction can delay a caller. A concurrent network check never holds this lock.
    for (let retry = 0; ; retry++) {
        let release;
        try { release = await acquireLock(target.lock); }
        catch (error) {
            if (error.message !== 'Another Third Hand update is already running' || retry >= 300) throw error;
            await new Promise(resolve => setTimeout(resolve, 100));
            if (!(await statIfPresent(journal)) && !(await statIfPresent(journal + '.next'))) return;
            continue;
        }
        try { await recover(target.journal, target.allowed); } finally { await release(); }
        return;
    }
}

async function installUpdate(options) {
    const {archive,version,arch} = options;
    assert(/^\d+\.\d+\.\d+$/u.test(version), 'Invalid release version');
    const {mac,windows,bin,share,engine,targetSkill,lock,journal,allowed}=layout(options);
    const existingEngine = await checkPath(engine);
    assert(!existingEngine || existingEngine.isFile(), `Unexpected engine destination: ${engine}`);
    if (!(await checkPath(bin))) {
        await skillVersion(targetSkill);
        await fs.mkdir(bin, { recursive: true });
    }
    const releaseLock = await acquireLock(lock);
    let stage;
    try {
        await recover(journal, allowed);
        if (options.inspect) {
            const current = Object.values(await options.inspect());
            const order = (a, b) => a.localeCompare(b, 'en', {numeric: true});
            assert(!current.some(v => v && order(v, version) > 0), 'A newer local version is already installed');
            if (current.every(v => v === version)) return {version, enginePath: engine, skillDir: targetSkill};
        }
        await skillVersion(targetSkill);
        // Canonicalize temporary storage to avoid traversing macOS /var symlinks.
        stage = await fs.mkdtemp(path.join(await fs.realpath(os.tmpdir()), 'third-hand-release-'));
        await unpack(archive, stage);
        const release = mac ? path.join(stage, `third-hand-v${version}`) : stage;
        const sourceSkill = mac ? path.join(release, 'skill', skillName) : path.join(release, 'skill');
        const sourceEngine = path.join(release, mac ? 'bin/wbcu' : 'wbcu.exe');
        await skillVersion(sourceSkill, version);
        for (const script of ['preflight.cjs', 'install-update.cjs']) {
            assert((await checkPath(path.join(sourceSkill, 'scripts', script)))?.isFile(),
                `Release is missing the skill entry point: ${script}`);
        }
        await requireVersion(sourceEngine, version, arch);

        let plan;
        if (mac) {
            const sourceOverlay = path.join(release, overlayName);
            await verifyOverlay(sourceOverlay, version, arch);
            plan = [
                { from: sourceEngine, to: engine },
                { from: sourceOverlay, to: path.join(share, overlayName), directory: true }
            ];
            const mcp = path.join(release, 'mcp', 'wbcu-mcp.mjs');
            if (await checkPath(mcp)) plan.push({ from: mcp, to: path.join(share, 'wbcu-mcp.mjs') });
            for (const name of ['discover', 'textutil', 'workflow']) {
                plan.push({ from: path.join(release, 'harnesses', name + '.py'), to: path.join(bin, 'wbcu-' + name) });
            }
            for (const name of ['office-harness.md', 'workflow-memory.md']) {
                plan.push({ from: path.join(release, 'docs', name), to: path.join(share, 'docs', name) });
            }
        } else {
            await requireVersion(path.join(release, 'wbcuf.exe'), version, arch);
            // Keep the installer's bundled skill copy as well as the WorkBuddy copy.
            plan = await enumerate(release, bin);
        }
        plan.push(...await enumerate(sourceSkill, targetSkill));
        await apply(plan, journal, allowed, async () => {
            await requireVersion(engine, version, arch);
            await skillVersion(targetSkill, version);
            if (mac) await verifyOverlay(path.join(share, overlayName), version, arch);
            else {
                await requireVersion(path.join(bin, 'wbcuf.exe'), version, arch);
                await skillVersion(path.join(bin, 'skill'), version);
            }
        });
        return { version, enginePath: engine, skillDir: targetSkill };
    } finally {
        if (stage) await fs.rm(stage, { recursive: true, force: true }).catch(() => {});
        await releaseLock();
    }
}

module.exports = { installUpdate, recoverUpdate };
