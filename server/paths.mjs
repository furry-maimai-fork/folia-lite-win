// server/paths.mjs
// 所有本地目录：设置、歌词缓存、封面、字体、视频、图片、频谱音频、模组。都在 %APPDATA%\Folia-Lite-Win。

import fs from 'node:fs';
import path from 'node:path';

const appData = process.env.APPDATA || path.join(process.env.USERPROFILE || '.', 'AppData', 'Roaming');

export const ROOT = path.join(appData, 'Folia-Lite-Win');

export const DIRS = {
    root: ROOT,
    settings: path.join(ROOT, 'settings.json'),
    lyrics: path.join(ROOT, 'lyrics'),
    covers: path.join(ROOT, 'covers'),
    user: path.join(ROOT, 'user'),
    font: path.join(ROOT, 'font'),
    video: path.join(ROOT, 'video'),
    spectrum: path.join(ROOT, 'spectrum'),
    mods: path.join(ROOT, 'mods'),
    logs: path.join(ROOT, 'logs'),
};

export function ensureDirs() {
    for (const value of Object.values(DIRS)) {
        if (value === DIRS.settings) continue;
        try { fs.mkdirSync(value, { recursive: true }); } catch { /* ignore */ }
    }
}

export const APP_VERSION = '0.1.0';
