// server/lyrics/parser.mjs
// 歌词解析：LRC / 逐字 LRC / KRC / YRC / QRC / TTML。移植自 Folia-Lite 的 LyricParser.kt + CipherLyric.kt，
// 保持逐字时间与翻译/音译的合并规则一致，WebView 只拿解析好的行。

import zlib from 'node:zlib';

const TIME_TAG = /\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]/g;
const WORD_TAG = /<(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?>/g;

export const toMs = (minute, second, fraction) => {
    const m = Number(minute) || 0;
    const s = Number(second) || 0;
    const frac = fraction ?? '0';
    const millis = frac.length === 1 ? Number(frac) * 100
        : frac.length === 2 ? Number(frac) * 10
            : Number((frac + '000').slice(0, 3));
    return m * 60000 + s * 1000 + (millis || 0);
};

export function decodeEntities(text) {
    let out = String(text)
        .replace(/&quot;/g, '"')
        .replace(/&apos;/g, "'")
        .replace(/&#39;/g, "'")
        .replace(/&#x27;/gi, "'")
        .replace(/&nbsp;/g, ' ');
    out = out.replace(/&#(\d+);/g, (match, code) => {
        const value = Number(code);
        return Number.isFinite(value) ? String.fromCodePoint(value) : match;
    });
    out = out.replace(/&#x([0-9a-fA-F]+);/g, (match, code) => {
        const value = parseInt(code, 16);
        return Number.isFinite(value) ? String.fromCodePoint(value) : match;
    });
    return out.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&');
}

/** 从一行里找出所有 [mm:ss.xx] 时间标签和正文起点。 */
function parseTags(line) {
    TIME_TAG.lastIndex = 0;
    const stamps = [];
    let lastEnd = 0;
    let match;
    while ((match = TIME_TAG.exec(line)) !== null) {
        stamps.push(toMs(match[1], match[2], match[3]));
        lastEnd = match.index + match[0].length;
    }
    return { stamps, contentStart: lastEnd };
}

/** LRC 的逐字标记 <mm:ss.xx>；正文里没有标记时返回空数组。 */
export function parseWords(content) {
    if (!content.includes('<')) return [];
    WORD_TAG.lastIndex = 0;
    const tags = [];
    let match;
    while ((match = WORD_TAG.exec(content)) !== null) {
        tags.push({ time: toMs(match[1], match[2], match[3]), start: match.index, end: match.index + match[0].length });
    }
    if (tags.length === 0) return [];
    const words = [];
    for (let index = 0; index < tags.length; index += 1) {
        const tag = tags[index];
        const textEnd = index + 1 < tags.length ? tags[index + 1].start : content.length;
        if (tag.end > textEnd) continue;
        const text = content.slice(tag.end, textEnd);
        if (!text) continue;
        const end = index + 1 < tags.length ? tags[index + 1].time : tag.time + 2000;
        words.push({ text, startMs: tag.time, endMs: Math.max(tag.time + 60, end) });
    }
    return words;
}

const stripWordTags = content => content.replace(/<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>/g, '');

function parseSideLines(raw, into) {
    if (!raw) return;
    for (const sourceLine of String(raw).split(/\r?\n/)) {
        const match = /\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]/.exec(sourceLine);
        if (!match) continue;
        const time = toMs(match[1], match[2], match[3]);
        const text = decodeEntities(sourceLine.slice(match.index + match[0].length).trim());
        if (text) into.set(time, text);
    }
}

