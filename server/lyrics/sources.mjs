// server/lyrics/sources.mjs
// 在线歌词源：网易云 / QQ / 酷狗 / LRCLIB，外加 AMLL 的逐字 TTML 兜底。
// 移植自 Folia-Lite 的 OnlineSources.kt；桌面端没有 CORS 限制，全部在这里发 HTTP。

import { decodeKrc, parseKrcText, parseLrc, parseTtml } from './parser.mjs';

const UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36';

export async function httpGet(url, headers = {}, timeoutMs = 12000) {
    try {
        const response = await fetch(url, {
            headers: { 'User-Agent': UA, Accept: '*/*', ...headers },
            signal: AbortSignal.timeout(timeoutMs),
        });
        if (!response.ok) return null;
        return await response.text();
    } catch {
        return null;
    }
}

const enc = value => encodeURIComponent(value);

// ---- 匹配打分（移植 matchScore.ts / LyricRepo.kt） ----

const versionMarker = /(instrumental|inst|off\s*vocal|karaoke|remix|mix|version|ver\.?|cover|live|edit|arrange|伴奏|カラオケ|インスト|リミックス|remaster)/i;

const titleForMatch = value => String(value ?? '')
    .replace(/[（(\[【]\s*(feat|featuring|ft)\.?\s+[^）)\]】]+[）)\]】]/gi, '')
    .replace(/\b(feat|featuring|ft)\.?\s+.+$/i, '')
    .replace(/[（(\[【]([^）)\]】]+)[）)\]】]/g, match => (versionMarker.test(match.slice(1, -1)) ? match : ''));

const normalize = value => String(value ?? '').toLowerCase().replace(/[\p{P}\p{S}\s]+/gu, '');

function titleSimilarity(a, b) {
    const n1 = normalize(titleForMatch(a));
    const n2 = normalize(titleForMatch(b));
    if (!n1 || !n2) return 0;
    if (n1 === n2) return 1;
    if (n1.includes(n2) || n2.includes(n1)) {
        return Math.min(n1.length, n2.length) / Math.max(n1.length, n2.length);
    }
    const set1 = new Set(n1);
    const set2 = new Set(n2);
    let common = 0;
    for (const item of set1) if (set2.has(item)) common += 1;
    const union = new Set([...set1, ...set2]).size;
    return union === 0 ? 0 : common / union;
}

function artistSimilarity(target, search) {
    const split = value => String(value ?? '')
        .split(/[,&、/]|feat\.?|ft\.?|featuring|和/i)
        .map(normalize)
        .filter(Boolean);
    const targetArtists = split(target);
    const searchArtists = split(search);
    if (!targetArtists.length || !searchArtists.length) return titleSimilarity(target, search);
    let matchCount = 0;
    for (const a1 of targetArtists) {
        if (searchArtists.some(a2 => a1 === a2 || (a1.length >= 3 && a2.includes(a1)) || (a2.length >= 3 && a1.includes(a2)))) {
            matchCount += 1;
        }
    }
    const tokenSim = matchCount / Math.max(targetArtists.length, searchArtists.length);
    const a1 = targetArtists[0];
    const a2 = searchArtists[0];
    const mainMatched = a1 === a2 || (a1.length >= 3 && a2.includes(a1)) || (a2.length >= 3 && a1.includes(a2));
    const mainBonus = mainMatched ? Math.max(tokenSim, 0.7) : tokenSim;
    return Math.max(mainBonus, titleSimilarity(target, search));
}

function durationMultiplier(targetMs, searchMs) {
    if (!targetMs || !searchMs) return 0.9;
    const diff = Math.abs(targetMs - searchMs);
    if (diff <= 1000) return 1;
    if (diff <= 3000) return 0.95;
    if (diff <= 5000) return 0.75;
    if (diff <= 10000) return 0.35;
    return 0.1;
}

