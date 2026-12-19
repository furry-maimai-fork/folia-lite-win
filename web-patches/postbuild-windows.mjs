// Post-build Windows branding for a Folia-Lite webdist: rewrite the Android labels in the
// hashed entry bundle and copy the favicon. Usage:
//   node postbuild-windows.mjs <webdist-dir> [favicon.ico]
// The five replacements below are exactly what the current Folia-Lite-Win/webdist was built with;
// they reproduce the live index bundle byte-for-byte from the unmodified Lite 2.3.5 source build.
import fs from 'node:fs';
import path from 'node:path';

const REPLACEMENTS = [
    ['Android 精简版', 'Windows 原生版'],
    ['Android 精簡版', 'Windows 原生版'],
    ['Android Lite', 'Windows Desktop'],
    ['Android versi ringkas', 'Windows Native'],
    ['Bản gọn Android', 'Bản Windows'],
];

const dir = process.argv[2] ? path.resolve(process.argv[2]) : '';
const favicon = process.argv[3] ? path.resolve(process.argv[3]) : '';
const assets = dir ? path.join(dir, 'assets') : '';
if (!dir || !fs.existsSync(path.join(dir, 'index.html')) || !fs.existsSync(assets)) {
    console.error('Usage: node postbuild-windows.mjs <webdist-dir> [favicon.ico]');
    process.exit(1);
}

const entries = fs.readdirSync(assets).filter(name => /^index-.*\.js$/.test(name));
if (entries.length !== 1) {
    console.error(`expected exactly one assets/index-*.js, found ${entries.length}`);
    process.exit(1);
}
const entry = path.join(assets, entries[0]);
let source = fs.readFileSync(entry, 'utf8');
let total = 0;
for (const [from, to] of REPLACEMENTS) {
    const count = source.split(from).length - 1;
    total += count;
    source = source.split(from).join(to);
    console.log(`${count} x ${JSON.stringify(from)} -> ${JSON.stringify(to)}`);
}
if (total === 0) {
    console.error('no Android labels found; the bundle looks already patched (or is a different build).');
    process.exit(1);
}
fs.writeFileSync(entry, source);
console.log(`patched ${entries[0]} (${total} replacements)`);

if (favicon) {
    fs.copyFileSync(favicon, path.join(dir, 'favicon.ico'));
    console.log(`copied favicon.ico from ${favicon}`);
}
const html = fs.readFileSync(path.join(dir, 'index.html'), 'utf8');
const missing = [...source.matchAll(/Android (?:精简版|精簡版|Lite|versi ringkas)|Bản gọn Android/g)].length;
console.log('remaining Android labels:', missing);
console.log('index.html references ./assets entry:', html.includes(`./assets/${entries[0]}`));