export function parseLrc(raw, translation = '', romanization = '') {
    const pending = [];
    const translations = new Map();
    const romans = new Map();
    for (const sourceLine of String(raw ?? '').split(/\r?\n/)) {
        const line = sourceLine.trim();
        if (!line) continue;
        const { stamps, contentStart } = parseTags(line);
        if (stamps.length === 0) continue;
        const content = decodeEntities(line.slice(contentStart).trim());
        if (!content) continue;
        const words = parseWords(content);
        const plain = words.length === 0 ? stripWordTags(content) : words.map(word => word.text).join('');
        if (!plain.trim()) continue;
        for (const stamp of stamps) pending.push({ timeMs: stamp, text: plain, words });
    }
    parseSideLines(translation, translations);
    parseSideLines(romanization, romans);

    const merged = [];
    const seen = new Set();
    for (const entry of pending) {
        if (seen.has(entry.timeMs)) continue;
        seen.add(entry.timeMs);
        merged.push(entry);
    }
    merged.sort((a, b) => a.timeMs - b.timeMs);

    return merged.map((entry, index) => {
        const next = index + 1 < merged.length
            ? merged[index + 1].timeMs
            : entry.timeMs + Math.max(4000, (entry.words[entry.words.length - 1]?.endMs ?? 0) - entry.timeMs || 4000);
        const words = entry.words.map((word, wordIndex) => {
            const end = wordIndex + 1 < entry.words.length ? entry.words[wordIndex + 1].startMs : next;
            return { ...word, endMs: Math.max(word.startMs + 60, end) };
        });
        const lastWordEnd = words.length ? words[words.length - 1].endMs : next;
        return {
            text: entry.text,
            startMs: entry.timeMs,
            endMs: Math.max(entry.timeMs + 300, lastWordEnd),
            translation: translations.get(entry.timeMs) || null,
            romanization: romans.get(entry.timeMs) || null,
            words,
        };
    });
}

function parseWordTimed(raw, tagOpen, relative) {
    if (!raw || !String(raw).trim()) return [];
    const linePattern = /^\[(\d+),(\d+)](.*)$/;
    const tagPattern = tagOpen === '(' ? /\((\d+),(\d+)(?:,\d+)?\)/g : /<(\d+),(\d+)(?:,\d+)?>/g;
    const lines = [];
    for (const sourceLine of String(raw).replace(/\uFEFF/g, '').split(/\r?\n/)) {
        const line = sourceLine.trim();
        const head = linePattern.exec(line);
        if (!head) continue;
        const lineStart = Number(head[1]) || 0;
        const lineDuration = Number(head[2]) || 0;
        const body = head[3];
        tagPattern.lastIndex = 0;
        const tags = [];
        let match;
        while ((match = tagPattern.exec(body)) !== null) {
            tags.push({ start: match.index, end: match.index + match[0].length, offset: Number(match[1]) || 0, duration: Number(match[2]) || 0 });
        }
        if (tags.length === 0) continue;
        const words = [];
        let fullText = '';
        for (let index = 0; index < tags.length; index += 1) {
            const tag = tags[index];
            const textEnd = index + 1 < tags.length ? tags[index + 1].start : body.length;
            if (tag.end > textEnd) continue;
            const text = body.slice(tag.end, textEnd);
            if (!text) continue;
            const decoded = decodeEntities(text);
            const start = relative ? lineStart + tag.offset : tag.offset;
            words.push({ text: decoded, startMs: start, endMs: start + Math.max(tag.duration, 60) });
            fullText += decoded;
        }
        if (words.length === 0 || !fullText.trim()) continue;
        const end = lineStart + Math.max(lineDuration, (words[words.length - 1].endMs - lineStart), 500);
        lines.push({ text: fullText.trim(), startMs: lineStart, endMs: end, translation: null, romanization: null, words });
    }
    if (lines.length === 0) return [];
    return normalize(lines);
}

export const parseYrc = (raw, translation = '', romanization = '') =>
    withSides(parseWordTimed(raw, '(', false), translation, romanization);

export const parseQrc = (raw, translation = '', romanization = '') =>
    withSides(parseWordTimed(raw, '(', false), translation, romanization);

export const parseKrc = (raw, translation = '', romanization = '') =>
    withSides(parseWordTimed(raw, '<', true), translation, romanization);

