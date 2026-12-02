#!/usr/bin/env node
'use strict';
// Exercise the normal installer with a real release archive in a disposable user profile.
// Only the remote metadata and transport are simulated; the entry, archive, hashes and binaries are real.
const fs = require('node:fs/promises');
const path = require('node:path');
const os = require('node:os');
const assert = require('node:assert/strict');
const {execFileSync} = require('node:child_process');

async function main() {
    const [archiveArg, scriptsArg, isolated] = process.argv.slice(2);
    const archive = path.resolve(archiveArg);
    const scripts = path.resolve(scriptsArg || path.join(__dirname,'../../skills/workbuddy-third-hand/scripts'));
    if (!isolated) {
        const scratch = await fs.mkdtemp(path.join(await fs.realpath(os.tmpdir()), 'wbcu-real-package-test-'));
        try {
            const env = {...process.env, USERPROFILE:scratch, HOME:scratch, LOCALAPPDATA:path.join(scratch,'Local')};
            delete env.WBCU_BIN; delete env.WBCU_UPDATE_STATE_DIR;
            process.stdout.write(execFileSync(process.execPath,[__filename,archive,scripts,scratch],{
                env,timeout:120000,windowsHide:true
            }));
        } finally { await fs.rm(scratch,{recursive:true,force:true}); }
        return;
    }

    assert.equal(await fs.realpath(os.homedir()), await fs.realpath(isolated));
    const skill = path.join(isolated,'.workbuddy','skills','workbuddy-third-hand');
    await fs.mkdir(skill,{recursive:true});
    await fs.cp(scripts,path.join(skill,'scripts'),{recursive:true});
    const entry = require(path.join(skill,'scripts','preflight.cjs'));
    const config = entry.defaults();
    assert.ok(config.enginePath.startsWith(isolated+path.sep) && config.skillDir.startsWith(isolated+path.sep));
    const version = entry.versionOfSkill(await fs.readFile(path.join(scripts,'../SKILL.md'),'utf8'));
    const metadata = v => '---\nname: workbuddy-third-hand\nversion: '+v+'\n---\n';
    await fs.writeFile(path.join(skill,'SKILL.md'),metadata('0.0.1'));
    await fs.writeFile(path.join(skill,'user-note.txt'),'keep');
    const digest=await entry.sha256(archive), filename=entry.assetName(config.platform,config.arch,version);
    config.read=async(url,destination)=>{
        if(destination) {await fs.copyFile(archive,destination);return;}
        if(url.endsWith('/SKILL.md'))return metadata(version);
        if(url.startsWith('https://cdn.jsdelivr.net/'))return JSON.stringify({
            schema:1,version,tag:'v'+version,assets:{[filename]:digest}
        });
        throw Error('Unexpected request: '+url);
    };
    const before=await config.inspect();
    const report=await entry.check(config,{force:true});
    assert.equal(report.status,'updated',JSON.stringify(report));
    assert.deepEqual(report.local,{skill:version,engine:version,helper:version});
    assert.equal(await fs.readFile(path.join(skill,'user-note.txt'),'utf8'),'keep');
    console.log(JSON.stringify({ok:true,isolated:true,transport:'simulated',before,after:report.local,
        downloadedVia:report.downloadedVia,sha256:digest}));
}
main().catch(e=>{console.error(e.message);process.exitCode=1;});
