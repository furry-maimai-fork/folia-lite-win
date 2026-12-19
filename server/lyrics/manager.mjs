// server/lyrics/manager.mjs
// 歌词状态机：按当前曲目自动匹配、缓存、手动搜索/预览/应用。对应 LyricRepo.kt。
// 页面每 700ms 调一次 lyric()，所以这里只维护状态，不主动推。

import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { SOURCES, matchScore, fetchCandidate } from './sources.mjs';

const SOURCE_ORDER = ['网易云音乐', 'QQ 音乐', '酷狗音乐', '汽水音乐', 'LRCLIB'];
const MAX_CACHE_BYTES = 40 * 1024 * 1024;

const wordLevel = lines => lines?.some(line => (line.words?.length ?? 0) > 1) ?? false;

function serializeLines(lines) {
    return (lines ?? []).map(line => {
        const out = { s: line.startMs, e: line.endMs, t: line.text };
        if (line.translation) out.tr = line.translation;
        if (line.romanization) out.ro = line.romanization;
        if (line.words?.length) out.w = line.words.map(word => ({ t: word.text, s: word.startMs, e: word.endMs }));
        return out;
    });
}

export class LyricManager {
    constructor({ cacheDir, getOffset = () => 0, log = console }) {
        this.cacheDir = cacheDir;
        this.getOffset = getOffset;
        this.log = log;
        this.revision = 0;
        this.status = '等待播放';
        this.manual = false;
        this.matching = false;
        this.doc = null;
        this.matchedKey = '';
        this.pendingTrack = null;
        this.queueToken = 0;
        try { fs.mkdirSync(cacheDir, { recursive: true }); } catch { /* ignore */ }
    }

    bump() {
        this.revision += 1;
    }

    cacheFile(track) {
        const hash = crypto.createHash('sha1').update(track.key || '').digest('hex');
        return path.join(this.cacheDir, hash + '.json');
    }

    readCache(track) {
        try {
            const raw = JSON.parse(fs.readFileSync(this.cacheFile(track), 'utf8'));
            if (!raw?.doc?.lines?.length) return null;
            return raw;
        } catch {
            return null;
        }
    }

    writeCache(track, candidate, doc) {
        try {
            fs.mkdirSync(this.cacheDir, { recursive: true });
            fs.writeFileSync(this.cacheFile(track), JSON.stringify({
                key: track.key,
                candidate,
                doc: { source: doc.source, title: doc.title, artist: doc.artist, lines: doc.lines },
                savedAt: Date.now(),
            }), 'utf8');
            this.pruneCache();
        } catch (error) {
            this.log.warn?.('[lyrics] 写缓存失败', error);
        }
    }

    pruneCache() {
        try {
            const files = fs.readdirSync(this.cacheDir).map(name => {
                const full = path.join(this.cacheDir, name);
                return { full, size: fs.statSync(full).size, mtime: fs.statSync(full).mtimeMs };
            });
            let total = files.reduce((sum, file) => sum + file.size, 0);
            if (total <= MAX_CACHE_BYTES) return;
            files.sort((a, b) => a.mtime - b.mtime);
            for (const file of files) {
                if (total <= MAX_CACHE_BYTES) break;
                fs.rmSync(file.full, { force: true });
                total -= file.size;
            }
        } catch { /* ignore */ }
    }

    cacheStats() {
        try {
            const names = fs.readdirSync(this.cacheDir);
            let bytes = 0;
            for (const name of names) {
                try { bytes += fs.statSync(path.join(this.cacheDir, name)).size; } catch { /* ignore */ }
            }
            return { size: bytes, count: names.length };
        } catch {
            return { size: 0, count: 0 };
        }
    }

    clearCache() {
        try {
            for (const name of fs.readdirSync(this.cacheDir)) {
                fs.rmSync(path.join(this.cacheDir, name), { force: true });
            }
        } catch { /* ignore */ }
        this.bump();
    }

    /** 当前曲目变化：换歌就重新匹配（同 key 不重复搜）。 */
    setTrack(track) {
        if (!track) {
            if (this.doc || this.status !== '等待播放') {
                this.doc = null;
                this.manual = false;
                this.matching = false;
                this.status = '等待播放';
                this.matchedKey = '';
                this.bump();
            }
            return;
        }
        if (track.key === this.matchedKey) return;
        this.matchedKey = track.key;
        this.manual = false;
        this.doc = null;
        this.matching = true;
        this.status = '匹配中…';
        this.bump();

        const token = ++this.queueToken;
        const run = async () => {
            const cached = this.readCache(track);
            if (cached) {
                if (token !== this.queueToken) return;
                this.applyDoc(cached.doc, false);
                return;
            }
            const query = (track.title + ' ' + track.artist).trim();
            const results = await this.searchAll(query, track.durationMs);
            if (token !== this.queueToken) return;
            const picked = await this.pickAndFetch(track, results, token);
            if (token !== this.queueToken) return;
            if (!picked) {
                this.doc = null;
                this.matching = false;
                this.manual = false;
                this.status = '未找到歌词';
                this.bump();
                return;
            }
            this.applyDoc(picked.doc, false);
            this.writeCache(track, picked.candidate, picked.doc);
        };
        run().catch(error => {
            this.log.warn?.('[lyrics] 自动匹配失败', error);
            if (token !== this.queueToken) return;
            this.matching = false;
            this.status = '未找到歌词';
            this.bump();
        });
    }