function withSides(lines, translation, romanization) {
    if (!translation && !romanization) return lines;
    const t = parseLrc(translation);
    const r = parseLrc(romanization);
    return lines.map(line => ({
        ...line,
        translation: t.find(item => Math.abs(item.startMs - line.startMs) < 1000)?.text ?? null,
        romanization: r.find(item => Math.abs(item.startMs - line.startMs) < 1000)?.text ?? null,
    }));
}

export function normalize(lines) {
    const sorted = lines.filter(line => line.text && line.text.trim()).sort((a, b) => a.startMs - b.startMs);
    return sorted.map((line, index) => {
        const next = index + 1 < sorted.length ? sorted[index + 1].startMs : null;
        const end = next !== null && next > line.startMs ? next : Math.max(line.endMs, line.startMs + 3200);
        return { ...line, endMs: Math.max(line.startMs + 200, end) };
    });
}

/** AMLL 的 TTML：只取 <p begin end> 与其中的 <span begin end>。 */
export function parseTtml(raw) {
    const lines = [];
    const pPattern = /<p\b([^>]*)>([\s\S]*?)<\/p>/g;
    const spanPattern = /<span\b([^>]*)>([\s\S]*?)<\/span>/g;
    const translationPattern = /<span\b[^>]*(?:ttm:)?role\s*=\s*["']x-translation["'][^>]*>([\s\S]*?)<\/span>/g;
    const romanPattern = /<span\b[^>]*(?:ttm:)?role\s*=\s*["']x-roman(?:ization)?["'][^>]*>([\s\S]*?)<\/span>/g;
    const roleSpanPattern = /<span\b[^>]*(?:ttm:)?role\s*=\s*["'][^"']+["'][^>]*>[\s\S]*?<\/span>/g;
    const attr = (attrs, name) => {
        const match = new RegExp(name + '\\s*=\\s*"([^"]*)"').exec(attrs);
        return match ? match[1] : null;
    };
    const clean = (text, trim = true) => {
        const cleaned = decodeEntities(String(text).replace(/<[^>]+>/g, ''));
        return trim ? cleaned.trim() : cleaned;
    };
    let match;
    while ((match = pPattern.exec(raw)) !== null) {
        const attrs = match[1];
        const begin = ttmlTime(attr(attrs, 'begin'));
        if (begin === null) continue;
        const end = ttmlTime(attr(attrs, 'end')) ?? begin + 3000;
        const fullBody = match[2];
        translationPattern.lastIndex = 0;
        romanPattern.lastIndex = 0;
        const translation = translationPattern.exec(fullBody)?.[1];
        const romanization = romanPattern.exec(fullBody)?.[1];
        const body = fullBody.replace(roleSpanPattern, '');
        const words = [];
        spanPattern.lastIndex = 0;
        let span;
        while ((span = spanPattern.exec(body)) !== null) {
            const spanAttrs = span[1];
            if (spanAttrs.includes('x-translation') || spanAttrs.includes('x-roman')) continue;
            const spanBegin = ttmlTime(attr(spanAttrs, 'begin')) ?? begin;
            const spanEnd = ttmlTime(attr(spanAttrs, 'end')) ?? spanBegin + 200;
            const text = clean(span[2], false);
            if (text) words.push({ text, startMs: spanBegin, endMs: spanEnd });
        }
        const text = clean(body) || words.map(word => word.text).join('').trim();
        if (!text) continue;
        lines.push({
            text,
            startMs: begin,
            endMs: Math.max(end, begin + 200),
            translation: translation ? clean(translation) || null : null,
            romanization: romanization ? clean(romanization) || null : null,
            words,
        });
    }
    return normalize(lines);
}

function ttmlTime(value) {
    if (!value) return null;
    const trimmed = String(value).trim();
    if (trimmed.endsWith('ms')) return Number(trimmed.slice(0, -2)) || null;
    if (trimmed.endsWith('s')) return Math.round((Number(trimmed.slice(0, -1)) || 0) * 1000);
    const parts = trimmed.split(':');
    if (parts.length === 3) {
        return Math.round((Number(parts[0]) * 3600 + Number(parts[1]) * 60 + Number(parts[2])) * 1000);
    }
    if (parts.length === 2) {
        return Math.round((Number(parts[0]) * 60 + Number(parts[1])) * 1000);
    }
    const value2 = Number(trimmed);
    return Number.isFinite(value2) ? Math.round(value2 * 1000) : null;
}

// ---- KRC ----

const KRC_KEY = Buffer.from([0x40, 0x47, 0x61, 0x77, 0x5E, 0x32, 0x74, 0x47, 0x51, 0x36, 0x31, 0x2D, 0xCE, 0xD2, 0x6E, 0x69]);

export function decodeKrc(base64) {
    const raw = String(base64 ?? '').trim();
    if (!raw) return null;
    let bytes;
    try {
        bytes = Buffer.from(raw, 'base64');
    } catch {
        return null;
    }
    const payload = bytes.length > 4 && bytes.subarray(0, 4).toString('latin1') === 'krc1' ? bytes.subarray(4) : bytes;
    const plain = Buffer.alloc(payload.length);
    for (let index = 0; index < payload.length; index += 1) {
        plain[index] = payload[index] ^ KRC_KEY[index % KRC_KEY.length];
    }
    let inflated;
    try {
        inflated = zlib.inflateSync(plain);
    } catch {
        return null;
    }
    return parseKrcText(inflated.toString('utf8'));
}

function parseKrcLanguage(text) {
    const match = /\[language:([^\]]*)]/.exec(text);
    if (!match) return { translations: [], romanizations: [] };
    try {
        const json = JSON.parse(Buffer.from(match[1], 'base64').toString('utf8'));
        const content = Array.isArray(json.content) ? json.content : [];
        const translations = [];
        const romanizations = [];
        for (const track of content) {
            const target = track.type === 1 ? translations : track.type === 0 ? romanizations : null;
            if (!target) continue;
            const rows = Array.isArray(track.lyricContent) ? track.lyricContent : [];
            for (const parts of rows) {
                if (!Array.isArray(parts)) continue;
                target.push(parts.map(part => String(part ?? '')).join(''));
            }
        }
        return { translations, romanizations };
    } catch {
        return { translations: [], romanizations: [] };
    }
}

export function parseKrcText(text) {
    if (!text.includes('[')) return null;
    const lines = [];
    const sides = parseKrcLanguage(text);
    const linePattern = /\[(\d+),(\d+)]/;
    for (const line of String(text).split(/\r?\n/)) {
        if (/^krc1|^\[id:|^\[ar:|^\[ti:|^\[al:|^\[by:|^\[offset:|^\[hash:/.test(line)) continue;
        const head = linePattern.exec(line);
        if (!head) continue;
        const start = Number(head[1]) || 0;
        const duration = Number(head[2]) || 0;
        const body = line.slice(head.index + head[0].length);
        const plain = body.replace(/<[^>]*>/g, '');
        if (!plain.trim()) continue;
        const words = [];
        const wordPattern = /<(\d+),(\d+),\d+>/g;
        const matches = [];
        let match;
        while ((match = wordPattern.exec(body)) !== null) {
            matches.push({ start: match.index, end: match.index + match[0].length, offset: Number(match[1]) || 0, duration: Number(match[2]) || 0 });
        }
        for (let index = 0; index < matches.length; index += 1) {
            const item = matches[index];
            const wordStart = item.offset + start;
            const endIndex = index + 1 < matches.length ? matches[index + 1].start : body.length;
            const wordText = body.slice(item.end, endIndex);
            if (wordText.trim()) {
                words.push({ text: wordText, startMs: wordStart, endMs: wordStart + Math.max(item.duration, 60) });
            }
        }
        lines.push({
            text: plain.trim(),
            startMs: start,
            endMs: start + Math.max(duration, 500),
            translation: sides.translations[lines.length] || null,
            romanization: sides.romanizations[lines.length] || null,
            words,
        });
    }
    return lines.length ? normalize(lines) : null;
}
