// server/app.mjs
// 组装层：把媒体、歌词、模组、AI 组合成页面需要的状态，并实现 window.FoliaNative 的全部方法。
// 安卓那边的 NativeBridge 是 78 个 @JavascriptInterface 方法，这里逐个对应；桌面上没有的
// （锁屏、通知使用权、悬浮窗权限）返回无害值，不阻塞界面。

import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { DIRS, APP_VERSION } from './paths.mjs';
import { Store } from './store.mjs';
import { MediaService } from './media/index.mjs';
import { LyricManager } from './lyrics/manager.mjs';
import { Assets } from './assets.mjs';
import { Mods } from './mods.mjs';
import { AiClient } from './ai.mjs';

const scriptDir = path.dirname(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1'));

const spawnDetached = (command, args) => {
    try { spawn(command, args, { detached: true, stdio: 'ignore' }).unref(); } catch { /* ignore */ }
};

export class LiteApp {
    constructor({ demo = false, log = console } = {}) {
        this.demo = demo;
        this.log = log;
        this.store = new Store();
        this.media = new MediaService({ scriptDir, coverDir: DIRS.covers, log, demo });
        this.lyrics = new LyricManager({ cacheDir: DIRS.lyrics, getOffset: () => Number(this.store.get('lyricOffsetMs', 0)) || 0, log });
        this.assets = new Assets({ log });
        this.mods = new Mods({ store: this.store, log });
        this.ai = new AiClient({ store: this.store, log });
        this.searches = new Map();
        this.previews = new Map();
        this.tokenSeq = 1;
        this.evalSink = () => {};
        this.stateCache = { at: 0, json: '' };
    }

    start() {
        this.media.start();
        setInterval(() => this.syncTrack(), 500).unref?.();
        this.syncTrack();
    }

    stop() {
        this.media.stop();
    }

    syncTrack() {
        const track = this.media.currentTrack();
        if (!track) {
            this.lyrics.setTrack(null);
            return;
        }
        this.lyrics.setTrack({
            key: track.key,
            title: track.title,
            artist: track.artist,
            album: track.album,
            durationMs: track.duration,
        });
    }

    evalInPage(code) {
        try { this.evalSink(code); } catch { /* ignore */ }
    }

    trackJson(track) {
        if (!track) return null;
        const out = {
            key: track.key,
            title: track.title,
            artist: track.artist,
            album: track.album,
            duration: track.duration || 0,
        };
        if (track.cover) out.cover = track.cover;
        return out;
    }

    stateObject() {
        const track = this.media.currentTrack();
        const previous = this.media.previous;
        const stats = this.lyrics.cacheStats();
        const known = track ? [{ package: this.media.lastMusicPackage(), label: this.media.lastMusicPackage() }] : [];
        return {
            track: this.trackJson(track),
            previous: this.trackJson(previous),
            queue: JSON.parse(this.media.queueJson()),
            playing: this.media.isPlaying(),
            buffering: false,
            position: this.media.positionMs(),
            speed: this.media.speed || 1,
            notificationAccess: true,
            offset: Number(this.store.get('lyricOffsetMs', 0)) || 0,
            keepScreenOn: Boolean(this.store.get('keepScreenOn')),
            startInPlayer: Boolean(this.store.get('startInPlayer')),
            systemBarsAlwaysVisible: Boolean(this.store.get('alwaysShowSystemBars')),
            lockScreenVisualizer: false,
            uiScale: Number(this.store.get('uiScale', 0)) || 0,
            forceLandscape: false,
            forceLandscapeMain: false,
            forceLandscapeOverlay: false,
            forceLandscapeLock: false,
            aiLyricMatchEnabled: Boolean(this.store.get('aiLyricMatchEnabled')),
            aiLyricPackages: this.store.get('aiLyricPackages', '[]'),
            remoteWindowEnabled: false,
            remoteWindowOpacity: Number(this.store.get('remoteWindowOpacity', 0.95)),
            remoteWindowColor: this.store.get('remoteWindowColor', '#111114'),
            remoteWindowScale: Number(this.store.get('remoteWindowScale', 1)),
            remoteWindowBackground: this.store.get('remoteWindowBackground', 'default'),
            remoteExpandCover: Boolean(this.store.get('remoteExpandCover')),
            remoteTextShade: Boolean(this.store.get('remoteTextShade')),
            remoteLyricPairs: Number(this.store.get('remoteLyricPairs', 2)),
            remoteWindowLocked: false,
            remoteLyricRows: this.store.get('remoteLyricRows', '["original","auto","original","none"]'),
            remoteNextLineMode: this.store.get('remoteNextLineMode', 'next'),
            knownMusicApps: known,
            lastMusicPackage: this.media.lastMusicPackage(),
            fixedWakeEnabled: false,
            fixedWakePackage: '',
            updateChecking: false,
            updateAvailable: false,
            latestVersion: '',
            updateUrl: '',
            updateError: '',
            ignoredUpdateVersion: this.store.get('ignoredUpdateVersion', ''),
            overlayEnabled: false,
            overlayAllApps: false,
            overlayOpacity: Number(this.store.get('overlayOpacity', 0.8)),
            overlayRunning: false,
            overlayPermission: false,
            overlayUsageAccess: false,
            cacheSize: stats.size,
            cacheCount: stats.count,
            version: APP_VERSION,
            lyricRev: this.lyrics.revision,
            lyricStatus: this.lyrics.status,
            manual: this.lyrics.manual,
        };
    }

    stateJson() {
        const now = Date.now();
        if (now - this.stateCache.at < 200) return this.stateCache.json;
        const json = JSON.stringify(this.stateObject());
        this.stateCache = { at: now, json };
        return json;
    }

    lyricJson() {
        return this.lyrics.docJson();
    }

    snapshot() {
        return {
            state: this.stateJson(),
            lyric: this.lyricJson(),
            queue: this.media.queueJson(),
            mods: JSON.stringify(this.mods.list()),
            apps: '[]',
            font: JSON.stringify(this.assets.fontAsset() || {}),
            video: JSON.stringify(this.assets.videoAsset() || {}),
            cappella: { avatars: JSON.stringify(this.assets.cappella('avatars')), emoji: JSON.stringify(this.assets.cappella('emoji')) },
            themeCache: this.store.get('themeCache', ''),
            ai: JSON.stringify(this.ai.settings()),
            modsPath: DIRS.mods,
            spectrum: JSON.stringify(this.store.get('spectrum', {})),
            aiThemes: this.store.data.aiThemes || {},
            searches: {},
            previews: {},
            appFilters: {},
        };
    }

    /** 页面轮询的搜索结果：token → 已就绪的结果 JSON。 */
    pollSearch(token) {
        return this.searches.get(Number(token)) || JSON.stringify({ done: true, items: [] });
    }

    pollPreview(token) {
        return this.previews.get(Number(token)) || '';
    }

    copyText(text) {
        const value = String(text ?? '');
        try {
            const child = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', 'Set-Clipboard -Value ' + JSON.stringify(value)], { windowsHide: true, stdio: 'ignore' });
            child.unref();
        } catch { /* ignore */ }
    }

    openUrl(url) {
        const safe = String(url || '');
        if (!/^https?:\/\//i.test(safe)) return;
        spawnDetached('rundll32.exe', ['url.dll,FileProtocolHandler', safe]);
    }

    async call(method, args = []) {
        switch (method) {
            case 'state': return this.stateJson();
            case 'lyric': return this.lyricJson();
            case 'getQueue': return this.media.queueJson();
            case 'control': await this.media.control(String(args[0] || 'toggle'), Number(args[1] ?? -1)); return true;
            case 'selectQueueItem': return true;
            case 'setPref': {
                const [key, value] = args;
                if (key === 'offset') this.store.set('lyricOffsetMs', Number(value) || 0);
                return true;
            }
            case 'setKeepScreenOn': this.store.set('keepScreenOn', Boolean(args[0])); return true;
            case 'setStartInPlayer': this.store.set('startInPlayer', Boolean(args[0])); return true;
            case 'setSystemBarsVisible': this.store.set('alwaysShowSystemBars', Boolean(args[0])); return true;
            case 'setLockScreenVisualizer': return true;
            case 'setUiScale': this.store.set('uiScale', Number(args[0]) || 0); return true;
            case 'setForceLandscape': this.store.set('forceLandscape', Boolean(args[0])); return true;
            case 'setAiLyricMatch': this.store.set('aiLyricMatchEnabled', Boolean(args[0])); return true;
            case 'setFixedWake': return true;
            case 'setFrameRate': return true;
            case 'notifySettingsChanged': this.evalInPage('window.__foliaSettingsChanged&&window.__foliaSettingsChanged()'); return true;
            case 'setSpectrum': return true;
            case 'reloadOverlay': return true;
            case 'notifyOverlayReady': return true;
            case 'setOverlay': return false;
            case 'setOverlayOpacity': this.store.set('overlayOpacity', Number(args[0]) || 0.8); return true;
            case 'setRemoteWindow': return true;
            case 'setRemoteWindowStyle': return true;
            case 'setRemoteWindowOptions': return true;
            case 'setRemoteWindowLocked': return true;
            case 'setRemoteDragBlocked': return true;
            case 'setRemoteWindowContentWidth': return true;
            case 'exitLockScreen': return true;
            case 'closeRemoteWindow': return true;
            case 'setLockScreenChromeVisible': return true;
            case 'setHudMode': return true;
            case 'openPermission': return true;
            case 'requestMicrophonePermission': return true;
            case 'startSystemAudio': return true;
            case 'stopSystemAudio': return true;
            case 'startMicrophoneSpectrum': return true;
            case 'stopMicrophoneSpectrum': return true;
            case 'getSpectrumSettings': return JSON.stringify(this.store.get('spectrum', {}));
            case 'setSpectrumSettings': {
                try {
                    const incoming = JSON.parse(String(args[0] || '{}'));
                    const current = this.store.get('spectrum', {});
                    this.store.set('spectrum', { ...current, ...incoming, updatedAt: Date.now() });
                } catch { /* ignore */ }
                return JSON.stringify(this.store.get('spectrum', {}));
            }
            case 'pickSpectrumAudio': {
                const files = await this.pickAudio();
                if (files.length) {
                    const name = 'audio' + path.extname(files[0]).toLowerCase();
                    try {
                        fs.copyFileSync(files[0], path.join(DIRS.spectrum, name));
                        const current = this.store.get('spectrum', {});
                        this.store.set('spectrum', { ...current, fileName: path.basename(files[0]), audioName: name, updatedAt: Date.now() });
                    } catch { /* ignore */ }
                }
                return JSON.stringify(this.store.get('spectrum', {}));
            }
            case 'pickFont': this.assets.pickFont(args[0], (id, json) => this.evalInPage('window.__foliaFontPicked&&window.__foliaFontPicked(' + JSON.stringify(id) + ',' + JSON.stringify(json) + ')')); return true;
            case 'fontAsset': return JSON.stringify(this.assets.fontAsset() || {});
            case 'clearFontAsset': this.assets.clearFont(); return true;
            case 'pickVideo': this.assets.pickVideo(args[0], (id, json) => this.evalInPage('window.__foliaVideoPicked&&window.__foliaVideoPicked(' + JSON.stringify(id) + ',' + JSON.stringify(json) + ')')); return true;
            case 'videoAsset': return JSON.stringify(this.assets.videoAsset() || {});
            case 'clearVideoAsset': this.assets.clearVideo(); return true;
            case 'pickCappellaImages': this.assets.pickCappella(String(args[0] || 'avatars'), args[1], (id, json) => this.evalInPage('window.__foliaCappellaPicked&&window.__foliaCappellaPicked(' + JSON.stringify(id) + ',' + JSON.stringify(json) + ')')); return true;
            case 'cappellaAssets': return JSON.stringify(this.assets.cappella(String(args[0] || 'avatars')));
            case 'clearCappellaAssets': this.assets.clearCappella(String(args[0] || 'avatars')); return true;
            case 'themeCache': return this.store.get('themeCache', '');
            case 'setThemeCache': this.store.set('themeCache', String(args[0] || '')); return true;
            case 'pushTheme': this.store.set('themeCache', String(args[0] || '')); return true;
            case 'cachedAiTheme': return this.store.data.aiThemes?.[String(args[0] || '')] || '';
            case 'saveAiTheme': {
                const key = String(args[0] || '');
                if (key) {
                    this.store.data.aiThemes = { ...(this.store.data.aiThemes || {}), [key]: String(args[1] || '') };
                    this.store.save();
                }
                return true;
            }
            case 'chooseRandomVisualizerMode': {
                try {
                    const modes = JSON.parse(String(args[1] || '[]'));
                    const current = String(args[2] || '');
                    const pool = modes.filter(mode => typeof mode === 'string' && mode !== current);
                    if (!pool.length) return current;
                    return pool[Math.floor(Math.random() * pool.length)];
                } catch {
                    return String(args[2] || '');
                }
            }
            case 'aiSettings': return JSON.stringify(this.ai.settings());
            case 'setAiSettings': this.ai.save(args[0], args[1], args[2]); return true;
            case 'aiGenerate': {
                const prompt = String(args[0] || '');
                const callbackId = String(args[1] || '');
                this.ai.generate(prompt).then(result => {
                    this.evalInPage('window.__foliaAiResult&&window.__foliaAiResult(' + JSON.stringify(callbackId) + ',' + JSON.stringify(JSON.stringify(result)) + ')');
                });
                return true;
            }
            case 'startSearch': {
                const token = Number(args[1]) || this.tokenSeq++;
                const query = String(args[0] || '');
                this.lyrics.search(query).then(items => {
                    this.searches.set(token, JSON.stringify({ done: true, items }));
                }).catch(() => {
                    this.searches.set(token, JSON.stringify({ done: true, items: [] }));
                });
                return token;
            }
            case 'pollSearch': return this.pollSearch(args[0]);
            case 'startPreview': {
                const token = Number(args[1]) || this.tokenSeq++;
                const id = String(args[0] || '');
                this.lyrics.preview(id).then(json => {
                    if (json) this.previews.set(token, json);
                }).catch(() => { /* ignore */ });
                return token;
            }
            case 'pollPreview': return this.pollPreview(args[0]);
            case 'applyLyric': {
                const track = this.media.currentTrack();
                await this.lyrics.apply(String(args[0] || ''), track ? {
                    key: track.key, title: track.title, artist: track.artist, album: track.album, durationMs: track.duration,
                } : null);
                return true;
            }
            case 'clearMatch': {
                const track = this.media.currentTrack();
                this.lyrics.clearManual(track ? {
                    key: track.key, title: track.title, artist: track.artist, album: track.album, durationMs: track.duration,
                } : null);
                return true;
            }
            case 'clearLyricCache': this.lyrics.clearCache(); return true;
            case 'listMods': return JSON.stringify(this.mods.list());
            case 'setModEnabled': this.mods.setEnabled(String(args[0] || ''), Boolean(args[1])); return true;
            case 'removeMod': this.mods.remove(String(args[0] || '')); return true;
            case 'modsPath': return DIRS.mods;
            case 'openModsFolder': this.mods.openFolder(); return true;
            case 'modMarketCatalog': return JSON.stringify(await this.mods.catalog());
            case 'modMarketReadme': return JSON.stringify(await this.mods.readme(String(args[0] || '')));
            case 'installMarketMod': return JSON.stringify(await this.mods.install(String(args[0] || ''), String(args[1] || '')));
            case 'pickModZip': {
                const callbackId = String(args[0] || '');
                const files = await this.pickZip();
                const result = files.length ? this.mods.importZip(files[0]) : { ok: false, error: '未选择文件' };
                this.evalInPage('window.__foliaModPicked&&window.__foliaModPicked(' + JSON.stringify(callbackId) + ',' + JSON.stringify(JSON.stringify(result)) + ')');
                return true;
            }
            case 'listApps': return '[]';
            case 'getAppFilter': return JSON.stringify({ enabled: false, packages: '' });
            case 'setAppFilter': return true;
            case 'copyText': this.copyText(args[0]); return true;
            case 'openUrl': this.openUrl(args[0]); return true;
            case 'openFullMode': this.openUrl('https://www.bilibili.com/toy/foila'); return true;
            case 'exitApp': setTimeout(() => process.exit(0), 50); return true;
            case 'resumeSystemPlayback': await this.media.control('play'); return true;
            case 'checkUpdate': return false;
            case 'ignoreUpdate': this.store.set('ignoredUpdateVersion', String(args[0] || '')); return true;
            default:
                return null;
        }
    }

    pickAudio() {
        return new Promise(resolve => {
            const child = spawn('powershell.exe', [
                '-NoProfile', '-NonInteractive', '-STA', '-ExecutionPolicy', 'Bypass',
                '-File', path.join(scriptDir, 'ps', 'pick-file.ps1'),
                '-Title', '选择频谱音频',
                '-Filter', '音频文件|*.mp3;*.m4a;*.wav;*.flac;*.ogg|所有文件|*.*',
            ], { windowsHide: true });
            let out = '';
            child.stdout.on('data', chunk => { out += String(chunk); });
            child.on('exit', () => resolve(parseFiles(out)));
            child.on('error', () => resolve([]));
        });
    }

    pickZip() {
        return new Promise(resolve => {
            const child = spawn('powershell.exe', [
                '-NoProfile', '-NonInteractive', '-STA', '-ExecutionPolicy', 'Bypass',
                '-File', path.join(scriptDir, 'ps', 'pick-file.ps1'),
                '-Title', '导入模组压缩包',
                '-Filter', '模组包|*.zip|所有文件|*.*',
            ], { windowsHide: true });
            let out = '';
            child.stdout.on('data', chunk => { out += String(chunk); });
            child.on('exit', () => resolve(parseFiles(out)));
            child.on('error', () => resolve([]));
        });
    }
}

function parseFiles(out) {
    const lines = String(out || '').split(/\r?\n/).map(line => line.trim()).filter(Boolean).reverse();
    for (const line of lines) {
        if (!line.startsWith('{')) continue;
        try {
            const parsed = JSON.parse(line);
            return Array.isArray(parsed.files) ? parsed.files : [];
        } catch { /* keep looking */ }
    }
    return [];
}
