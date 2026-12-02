#!/usr/bin/env node
'use strict';

// Skill entry point. Network failures must never prevent a locally installed engine from running.
const fs = require('node:fs/promises');
const { createReadStream } = require('node:fs');
const { createHash, randomUUID } = require('node:crypto');
const { execFile, spawn } = require('node:child_process');
const { promisify } = require('node:util');
const os = require('node:os');
const path = require('node:path');
const run = promisify(execFile);
const { installUpdate, recoverUpdate } = require('./install-update.cjs');

const repo = '1791986214/macos-background-computer-use';
const raw = 'https://raw.githubusercontent.com/' + repo + '/main/';
const cdn = 'https://cdn.jsdelivr.net/gh/' + repo + '@main/';
const api = 'https://api.github.com/repos/' + repo + '/releases';
const skillFile = 'skills/workbuddy-third-hand/SKILL.md';
const defaultMirror = 'https://gh-proxy.org/';
const numericVersion = /^(0|[1-9]\d{0,5})\.(0|[1-9]\d{0,5})\.(0|[1-9]\d{0,5})$/;
const sixHours = 6 * 60 * 60 * 1000;
const fiveMinutes = 5 * 60 * 1000;

function versionOfSkill(body) {
    const header = /^---\r?\n([\s\S]*?)\r?\n---(?:\r?\n|$)/.exec(body)?.[1];
    const version = /^version:[ \t]*(\S+)[ \t]*\r?$/m.exec(header || '')?.[1];
    if (!/^name:[ \t]*workbuddy-third-hand[ \t]*\r?$/m.test(header || '') || !numericVersion.test(version || '')) {
        throw Error('invalid_skill_metadata');
    }
    return version;
}

function compare(a, b) {
    const left = a.split('.').map(Number), right = b.split('.').map(Number);
    for (let i = 0; i < 3; i++) if (left[i] !== right[i]) return left[i] - right[i];
    return 0;
}

function assetName(platform, arch, v) {
    if (platform === 'darwin' && arch === 'arm64') return 'third-hand-v' + v + '-full.zip';
    if (platform === 'win32' && ['x64','arm64'].includes(arch)) return 'wbcu-windows-win-' + arch + '-' + v + '.zip';
    return null;
}

function releasePin(record, version, filename) {
    const tag = record?.tag;
    // A maintainer may opt a numbered RC into the channel by publishing an explicit digest.
    if (typeof tag !== 'string' || !(tag === 'v' + version ||
        (tag.startsWith('v' + version + '-rc') && /^[1-9]\d*$/.test(tag.slice(version.length + 4))))) {
        throw Error('unmatched_release_tag');
    }
    const hash = record.assets?.[filename];
    if (record.schema !== 1 || record.version !== version || typeof hash !== 'string' || !/^[a-f0-9]{64}$/.test(hash)) {
        throw Error('invalid_release_pin');
    }
    return { tag, filename, sha256: hash };
}

function mirrorUrl(prefix, upstream) {
    const u = new URL(prefix);
    if (u.protocol !== 'https:' || u.username || u.password || u.search || u.hash) throw Error('invalid_mirror');
    return u.href.replace(/\/?$/, '/') + upstream;
}

async function sha256(file) {
    const hash = createHash('sha256');
    for await (const chunk of createReadStream(file)) hash.update(chunk);
    return hash.digest('hex');
}

function curlPath() {
    return process.platform === 'win32' ? path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'curl.exe') : '/usr/bin/curl';
}

async function download(url, destination) {
    const seconds = destination ? 75 : 3;
    const args = ['--disable','--fail','--silent','--show-error','--location','--max-redirs','4',
        '--proto','=https','--proto-redir','=https','--connect-timeout','2','--max-time',String(seconds),
        '--max-filesize',String(destination ? 512 * 1024 * 1024 : 2 * 1024 * 1024),
        '--user-agent','ThirdHand-Preflight/1'];
    if (destination) args.push('--output', destination);
    args.push('--',url);
    const result = await run(curlPath(), args, { windowsHide: true, timeout: (seconds + 1) * 1000, maxBuffer: 2 * 1024 * 1024 });
    return result.stdout;
}

async function executableVersion(exe) {
    try {
        const { stdout } = await run(exe, ['version'], { timeout: 3000, windowsHide: true, maxBuffer: 16384 });
        const v = stdout.trim();
        return numericVersion.test(v) ? v : null;
    } catch { return null; }
}

function defaults() {
    const home = os.homedir(), win = process.platform === 'win32';
    const local = process.env.LOCALAPPDATA || path.join(home, 'AppData', 'Local');
    const skillDir = path.resolve(__dirname, '..');
    const standard = win ? path.join(local, 'Programs', 'wbcu', 'wbcu.exe') : path.join(home, '.local', 'bin', 'wbcu');
    const enginePath = process.env.WBCU_BIN || standard;
    return {
        platform: process.platform, arch: process.arch, skillDir, enginePath,
        cacheDir: path.isAbsolute(process.env.WBCU_UPDATE_STATE_DIR || '') ? process.env.WBCU_UPDATE_STATE_DIR :
            path.join(win ? path.join(local, 'wbcu') : path.join(home, '.wbcu'), 'update-check'),
        mirror: process.env.WBCU_UPDATE_MIRROR || defaultMirror, read: download, install: installUpdate,
        recover: recoverUpdate, now: Date.now,
        inspect: async () => {
            const companion = win ? path.join(path.dirname(enginePath), 'wbcuf.exe') :
                path.join(home,'.local','share','wbcu','ThirdHandOverlay.app','Contents','MacOS','wbcu');
            const [skill,engine,helper] = await Promise.all([
                fs.readFile(path.join(skillDir,'SKILL.md'),'utf8').then(versionOfSkill).catch(() => null),
                executableVersion(enginePath), executableVersion(companion)
            ]);
            return {skill,engine,helper};
        }
    };
}

