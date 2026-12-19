// server/store.mjs
// 本地设置：一个 JSON 文件，字段对齐安卓的 Prefs（页面读到的 state 里那几个原生开关）。

import fs from 'node:fs';
import { DIRS } from './paths.mjs';

const DEFAULTS = {
    lyricOffsetMs: 0,
    keepScreenOn: false,
    startInPlayer: false,
    alwaysShowSystemBars: true,
    lockScreenVisualizer: false,
    uiScale: 0,
    forceLandscape: false,
    forceLandscapeMain: false,
    forceLandscapeOverlay: false,
    forceLandscapeLock: false,
    aiLyricMatchEnabled: true,
    aiLyricPackages: '[]',
    overlayEnabled: false,
    overlayAllApps: false,
    overlayOpacity: 0.8,
    remoteWindowEnabled: false,
    remoteWindowOpacity: 0.95,
    remoteWindowColor: '#111114',
    remoteWindowScale: 1,
    remoteWindowBackground: 'default',
    remoteExpandCover: true,
    remoteTextShade: false,
    remoteLyricPairs: 2,
    remoteWindowLocked: false,
    remoteLyricRows: '["original","auto","original","none"]',
    remoteNextLineMode: 'next',
    fixedWakeEnabled: false,
    fixedWakePackage: '',
    ignoredUpdateVersion: '',
    themeCache: '',
    ai: { baseUrl: '', apiKey: '', model: '' },
    spectrum: { enabled: false, source: 'random', fileName: '', audioName: '', updatedAt: 0, gain: 2.2 },
    mods: {},
    aiThemes: {},
    modEnabled: {},
    appFilter: {},
};

export class Store {
    constructor() {
        this.data = structuredClone(DEFAULTS);
        this.load();
    }

    load() {
        try {
            const raw = JSON.parse(fs.readFileSync(DIRS.settings, 'utf8'));
            this.data = { ...structuredClone(DEFAULTS), ...raw };
            this.data.ai = { ...DEFAULTS.ai, ...(raw.ai || {}) };
            this.data.spectrum = { ...DEFAULTS.spectrum, ...(raw.spectrum || {}) };
        } catch { /* 第一次运行 */ }
    }

    save() {
        try {
            fs.writeFileSync(DIRS.settings, JSON.stringify(this.data, null, 2), 'utf8');
        } catch { /* ignore */ }
    }

    get(key, fallback) {
        return this.data[key] ?? fallback;
    }

    set(key, value) {
        this.data[key] = value;
        this.save();
    }
}
