// server/mods.mjs
// 模组：安装目录、启停、zip 导入、市场安装。对应 ModStore.kt + ModMarketClient.kt。
// 页面按 /mods/<dir>/client.mjs 直接 import，所以这里只负责文件落盘和清单。

import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { spawn, spawnSync } from 'node:child_process';
import { DIRS } from './paths.mjs';

const MARKET_ORIGIN = 'https://folium-compound.cielaniska.top';

const expandZip = (zipFile, dest) => {
    fs.mkdirSync(dest, { recursive: true });
    const result = spawnSync('powershell.exe', [
        '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command',
        'Expand-Archive -LiteralPath ' + JSON.stringify(zipFile) + ' -DestinationPath ' + JSON.stringify(dest) + ' -Force',
    ], { windowsHide: true, encoding: 'utf8' });
    return result.status === 0;
};

const findManifest = root => {
    const stack = [root];
    while (stack.length) {
        const current = stack.pop();
        let entries = [];
        try { entries = fs.readdirSync(current, { withFileTypes: true }); } catch { continue; }
        for (const entry of entries) {
            const full = path.join(current, entry.name);
            if (entry.isFile() && entry.name === 'mod.json') return full;
            if (entry.isDirectory()) stack.push(full);
        }
    }
    return null;
};

const copyDir = (from, to) => {
    fs.mkdirSync(to, { recursive: true });
    for (const entry of fs.readdirSync(from, { withFileTypes: true })) {
        const source = path.join(from, entry.name);
        const target = path.join(to, entry.name);
        if (entry.isDirectory()) copyDir(source, target);
        else fs.copyFileSync(source, target);
    }
};

export class Mods {
    constructor({ store, log = console }) {
        this.store = store;
        this.log = log;
        fs.mkdirSync(DIRS.mods, { recursive: true });
    }

    isEnabled(id) {
        const value = this.store.data.modEnabled?.[id];
        return value === undefined ? true : Boolean(value);
    }

    setEnabled(id, enabled) {
        this.store.data.modEnabled = { ...(this.store.data.modEnabled || {}), [id]: Boolean(enabled) };
        this.store.save();
    }

    list() {
        const out = [];
        let dirs = [];
        try { dirs = fs.readdirSync(DIRS.mods, { withFileTypes: true }); } catch { return out; }
        for (const entry of dirs) {
            if (!entry.isDirectory()) continue;
            const manifest = path.join(DIRS.mods, entry.name, 'mod.json');
            if (!fs.existsSync(manifest)) continue;
            try {
                const json = JSON.parse(fs.readFileSync(manifest, 'utf8'));
                const id = json.id || entry.name;
                out.push({
                    dir: entry.name,
                    id,
                    name: json.name || entry.name,
                    version: json.version || '',
                    author: json.author || '',
                    description: json.description || '',
                    client: json.client || '',
                    main: json.main || '',
                    hasMain: Boolean(json.main),
                    enabled: this.isEnabled(id),
                });
            } catch { /* 跳过坏清单 */ }
        }
        return out;
    }

    remove(id) {
        for (const entry of fs.readdirSync(DIRS.mods, { withFileTypes: true })) {
            if (!entry.isDirectory()) continue;
            const manifest = path.join(DIRS.mods, entry.name, 'mod.json');
            if (!fs.existsSync(manifest)) continue;
            try {
                const json = JSON.parse(fs.readFileSync(manifest, 'utf8'));
                if ((json.id || entry.name) === id) {
                    fs.rmSync(path.join(DIRS.mods, entry.name), { recursive: true, force: true });
                    return true;
                }
            } catch { /* ignore */ }
        }
        return false;
    }

    importZip(zipFile) {
        const staging = path.join(DIRS.root, 'mod-staging-' + Date.now());
        try {
            if (!expandZip(zipFile, staging)) return { ok: false, error: '解压失败' };
            const manifest = findManifest(staging);
            if (!manifest) return { ok: false, error: 'mod.json 不存在' };
            const json = JSON.parse(fs.readFileSync(manifest, 'utf8'));
            const id = json.id || path.basename(path.dirname(manifest));
            if (!id) return { ok: false, error: 'mod.json 缺少 id' };
            const target = path.join(DIRS.mods, id);
            fs.rmSync(target, { recursive: true, force: true });
            copyDir(path.dirname(manifest), target);
            return { ok: true, id };
        } catch (error) {
            return { ok: false, error: error?.message || '导入失败' };
        } finally {
            fs.rmSync(staging, { recursive: true, force: true });
        }
    }

    async catalog() {
        const cacheFile = path.join(DIRS.root, 'mod-market-catalog.json');
        let cached = '';
        try { cached = fs.readFileSync(cacheFile, 'utf8'); } catch { /* ignore */ }
        let body = null;
        try {
            const response = await fetch(MARKET_ORIGIN + '/catalog.json', { signal: AbortSignal.timeout(15000) });
            if (response.ok) body = await response.text();
        } catch { /* 离线用缓存 */ }
        if (!body) body = cached;
        if (body) {
            try { fs.writeFileSync(cacheFile, body, 'utf8'); } catch { /* ignore */ }
        }
        return { ok: Boolean(body), body: body || '' };
    }

    async readme(url) {
        const safe = String(url || '').trim();
        if (!safe.startsWith(MARKET_ORIGIN + '/readmes/') || safe.includes('..')) {
            return { ok: false, body: '', error: 'invalid-readme' };
        }
        try {
            const response = await fetch(safe, { signal: AbortSignal.timeout(15000) });
            const body = response.ok ? await response.text() : '';
            return { ok: Boolean(body), body };
        } catch (error) {
            return { ok: false, body: '', error: error?.message || 'readme-failed' };
        }
    }

    async install(url, sha256) {
        const safe = String(url || '').trim().startsWith('/') ? MARKET_ORIGIN + String(url).trim() : String(url || '').trim();
        if (!safe.startsWith(MARKET_ORIGIN + '/downloads/') || safe.includes('..')) {
            return { ok: false, error: '下载地址不在市场域名内' };
        }
        const target = String(sha256 || '').trim().toLowerCase();
        if (!/^[0-9a-f]{64}$/.test(target)) return { ok: false, error: '市场校验值无效' };
        try {
            const response = await fetch(safe, { signal: AbortSignal.timeout(120000) });
            if (!response.ok) return { ok: false, error: '下载失败：HTTP ' + response.status };
            const buffer = Buffer.from(await response.arrayBuffer());
            if (buffer.length > 64 * 1024 * 1024) return { ok: false, error: '模组包过大' };
            const digest = crypto.createHash('sha256').update(buffer).digest('hex');
            if (digest !== target) return { ok: false, error: 'SHA-256 校验失败' };
            const zipFile = path.join(DIRS.root, 'market-' + Date.now() + '.zip');
            fs.writeFileSync(zipFile, buffer);
            const result = this.importZip(zipFile);
            fs.rmSync(zipFile, { force: true });
            return result;
        } catch (error) {
            return { ok: false, error: error?.message || '安装失败' };
        }
    }

    openFolder() {
        try { spawn('explorer.exe', [DIRS.mods], { detached: true, stdio: 'ignore' }).unref(); } catch { /* ignore */ }
    }
}
