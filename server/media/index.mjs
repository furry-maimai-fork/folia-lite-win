// server/media/index.mjs
// 媒体层：把 SMTC 快照翻成 Lite 需要的曲目、进度和队列。对应 MediaRepo.kt + PlaybackQueue.kt 的对外形状。

import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { SmtcWatcher } from './smtc.mjs';

const keyOf = snapshot => {
    const title = (snapshot.title || '').trim().toLowerCase();
    const artist = (snapshot.artist || '').trim().toLowerCase();
    const bucket = snapshot.durationMs > 0 ? Math.round(snapshot.durationMs / 2000) : 'x';
    return crypto.createHash('sha1')
        .update((snapshot.source || '') + '|' + title + '|' + artist + '|' + bucket)
        .digest('hex')
        .slice(0, 16);
};

const statusPlaying = status => status === 'Playing';

export class MediaService {
    constructor({ scriptDir, coverDir, log = console, demo = false }) {
        this.scriptDir = scriptDir;
        this.coverDir = coverDir;
        this.log = log;
        this.demo = demo;
        this.watcher = null;
        this.snapshot = null;
        this.track = null;
        this.previous = null;
        this.playing = false;
        this.buffering = false;
        this.speed = 1;
        this.coverKey = '';
        this.coverFile = '';
        this.demoStartedAt = Date.now();
        try { fs.mkdirSync(coverDir, { recursive: true }); } catch { /* ignore */ }
    }

    start() {
        if (this.demo) {
            this.snapshot = null;
            return;
        }
        this.watcher = new SmtcWatcher({ scriptDir: this.scriptDir, log: this.log });
        this.watcher.on('snapshot', snapshot => this.onSnapshot(snapshot));
        this.watcher.start();
    }

    stop() {
        this.watcher?.stop();
    }

    onSnapshot(snapshot) {
        this.snapshot = snapshot;
        if (!snapshot.hasSession) {
            this.track = null;
            this.playing = false;
            this.previous = null;
            this.coverKey = '';
            return;
        }
        const playing = statusPlaying(snapshot.status);
        this.playing = playing;
        this.speed = snapshot.rate || 1;
        const key = keyOf(snapshot);
        if (!this.track || this.track.key !== key) {
            this.previous = this.track;
            this.track = {
                key,
                title: snapshot.title || '未知歌曲',
                artist: snapshot.artist || '',
                album: snapshot.album || '',
                duration: snapshot.durationMs || 0,
            };
            this.coverKey = snapshot.hasThumbnail ? key : '';
            this.coverFile = '';
            if (snapshot.hasThumbnail) this.fetchCover(snapshot, key);
        } else {
            this.track = { ...this.track, title: snapshot.title || this.track.title };
        }
    }

    async fetchCover(snapshot, key) {
        const outFile = path.join(this.coverDir, key + '.img');
        const result = await this.watcher?.extractCover(snapshot.source, outFile);
        if (!result) {
            try { fs.rmSync(outFile, { force: true }); } catch { /* ignore */ }
            return;
        }
        this.coverFile = outFile;
        if (this.track?.key === key) this.track = { ...this.track, cover: '/__lite/cover/' + key };
    }

    currentTrack() {
        if (this.demo) return this.demoTrack();
        return this.track;
    }

    demoTrack() {
        const elapsed = (Date.now() - this.demoStartedAt) / 1000;
        return {
            key: 'demo-qilixiang',
            title: '七里香',
            artist: '周杰伦',
            album: '七里香',
            duration: 299000,
            position: Math.floor(elapsed * 1000) % 299000,
            playing: true,
            source: 'demo',
        };
    }

    positionMs() {
        if (this.demo) return this.demoTrack().position;
        const snapshot = this.snapshot;
        if (!snapshot?.hasSession) return 0;
        let position = snapshot.positionMs;
        if (this.playing && snapshot.hasTimeline && snapshot.lastUpdatedMs) {
            const base = Math.max(snapshot.lastUpdatedMs, snapshot.at || 0);
            position += Math.max(0, Date.now() - base) * (snapshot.rate || 1);
        }
        const duration = snapshot.durationMs || 0;
        return Math.max(0, Math.min(duration || Number.MAX_SAFE_INTEGER, Math.round(position)));
    }

    isPlaying() {
        return this.demo ? true : this.playing;
    }

    queueJson() {
        const track = this.currentTrack();
        if (!track) return JSON.stringify({ entries: [], cursor: 0, error: '' });
        return JSON.stringify({
            entries: [{
                key: track.key,
                title: track.title,
                artist: track.artist,
                album: track.album,
                duration: track.duration,
                packageName: this.demo ? 'demo' : (this.snapshot?.source ?? ''),
                cover: track.cover || '',
            }],
            cursor: 0,
            error: '',
        });
    }

    async control(action, seekMs = -1) {
        if (this.demo) return;
        const source = this.snapshot?.source ?? '';
        await this.watcher?.control(action, seekMs, source);
    }

    lastMusicPackage() {
        if (this.demo) return 'demo';
        return this.snapshot?.source ?? '';
    }
}