export function matchScore(candidate, track) {
    const isQishui = candidate.source === '汽水音乐';
    const normalizedTrackTitle = normalize(titleForMatch(track.title));
    const normalizedCandidateTitle = normalize(titleForMatch(candidate.title));
    const qishuiTitleContained = isQishui && normalizedCandidateTitle && normalizedTrackTitle.includes(normalizedCandidateTitle);
    const rawTitleSim = titleSimilarity(track.title, candidate.title);
    const titleSim = qishuiTitleContained ? Math.max(rawTitleSim, 0.85) : rawTitleSim;
    const artistSim = track.artist ? artistSimilarity(track.artist, candidate.artist) : 1;
    const hasTargetAlbum = Boolean(track.album);
    const hasSearchAlbum = Boolean(candidate.album);
    const albumSim = hasTargetAlbum && hasSearchAlbum ? titleSimilarity(track.album, candidate.album) : null;
    const albumScore = albumSim !== null ? albumSim * 30 : (!hasTargetAlbum ? 30 : 0);
    const titleMatched = titleSim >= (isQishui ? 0.35 : 0.65);
    const artistMatched = !track.artist || artistSim >= 0.5;
    const albumMatched = !hasTargetAlbum ? null : (!hasSearchAlbum ? null : albumSim >= 0.65);
    const identityReliable = artistMatched || albumMatched === true;
    let identity = titleSim * 45 + artistSim * 25 + albumScore;
    if (isQishui && titleMatched && artistMatched) identity = Math.max(identity, 95);
    if (!titleMatched || !identityReliable) identity = Math.min(identity, 74);
    const multiplier = isQishui ? Math.max(0.85, durationMultiplier(track.durationMs, candidate.durationMs))
        : durationMultiplier(track.durationMs, candidate.durationMs);
    const score = Math.max(0, Math.min(100, Math.round(identity * multiplier)));
    const qishuiRelaxed = isQishui && candidate.title && (qishuiTitleContained || titleMatched || artistMatched);
    return { score, reliable: (titleMatched && identityReliable && score >= 75) || qishuiRelaxed };
}

function searchScore(candidate, query, durationMs) {
    const needle = String(query ?? '').toLowerCase().replace(/\s/g, '');
    const hay = (candidate.title + candidate.artist).toLowerCase().replace(/\s/g, '');
    let score = 0;
    if (needle && hay.includes(needle)) score -= 50;
    if (candidate.title && needle.includes(candidate.title.toLowerCase().replace(/\s/g, ''))) score -= 30;
    if (durationMs > 0 && candidate.durationMs > 0) {
        score += Math.floor(Math.abs(durationMs - candidate.durationMs) / 1000);
    }
    return score;
}

const sortBySearchScore = (list, query, durationMs) =>
    list.sort((a, b) => searchScore(a, query, durationMs) - searchScore(b, query, durationMs));

// ---- 网易云 ----

const neteaseHeaders = { Referer: 'https://music.163.com/' };

async function neteaseSearch(query, durationMs) {
    const text = await httpGet('https://music.163.com/api/search/get/web?s=' + enc(query) + '&type=1&limit=15&offset=0', neteaseHeaders);
    if (!text) return [];
    let json;
    try { json = JSON.parse(text); } catch { return []; }
    const songs = json?.result?.songs;
    if (!Array.isArray(songs)) return [];
    const out = [];
    for (const song of songs) {
        const id = Number(song?.id) || 0;
        if (id <= 0) continue;
        const artists = Array.isArray(song.artists) ? song.artists.map(item => item?.name).filter(Boolean).join('/') : '';
        out.push({
            id: 'netease:' + id,
            source: '网易云音乐',
            title: song.name ?? '',
            artist: artists,
            album: song.album?.name ?? '',
            durationMs: Number(song.duration) || 0,
            extra: String(id),
        });
    }
    return sortBySearchScore(out, query, durationMs);
}

async function neteaseFetch(candidate) {
    const songId = candidate.extra || candidate.id.split(':')[1];
    const text = await httpGet('https://music.163.com/api/song/lyric?id=' + songId + '&lv=-1&kv=-1&tv=-1&rv=-1', neteaseHeaders);
    if (!text) return null;
    let json;
    try { json = JSON.parse(text); } catch { return null; }
    const lrc = json?.lrc?.lyric ?? '';
    const klyric = json?.klyric?.lyric ?? '';
    const trans = json?.tlyric?.lyric ?? '';
    const roman = json?.romalrc?.lyric ?? '';
    let lines = [];
    if (klyric.includes('<')) {
        const krcLines = parseKrcText(klyric);
        if (krcLines && krcLines.some(line => line.words.length > 1)) {
            lines = withSides(krcLines, trans, roman);
        }
    }
    if (!lines.length && klyric.trim()) lines = parseLrc(klyric);
    if (!lines.some(line => line.words.length > 1) && lrc.trim()) {
        lines = parseLrc(lrc, trans, roman);
    } else if (lines.length) {
        lines = withSides(lines, trans, roman);
    }
    if (!lines.length) return null;
    return doc('网易云音乐', candidate, lines);
}

// ---- QQ 音乐 ----

const qqHeaders = { Referer: 'https://y.qq.com/' };