// Nothing returned by a generic proxy is allowed to choose an arbitrary URL or authorize executable bytes.
async function check(config, options = {}) {
    const {read, mirror, inspect, now, cacheDir} = config;
    const attempts = [];
    async function attempt(role, route, task) {
        const log = {role,route,ok:false};
        attempts.push(log);
        try { const result = await task(); log.ok = true; return result; }
        catch { return null; }
    }

    if (config.recover) await config.recover(config);
    const local = await inspect();
    const cacheKey = state => createHash('sha256').update(JSON.stringify([config.skillDir,config.enginePath,config.platform,config.arch,state,mirror])).digest('hex');
    const key = cacheKey(local);
    const cache = path.join(cacheDir,'last.json');
    let prior;
    try { prior = JSON.parse(await fs.readFile(cache, 'utf8')); } catch {}
    if (!options.force && !options.checkOnly && prior?.key === key && now() >= prior.time && now()-prior.time < prior.ttl &&
        [fiveMinutes,sixHours].includes(prior.ttl) && prior.report?.status) {
        return {...prior.report,local,cached:true,attempts:[]};
    }
    const report = {status:'offline',local,upstream:null,checkedVia:null,cached:false,attempts};
    async function finish(status, ttl = fiveMinutes) {
        report.status = status;
        if (options.checkOnly) return report;
        const file = path.join(cacheDir, randomUUID()+'.tmp');
        try {
            await fs.mkdir(cacheDir,{recursive:true,mode:0o700});
            await fs.writeFile(file,JSON.stringify({key:cacheKey(report.local),time:now(),ttl,report}),{mode:0o600,flag:'wx'});
            await fs.rename(file,cache);
        } catch {} finally { await fs.rm(file,{force:true}).catch(()=>{}); }
        return report;
    }
    for (const route of ['mirror','github']) {
        const version = await attempt('source',route,async () => versionOfSkill(await read(
            route === 'mirror' ? mirrorUrl(mirror,raw+skillFile) : raw+skillFile)));
        if (version) { report.upstream=version; report.checkedVia=route; break; }
    }
    const target = report.upstream;
    if (!target) return finish('offline');
    const versions = Object.values(local);
    if (versions.some(v=>v && compare(v,target)>0)) return finish('local_ahead',sixHours);
    if (versions.every(v=>v===target)) return finish('current',sixHours);
    const filename = assetName(config.platform, config.arch, target);
    if (!filename) return finish('unsupported_platform',sixHours);

    const manifest = 'updates/releases/'+target+'.json';
    let pin = await attempt('release','repository_cdn',async () =>
        releasePin(JSON.parse(await read(cdn+manifest)),target,filename));
    if (!pin) pin = await attempt('release','github_manifest',async () =>
        releasePin(JSON.parse(await read(raw+manifest)),target,filename));
    if (!pin) pin = await attempt('release','github_api',async () => {
        const tag = 'v'+target;
        const release = JSON.parse(await read(api+'/tags/'+tag));
        const asset = release.assets?.find(a=>a.name===filename && a.state==='uploaded');
        if (release.draft || release.prerelease || release.tag_name!==tag || !asset) throw Error('no_matching_release');
        return releasePin({schema:1,version:target,tag,assets:{[filename]:String(asset.digest).replace(/^sha256:/,'')}},target,filename);
    });
    if (!pin) return finish('no_verified_release');
    report.release = pin.tag;
    if (options.checkOnly) { report.status='update_available'; return report; }
    const directory = await fs.mkdtemp(path.join(os.tmpdir(),'wbcu-fetch-'));
    try {
        const archive = path.join(directory,filename);
        const origin = 'https://github.com/'+repo+'/releases/download/'+pin.tag+'/'+filename;
        let verified = false;
        for (const route of ['mirror','github']) {
            verified = await attempt('package',route,async () => {
                await read(route === 'mirror' ? mirrorUrl(mirror,origin) : origin, archive);
                if (await sha256(archive)!==pin.sha256) throw Error('checksum_mismatch');
                return true;
            });
            if (verified) {report.downloadedVia=route; break;}
        }
        if (!verified) return finish('package_unavailable_or_invalid');
        await config.install({...config,archive,version:target});
        report.local = await inspect();
        if (!Object.values(report.local).every(v=>v===target)) throw Error('alignment_failed');
        return finish('updated',sixHours);
    } catch (error) {
        report.detail = error.code || error.message;
        return finish('update_deferred');
    } finally { await fs.rm(directory,{recursive:true,force:true}).catch(()=>{}); }
}

async function main(args) {
    const config = defaults();
    const split = args.indexOf('--');
    const flags = split<0 ? args : args.slice(0,split);
    if (flags.some(x=>!['--force','--check-only'].includes(x))) throw Error('Invalid preflight option');
    let report;
    try { report=await check(config,{force:flags.includes('--force'),checkOnly:flags.includes('--check-only')}); }
    catch (e) {report={status:'local_fallback',detail:e.message};}
    if (split<0) {console.log(JSON.stringify(report));return;}
    console.error('[Third Hand] '+JSON.stringify(report));
    await new Promise(resolve=>{
        const child=spawn(config.enginePath,args.slice(split+1),{stdio:'inherit',windowsHide:true});
        child.once('error',()=>{process.exitCode=1;resolve();});
        child.once('exit',code=>{process.exitCode=code ?? 1;resolve();});
    });
}

module.exports={check,defaults,releasePin,versionOfSkill,assetName,sha256,main};
if(require.main===module) main(process.argv.slice(2)).catch(e=>{console.error(e.message);process.exitCode=1;});
