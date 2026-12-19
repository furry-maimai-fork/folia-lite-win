// server/media/smtc.mjs
// Windows SMTC 读取：常驻 Windows PowerShell 5.1 子进程轮询 Windows.Media.Control，
// 每次输出一行 JSON。逻辑来自 smtc-bridge 的 lib/smtc.cjs（同一套 ps 脚本）。

import { spawn } from 'node:child_process';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import path from 'node:path';
import readline from 'node:readline';
import os from 'node:os';

const MIN_VALID_EPOCH_MS = Date.UTC(2000, 0, 1);
const RESTART_MS = 2000;

function resolvePowerShell() {
    if (process.platform !== 'win32') return null;
    const systemRoot = process.env.SystemRoot || process.env.windir || 'C:\\Windows';
    const full = path.join(systemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
    return fs.existsSync(full) ? full : 'powershell.exe';
}

const num = (value, fallback = 0) => {
    const parsed = Number(value);
    return Number.isFinite(parsed) ? parsed : fallback;
};

export class SmtcWatcher extends EventEmitter {
    constructor({ scriptDir, log = console, intervalMs = 450 }) {
        super();
        this.scriptDir = scriptDir;
        this.log = log;
        this.intervalMs = intervalMs;
        this.powerShell = resolvePowerShell();
        this.child = null;
        this.reader = null;
        this.stopping = false;
        this.restartTimer = null;
        this.startupTimer = null;
        this.snapshot = null;
        this.lastSnapshotAt = 0;
    }

    start() {
        if (!this.powerShell) {
            this.log.warn('[SMTC] 没有 Windows PowerShell，无法读取系统媒体。');
            return;
        }
        if (this.child) return;
        this.stopping = false;
        const script = path.join(this.scriptDir, 'ps', 'smtc-watch.ps1');
        const child = spawn(this.powerShell, [
            '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
            '-File', script, '-IntervalMs', String(this.intervalMs),
            '-ExcludeAppId', 'top.izuna.foliamajor',
        ], { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
        this.child = child;
        this.reader = readline.createInterface({ input: child.stdout, crlfDelay: Infinity });
        this.reader.on('line', line => this.onLine(line));
        child.stderr.setEncoding('utf8');
        child.stderr.on('data', chunk => {
            const text = String(chunk).trim();
            if (text) this.log.warn('[SMTC] ' + text.slice(0, 300));
        });
        child.on('error', error => this.log.warn('[SMTC] watcher error', error));
        child.on('exit', () => {
            this.reader?.close();
            this.reader = null;
            this.child = null;
            if (this.stopping) return;
            setTimeout(() => { if (!this.stopping) this.start(); }, RESTART_MS).unref?.();
        });
        clearTimeout(this.startupTimer);
        this.startupTimer = setTimeout(() => {
            if (this.stopping) return;
            if (this.lastSnapshotAt && Date.now() - this.lastSnapshotAt < 12000) return;
            this.log.warn('[SMTC] 12 秒没有快照，重启 watcher。');
            this.restart();
        }, 12000);
        this.startupTimer.unref?.();
    }

    restart() {
        this.stop();
        this.stopping = false;
        this.start();
    }

    stop() {
        this.stopping = true;
        clearTimeout(this.startupTimer);
        clearTimeout(this.restartTimer);
        this.reader?.close();
        this.reader = null;
        const child = this.child;
        this.child = null;
        if (child) {
            try { child.kill(); } catch { /* ignore */ }
        }
    }

    onLine(line) {
        const text = String(line || '').trim();
        if (!text.startsWith('{')) return;
        let message;
        try { message = JSON.parse(text); } catch { return; }
        if (message.type === 'snapshot') {
            clearTimeout(this.startupTimer);
            this.snapshot = this.normalize(message);
            this.lastSnapshotAt = Date.now();
            this.emit('snapshot', this.snapshot);
        }
    }

    normalize(raw) {
        const lastUpdatedMs = num(raw.lastUpdatedMs, 0);
        return {
            at: num(raw.at, Date.now()),
            hasSession: raw.hasSession === true,
            source: typeof raw.source === 'string' ? raw.source : '',
            status: typeof raw.status === 'string' ? raw.status : 'Unknown',
            title: typeof raw.title === 'string' ? raw.title.trim() : '',
            artist: typeof raw.artist === 'string' ? raw.artist.trim() : '',
            album: typeof raw.album === 'string' ? raw.album.trim() : '',
            durationMs: Math.max(0, num(raw.durationMs, 0)),
            positionMs: Math.max(0, num(raw.positionMs, 0)),
            lastUpdatedMs: lastUpdatedMs > MIN_VALID_EPOCH_MS ? lastUpdatedMs : 0,
            rate: num(raw.rate, 1) || 1,
            hasThumbnail: raw.hasThumbnail === true,
            hasTimeline: raw.hasTimeline === true,
        };
    }

    /** 取封面：一次性 ps 脚本写文件，再读回来。 */
    async extractCover(sourceAppId, outFile) {
        if (!this.powerShell || !sourceAppId) return null;
        const script = path.join(this.scriptDir, 'ps', 'smtc-thumb.ps1');
        return new Promise(resolve => {
            const child = spawn(this.powerShell, [
                '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                '-File', script, '-SourceAppId', sourceAppId, '-OutFile', outFile,
            ], { windowsHide: true });
            let output = '';
            child.stdout.on('data', chunk => { output += String(chunk); });
            const timer = setTimeout(() => { try { child.kill(); } catch { /* ignore */ } resolve(null); }, 10000);
            child.on('exit', () => {
                clearTimeout(timer);
                const lines = output.split(/\r?\n/).map(item => item.trim()).filter(Boolean).reverse();
                for (const line of lines) {
                    if (!line.startsWith('{')) continue;
                    try {
                        const result = JSON.parse(line);
                        resolve(result.ok === true ? result : null);
                        return;
                    } catch { /* keep looking */ }
                }
                resolve(null);
            });
            child.on('error', () => { clearTimeout(timer); resolve(null); });
        });
    }

    /** 一次性控制：play/pause/toggle/next/previous/seek。 */
    async control(action, seekMs = -1, sourceAppId = '') {
        if (!this.powerShell) return { ok: false, reason: 'unsupported-platform' };
        const script = action === 'seek'
            ? path.join(this.scriptDir, 'ps', 'smtc-seek.ps1')
            : path.join(this.scriptDir, 'ps', 'smtc-control.ps1');
        const args = ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', script];
        if (action === 'seek') {
            args.push('-PositionMs', String(Math.max(0, Math.round(seekMs))));
        } else {
            args.push('-Action', action === 'prev' ? 'previous' : action);
        }
        if (sourceAppId) args.push('-SourceAppId', sourceAppId);
        return new Promise(resolve => {
            const child = spawn(this.powerShell, args, { windowsHide: true });
            let output = '';
            let stderr = '';
            child.stdout.on('data', chunk => { output += String(chunk); });
            child.stderr.on('data', chunk => { stderr += String(chunk); });
            const timer = setTimeout(() => {
                try { child.kill(); } catch { /* ignore */ }
                resolve({ ok: false, reason: 'timeout' });
            }, 8000);
            child.on('exit', () => {
                clearTimeout(timer);
                const lines = output.split(/\r?\n/).map(item => item.trim()).filter(Boolean).reverse();
                for (const line of lines) {
                    if (!line.startsWith('{')) continue;
                    try { resolve(JSON.parse(line)); return; } catch { /* keep looking */ }
                }
                resolve({ ok: false, reason: 'no-result', message: stderr.trim().slice(0, 300) });
            });
            child.on('error', error => { clearTimeout(timer); resolve({ ok: false, reason: error.message }); });
        });
    }
}

export const tmpDir = () => path.join(os.tmpdir(), 'folia-lite-win-smtc');