async function qqSearch(query, durationMs) {
    const smart = await qqSmartbox(query);
    if (smart.length) return sortBySearchScore(smart, query, durationMs);
    const text = await httpGet('https://c.y.qq.com/soso/fcgi-bin/client_search_cp?format=json&n=15&p=1&w=' + enc(query) + '&new_json=1&cr=1&catZhida=0&t=0&flag_qc=0&aggr=1&lossless=0&inCharset=utf8&outCharset=utf-8&platform=yqq.json', qqHeaders);
    if (!text) return [];
    let json;
    try { json = JSON.parse(text); } catch { return []; }
    const list = json?.data?.song?.list;
    if (!Array.isArray(list)) return [];
    const out = [];
    for (const song of list) {
        const mid = song?.mid || song?.songmid || '';
        if (!mid) continue;
        out.push({
            id: 'qq:' + mid,
            source: 'QQ 音乐',
            title: song.name || song.title || '',
            artist: Array.isArray(song.singer) ? song.singer.map(item => item?.name).filter(Boolean).join('/') : '',
            album: song.album?.name ?? '',
            durationMs: (Number(song.interval) || 0) * 1000,
            extra: mid + '|' + (song.id ?? ''),
        });
    }
    return sortBySearchScore(out, query, durationMs);
}

async function qqSmartbox(query) {
    const text = await httpGet('https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key=' + enc(query) + '&format=json&inCharset=utf8&outCharset=utf-8', qqHeaders);
    if (!text) return [];
    let json;
    try { json = JSON.parse(text); } catch { return []; }
    const list = json?.data?.song?.itemlist;
    if (!Array.isArray(list)) return [];
    return list.filter(song => song?.mid).map(song => ({
        id: 'qq:' + song.mid,
        source: 'QQ 音乐',
        title: song.name ?? '',
        artist: song.singer ?? '',
        album: '',
        durationMs: 0,
        extra: song.mid + '|' + (song.id ?? ''),
    }));
}

async function qqFetch(candidate) {
    const mid = (candidate.extra || '').split('|')[0] || candidate.id.split(':')[1];
    const text = await httpGet('https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=' + mid + '&format=json&nobase64=1&g_tk=5381', {
        ...qqHeaders,
        Host: 'c.y.qq.com',
        Referer: 'https://y.qq.com/portal/player.html',
    });
    if (!text) return null;
    let json;
    try { json = JSON.parse(text.trim().replace(/^callback\(/, '').replace(/\)$/, '')); } catch { return null; }
    const lyric = json?.lyric ?? '';
    const trans = json?.trans ?? '';
    if (!lyric.trim()) return null;
    const lines = parseLrc(lyric, trans);
    if (!lines.length) return null;
    return doc('QQ 音乐', candidate, lines);
}

// ---- 酷狗 ----

async function kugouSearch(query, durationMs) {
    const text = await httpGet('http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword=' + enc(query) + '&page=1&pagesize=15&showtype=1');
    if (!text) return [];
    let json;
    try { json = JSON.parse(text); } catch { return []; }
    const info = json?.data?.info;
    if (!Array.isArray(info)) return [];
    const out = [];
    for (const song of info) {
        const hash = song?.hash || '';
        if (!hash) continue;
        out.push({
            id: 'kugou:' + hash,
            source: '酷狗音乐',
            title: song.songname ?? '',
            artist: song.singername ?? '',
            album: song.album_name ?? '',
            durationMs: (Number(song.duration) || 0) * 1000,
            extra: hash,
        });
    }
    return sortBySearchScore(out, query, durationMs);
}

async function kugouFetch(candidate) {
    const hash = candidate.extra || candidate.id.split(':')[1];
    const keyword = enc((candidate.title + ' ' + candidate.artist).trim());
    const durationSec = candidate.durationMs > 0 ? Math.floor(candidate.durationMs / 1000) : 0;
    const searchText = await httpGet('http://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword=' + keyword + '&duration=' + durationSec + '&hash=' + hash);
    if (!searchText) return null;
    let searchJson;
    try { searchJson = JSON.parse(searchText); } catch { return null; }
    const first = Array.isArray(searchJson?.candidates) ? searchJson.candidates[0] : null;
    if (!first?.id || !first?.accesskey) return null;
    const download = await httpGet('http://lyrics.kugou.com/download?ver=1&client=pc&id=' + first.id + '&accesskey=' + first.accesskey + '&fmt=krc&charset=utf8');
    if (download) {
        try {
            const json = JSON.parse(download);
            if (json?.content) {
                const krc = decodeKrc(json.content);
                if (krc?.length) return doc('酷狗音乐', candidate, krc);
            }
        } catch { /* 退回 LRC */ }
    }
    const lrcText = await httpGet('http://lyrics.kugou.com/download?ver=1&client=pc&id=' + first.id + '&accesskey=' + first.accesskey + '&fmt=lrc&charset=utf8');
    if (!lrcText) return null;
    try {
        const json = JSON.parse(lrcText);
        const lines = parseLrc(Buffer.from(json?.content ?? '', 'base64').toString('utf8'));
        if (lines.length) return doc('酷狗音乐', candidate, lines);
    } catch { /* ignore */ }
    return null;
}