    applyDoc(doc, manual) {
        this.doc = doc;
        this.manual = manual;
        this.matching = false;
        this.status = doc?.source || '未找到歌词';
        this.bump();
    }

    async searchAll(query, durationMs) {
        const tasks = SOURCES.map(source => source.search(query, durationMs).catch(() => []));
        const lists = await Promise.all(tasks);
        const merged = [];
        for (const list of lists) {
            if (Array.isArray(list)) merged.push(...list);
        }
        return merged;
    }

    pickAndFetch(track, results, token) {
        const grouped = new Map();
        for (const candidate of results) {
            if (!candidate.title) continue;
            if (!grouped.has(candidate.source)) grouped.set(candidate.source, []);
            grouped.get(candidate.source).push(candidate);
        }
        const orderedSources = [
            ...SOURCE_ORDER.filter(source => grouped.has(source)),
            ...Array.from(grouped.keys()).filter(source => !SOURCE_ORDER.includes(source)),
        ];
        const scored = [];
        for (const source of orderedSources) {
            const list = grouped.get(source) ?? [];
            const entries = list
                .map(candidate => ({ candidate, match: matchScore(candidate, track) }))
                .filter(entry => entry.match.reliable)
                .sort((a, b) => b.match.score - a.match.score)
                .slice(0, 2);
            scored.push(...entries);
        }
        scored.sort((a, b) => b.match.score - a.match.score);
        const perfect = scored.filter(entry => entry.match.score >= 100);
        const ranked = perfect.length ? perfect : scored;
        if (!ranked.length) return null;
        const topScore = ranked[0].match.score;
        let best = null;
        let bestScore = -1;
        const fetchLimit = Math.min(ranked.length, 6);
        return (async () => {
            for (let index = 0; index < fetchLimit; index += 1) {
                if (token !== this.queueToken) return best;
                const { candidate, match } = ranked[index];
                const doc = await fetchCandidate(candidate).catch(() => null);
                if (!doc?.lines?.length || doc.lines.length < 2) continue;
                if (wordLevel(doc.lines) && (match.score >= 100 || match.score === topScore)) {
                    return { candidate, doc };
                }
                if (match.score > bestScore) {
                    best = { candidate, doc };
                    bestScore = match.score;
                }
            }
            return best;
        })();
    }

    docJson() {
        const stats = this.cacheStats();
        const lines = this.doc ? serializeLines(this.doc.lines) : [];
        return JSON.stringify({
            rev: this.revision,
            source: this.status,
            manual: this.manual,
            cacheSize: stats.size,
            cacheCount: stats.count,
            matching: this.matching,
            offset: this.getOffset(),
            wordLevel: wordLevel(this.doc?.lines),
            lines,
        });
    }

    /** 手动搜索：所有来源并发，返回原版匹配窗口的候选形状。 */
    async search(query) {
        const results = await this.searchAll(String(query || ''), 0);
        return results.filter(item => item.title).map(item => ({
            id: item.id,
            source: item.source,
            title: item.title,
            artist: item.artist,
            album: item.album,
            duration: item.durationMs,
            wordLevel: false,
        }));
    }

    candidateFromId(id) {
        const raw = String(id || '');
        if (raw.startsWith('netease:')) {
            return { id: raw, source: '网易云音乐', title: '', artist: '', album: '', durationMs: 0, extra: raw.split(':')[1] };
        }
        if (raw.startsWith('qq:')) {
            const mid = raw.split(':')[1] || '';
            return { id: raw, source: 'QQ 音乐', title: '', artist: '', album: '', durationMs: 0, extra: mid };
        }
        if (raw.startsWith('kugou:')) {
            return { id: raw, source: '酷狗音乐', title: '', artist: '', album: '', durationMs: 0, extra: raw.split(':')[1] };
        }
        if (raw.startsWith('lrclib:')) {
            return { id: raw, source: 'LRCLIB', title: '', artist: '', album: '', durationMs: 0, extra: raw.split(':')[1] };
        }
        return null;
    }

    async preview(id) {
        const candidate = this.candidateFromId(id);
        if (!candidate) return '';
        const doc = await fetchCandidate(candidate).catch(() => null);
        if (!doc?.lines?.length) return '';
        const lines = serializeLines(doc.lines);
        return JSON.stringify({
            rev: 0,
            source: doc.source,
            manual: false,
            matching: false,
            offset: this.getOffset(),
            wordLevel: wordLevel(doc.lines),
            lines,
        });
    }

    async apply(id, track) {
        const candidate = this.candidateFromId(id);
        if (!candidate) return;
        const doc = await fetchCandidate(candidate).catch(() => null);
        if (!doc?.lines?.length) {
            this.status = '该来源没有歌词';
            this.bump();
            return;
        }
        if (track) {
            const full = {
                ...candidate,
                title: track.title,
                artist: track.artist,
                album: track.album,
                durationMs: track.durationMs,
            };
            this.writeCache(track, full, doc);
        }
        this.applyDoc(doc, true);
    }

    clearManual(track) {
        this.manual = false;
        if (track) {
            try { fs.rmSync(this.cacheFile(track), { force: true }); } catch { /* ignore */ }
        }
        this.doc = null;
        this.status = '等待播放';
        this.matchedKey = '';
        this.bump();
        if (track) this.setTrack(track);
    }
}
