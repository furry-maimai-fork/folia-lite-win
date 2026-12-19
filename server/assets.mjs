// server/assets.mjs
// 本地文件：字体 / 视频 / 图片 / 频谱音频的选取与落盘。页面用 /font /video /user /spectrum 取回。
// 安卓那边是 WebViewAssetLoader 的路径处理器，桌面端直接变成 HTTP 路由。

import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { DIRS } from './paths.mjs';

const MIME = {
    '.png': 'image/png', '.jpg': 'image/jpeg', '.jpeg': 'image/jpeg', '.webp': 'image/webp', '.gif': 'image/gif',
    '.ttf': 'font/ttf', '.otf': 'font/otf', '.woff': 'font/woff', '.woff2': 'font/woff2',
    '.mp4': 'video/mp4', '.webm': 'video/webm', '.mkv': 'video/x-matroska', '.mov': 'video/quicktime',
    '.mp3': 'audio/mpeg', '.m4a': 'audio/mp4', '.wav': 'audio/wav', '.flac': 'audio/flac', '.ogg': 'audio/ogg',
};

export const mimeOf = file => MIME[path.extname(file).toLowerCase()] || 'application/octet-stream';

const pickScript = path.join(path.dirname(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1')), 'ps', 'pick-file.ps1');

function runPick({ title, filter, multi }) {
    return new Promise(resolve => {
        const args = ['-NoProfile', '-NonInteractive', '-STA', '-ExecutionPolicy', 'Bypass',
            '-File', pickScript, '-Title', title, '-Filter', filter];
        if (multi) args.push('-Multi');
        const child = spawn('powershell.exe', args, { windowsHide: true });
        let out = '';
        child.stdout.on('data', chunk => { out += String(chunk); });
        child.on('exit', () => {
            const lines = out.split(/\r?\n/).map(item => item.trim()).filter(Boolean).reverse();
            for (const line of lines) {
                if (!line.startsWith('{')) continue;
                try {
                    const parsed = JSON.parse(line);
                    resolve(Array.isArray(parsed.files) ? parsed.files : []);
                    return;
                } catch { /* keep looking */ }
            }
            resolve([]);
        });
        child.on('error', () => resolve([]));
    });
}

const copyInto = (src, dir, name) => {
    fs.mkdirSync(dir, { recursive: true });
    const target = path.join(dir, name);
    fs.copyFileSync(src, target);
    return target;
};

const safeName = name => String(name || 'file').replace(/[\\/:*?"<>|]+/g, '_').slice(0, 80);

export class Assets {
    constructor({ log = console } = {}) {
        this.log = log;
    }

    async pickFont(callbackId, onDone) {
        const files = await runPick({ title: '选择歌词字体', filter: '字体文件|*.ttf;*.otf;*.woff;*.woff2|所有文件|*.*', multi: false });
        if (!files.length) {
            onDone(callbackId, JSON.stringify({ ok: false, error: '未选择字体' }));
            return;
        }
        try {
            this.clearFont();
            const name = 'font' + path.extname(files[0]).toLowerCase();
            const target = copyInto(files[0], DIRS.font, name);
            const stat = fs.statSync(target);
            onDone(callbackId, JSON.stringify({ ok: true, name: path.basename(files[0]), path: name, size: stat.size }));
        } catch (error) {
            onDone(callbackId, JSON.stringify({ ok: false, error: String(error?.message || error) }));
        }
    }

    fontAsset() {
        try {
            const names = fs.readdirSync(DIRS.font).filter(name => name.startsWith('font.'));
            if (!names.length) return null;
            const name = names[0];
            const stat = fs.statSync(path.join(DIRS.font, name));
            return { name, path: name, size: stat.size, ok: true };
        } catch {
            return null;
        }
    }

    clearFont() {
        try {
            for (const name of fs.readdirSync(DIRS.font)) fs.rmSync(path.join(DIRS.font, name), { force: true });
        } catch { /* ignore */ }
    }

    async pickVideo(callbackId, onDone) {
        const files = await runPick({ title: '选择背景视频', filter: '视频文件|*.mp4;*.webm;*.mkv;*.mov|所有文件|*.*', multi: false });
        if (!files.length) {
            onDone(callbackId, JSON.stringify({ ok: false, error: '未选择视频' }));
            return;
        }
        try {
            this.clearVideo();
            const name = 'video' + path.extname(files[0]).toLowerCase();
            const target = copyInto(files[0], DIRS.video, name);
            const stat = fs.statSync(target);
            onDone(callbackId, JSON.stringify({ ok: true, name: path.basename(files[0]), path: name, size: stat.size }));
        } catch (error) {
            onDone(callbackId, JSON.stringify({ ok: false, error: String(error?.message || error) }));
        }
    }

    videoAsset() {
        try {
            const names = fs.readdirSync(DIRS.video).filter(name => name.startsWith('video.'));
            if (!names.length) return null;
            const name = names[0];
            const stat = fs.statSync(path.join(DIRS.video, name));
            return { name, path: name, size: stat.size, ok: true };
        } catch {
            return null;
        }
    }

    clearVideo() {
        try {
            for (const name of fs.readdirSync(DIRS.video)) fs.rmSync(path.join(DIRS.video, name), { force: true });
        } catch { /* ignore */ }
    }

    async pickCappella(kind, callbackId, onDone) {
        const files = await runPick({ title: '选择图片', filter: '图片|*.png;*.jpg;*.jpeg;*.webp;*.gif|所有文件|*.*', multi: true });
        if (!files.length) {
            onDone(callbackId, JSON.stringify([]));
            return;
        }
        const items = [];
        try {
            fs.mkdirSync(DIRS.user, { recursive: true });
            let index = 0;
            for (const file of files) {
                index += 1;
                const name = kind + '-' + Date.now() + '-' + index + path.extname(file).toLowerCase();
                copyInto(file, DIRS.user, safeName(name));
                items.push({ name: path.basename(file), path: safeName(name) });
            }
        } catch (error) {
            this.log.warn?.('[assets] 复制图片失败', error);
        }
        onDone(callbackId, JSON.stringify(items));
    }

    cappella(kind) {
        try {
            return fs.readdirSync(DIRS.user)
                .filter(name => name.startsWith(kind + '-'))
                .map(name => ({ name, path: name }));
        } catch {
            return [];
        }
    }

    clearCappella(kind) {
        try {
            for (const name of fs.readdirSync(DIRS.user)) {
                if (name.startsWith(kind + '-')) fs.rmSync(path.join(DIRS.user, name), { force: true });
            }
        } catch { /* ignore */ }
    }
}