// ---- LRCLIB ----

async function lrclibSearch(query, durationMs) {
    if (!query.trim()) return [];
    const text = await httpGet('https://lrclib.net/api/search?q=' + enc(query), { 'User-Agent': 'Folia-Lite-Win/0.1.0' });
    if (!text) return [];
    let array;
    try { array = JSON.parse(text); } catch { return []; }
    if (!Array.isArray(array)) return [];
    const out = [];
    for (const item of array) {
        const id = Number(item?.id) || 0;
        if (id <= 0) continue;
        const duration = Math.round((Number(item.duration) || 0) * 1000);
        if (durationMs > 0 && duration > 0 && Math.abs(duration - durationMs) > 45000) continue;
        out.push({
            id: 'lrclib:' + id,
            source: 'LRCLIB',
            title: item.trackName ?? '',
            artist: item.artistName ?? '',
            album: item.albumName ?? '',
            durationMs: duration,
            extra: String(id),
        });
    }
    return sortBySearchScore(out, query, durationMs);
}

async function lrclibFetch(candidate) {
    const id = candidate.extra || candidate.id.split(':')[1];
    const text = await httpGet('https://lrclib.net/api/get/' + id, { 'User-Agent': 'Folia-Lite-Win/0.1.0' });
    if (!text) return null;
    let json;
    try { json = JSON.parse(text); } catch { return null; }
    const lrc = json?.syncedLyrics;
    if (!lrc) return null;
    const lines = parseLrc(lrc);
    if (lines.length < 2) return null;
    return doc('LRCLIB', candidate, lines);
}

// ---- AMLL（逐字兜底） ----

async function amllFetch(candidate) {
    const idPart = (candidate.extra || '').split('|')[0];
    const numericPart = (candidate.extra || '').split('|')[1] ?? '';
    let query = '';
    if (candidate.id.startsWith('netease:')) {
        query = 'ncmMusicId=' + enc(candidate.id.split(':')[1]);
    } else if (candidate.id.startsWith('qq:')) {
        query = 'qqMusicId=' + enc(numericPart || idPart);
    } else {
        return null;
    }
    const text = await httpGet('https://api.amll.dev/v1/lyrics/get?' + query, {}, 8000);
    if (!text) return null;
    let json;
    try { json = JSON.parse(text); } catch { return null; }
    if (Number(json?.status) !== 200) return null;
    const lyrics = json?.data?.lyrics ?? '';
    if (!lyrics.includes('<tt')) return null;
    const lines = parseTtml(lyrics);
    if (!lines.length) return null;
    return doc('AMLL DB', candidate, lines);
}

function withSides(lines, trans, roman) {
    if (!trans && !roman) return lines;
    const t = parseLrc(trans);
    const r = parseLrc(roman);
    return lines.map(line => ({
        ...line,
        translation: t.find(item => Math.abs(item.startMs - line.startMs) < 350)?.text ?? null,
        romanization: r.find(item => Math.abs(item.startMs - line.startMs) < 350)?.text ?? null,
    }));
}

const doc = (source, candidate, lines) => ({
    source,
    title: candidate.title,
    artist: candidate.artist,
    lines,
});

export const SOURCES = [
    { id: 'netease', label: '网易云音乐', search: neteaseSearch, fetch: neteaseFetch },
    { id: 'qq', label: 'QQ 音乐', search: qqSearch, fetch: qqFetch },
    { id: 'kugou', label: '酷狗音乐', search: kugouSearch, fetch: kugouFetch },
    { id: 'lrclib', label: 'LRCLIB', search: lrclibSearch, fetch: lrclibFetch },
];

export async function fetchCandidate(candidate) {
    const source = SOURCES.find(item => candidate.id.startsWith(item.id + ':'));
    const primary = source ? await source.fetch(candidate).catch(() => null) : null;
    if (primary?.lines?.some(line => line.words.length > 1)) return primary;
    const amll = await amllFetch(candidate).catch(() => null);
    if (amll?.lines?.length) return amll;
    return primary;
}
