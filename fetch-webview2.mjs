import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// 下载到仓库的 shell/packages/；shell/build.ps1 发现解压目录缺失时会自动解压最新 zip。
const here = path.dirname(fileURLToPath(import.meta.url));
const out = path.join(here, 'shell', 'packages');
fs.mkdirSync(out, { recursive: true });
const indexUrl = 'https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/index.json';
const index = await (await fetch(indexUrl)).json();
const versions = index.versions.filter(v => /^\d+\.\d+\.\d+(\.\d+)?$/.test(v));
const version = versions[versions.length - 1];
console.log('latest=' + version);
const url = 'https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/' + version + '/microsoft.web.webview2.' + version + '.nupkg';
const buffer = Buffer.from(await (await fetch(url)).arrayBuffer());
const nupkg = path.join(out, 'webview2-' + version + '.zip');
fs.writeFileSync(nupkg, buffer);
console.log('downloaded ' + buffer.length + ' bytes -> ' + nupkg);