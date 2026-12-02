#!/usr/bin/env node
// Run on the checked-out version after creating the corresponding release.
// Outputs the index on stdout; review and commit it to main under updates/releases/<version>.json.
'use strict';
const {execFileSync} = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');
const {releasePin, versionOfSkill, assetName} = require('../skills/workbuddy-third-hand/scripts/preflight.cjs');
const repo = '1791986214/macos-background-computer-use';
try {
    const tag = process.argv[2];
    if (!tag || process.argv.length !== 3) throw Error('Usage: node scripts/make-update-index.cjs vX.Y.Z[-rcN]');
    const version = versionOfSkill(fs.readFileSync(path.join(__dirname,'../skills/workbuddy-third-hand/SKILL.md'),'utf8'));
    if (!/^v\d+\.\d+\.\d+(?:-rc[1-9]\d*)?$/.test(tag)) throw Error('Invalid release tag');
    const release = JSON.parse(execFileSync('gh',['api','repos/'+repo+'/releases/tags/'+tag],{encoding:'utf8'}));
    if (release.draft || release.tag_name!==tag) throw Error('Expected a published release');
    const manifest = {schema:1,version,tag,assets:{}};
    for (const [platform,arch] of [['darwin','arm64'],['win32','x64'],['win32','arm64']]) {
        const name = assetName(platform,arch,version);
        const asset = release.assets.find(a=>a.name===name && a.state==='uploaded');
        if (!asset) continue;
        manifest.assets[name]=String(asset.digest || '').replace(/^sha256:/,'');
        releasePin(manifest,version,name);
    }
    if (!Object.keys(manifest.assets).length) throw Error('No compatible version-matched complete package');
    console.log(JSON.stringify(manifest,null,2));
} catch(e) {console.error(e.message);process.exitCode=1;}
