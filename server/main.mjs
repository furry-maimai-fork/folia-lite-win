// server/main.mjs
// Folia-Lite 的 Windows 宿主服务：本地静态站 + window.FoliaNative 桥 + SSE 状态推送。
// WebView2 只负责开窗口，所有逻辑都在这里（Node），所以同一个服务也能直接用浏览器验证。

import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { DIRS, ensureDirs, APP_VERSION } from './paths.mjs';
import { LiteApp } from './app.mjs';
import { mimeOf } from './assets.mjs';

const args = process.argv.slice(2);
const argValue = name => {
    const index = args.indexOf(name);
    return index >= 0 ? args[index + 1] : undefined;
};
const DEMO = args.includes('--demo');
const PORT = Number(argValue('--port') || process.env.FOLIA_PORT || 0);
const DIST = path.resolve(argValue('--dist') || path.join(path.dirname(fileURLToPathSafe()), '..', 'webdist'));

function fileURLToPathSafe() {
    return new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1');
}

ensureDirs();

const app = new LiteApp({ demo: DEMO });
app.start();

const TOKEN = crypto.randomBytes(18).toString('hex');
const clients = new Set();
let lastPatch = {};

app.evalSink = code => {
    for (const client of clients) {
        client.write('event: eval\ndata: ' + JSON.stringify({ eval: code }) + '\n\n');
    }
};

const STATIC_MIME = {
    '.html': 'text/html; charset=utf-8',
    '.js': 'text/javascript; charset=utf-8',
    '.mjs': 'text/javascript; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
    '.svg': 'image/svg+xml',
    '.png': 'image/png',
    '.jpg': 'image/jpeg',
    '.jpeg': 'image/jpeg',
    '.webp': 'image/webp',
    '.gif': 'image/gif',
    '.woff': 'font/woff',
    '.woff2': 'font/woff2',
    '.ttf': 'font/ttf',
    '.bin': 'application/octet-stream',
    '.wasm': 'application/wasm',
    '.txt': 'text/plain; charset=utf-8',
    '.map': 'application/json; charset=utf-8',
};

const cookies = request => {
    const header = request.headers.cookie || '';
    const out = {};
    for (const part of header.split(';')) {
        const index = part.indexOf('=');
        if (index < 0) continue;
        out[part.slice(0, index).trim()] = decodeURIComponent(part.slice(index + 1).trim());
    }
    return out;
};

const authorized = request => cookies(request).lite_token === TOKEN;

const sendJson = (response, value, status = 200) => {
    const body = typeof value === 'string' ? value : JSON.stringify(value);
    response.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
    response.end(body);
};

const readBody = request => new Promise(resolve => {
    let body = '';
    request.on('data', chunk => { body += chunk; });
    request.on('end', () => resolve(body));
});

function serveFile(response, file, mime, cache = false) {
    fs.readFile(file, (error, data) => {
        if (error) {
            response.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
            response.end('not found');
            return;
        }
        response.writeHead(200, {
            'Content-Type': mime || mimeOf(file),
            'Cache-Control': cache ? 'public, max-age=31536000, immutable' : 'no-cache',
            'Access-Control-Allow-Origin': '*',
        });
        response.end(data);
    });
}

function safeJoin(root, relative) {
    const clean = decodeURIComponent(String(relative || '')).replace(/^\/+/, '');
    const full = path.resolve(root, clean);
    const base = path.resolve(root);
    if (full !== base && !full.startsWith(base + path.sep)) return null;
    return full;
}

function renderIndex() {
    const indexFile = path.join(DIST, 'index.html');
    let html = '';
    try { html = fs.readFileSync(indexFile, 'utf8'); } catch {
        return '<!doctype html><meta charset="utf-8"><body style="font:16px sans-serif;padding:40px">webdist 不存在，先跑 npm run build（见 README）。</body>';
    }
    const snapshot = JSON.stringify(app.snapshot()).replace(/</g, '\\u003c');
    const injection = '<script>window.__LITE_INIT=' + snapshot + ';</script>'
        + '<script src="/__lite/shim.js"></script>';
    const anchor = html.indexOf('<script');
    if (anchor < 0) return html.replace('</head>', injection + '</head>');
    return html.slice(0, anchor) + injection + html.slice(anchor);
}

const server = http.createServer(async (request, response) => {
    const url = new URL(request.url || '/', 'http://127.0.0.1');
    const pathname = decodeURIComponent(url.pathname);

    if (pathname === '/' || pathname === '/index.html') {
        const html = renderIndex();
        response.writeHead(200, {
            'Content-Type': 'text/html; charset=utf-8',
            'Cache-Control': 'no-store',
            'Set-Cookie': 'lite_token=' + TOKEN + '; Path=/; SameSite=Lax',
        });
        response.end(html);
        return;
    }

    if (pathname === '/__lite/shim.js') {
        serveFile(response, path.join(path.dirname(fileURLToPathSafe()), 'shim.js'), 'text/javascript; charset=utf-8');
        return;
    }

    if (pathname === '/__lite/snapshot') {
        if (!authorized(request)) { sendJson(response, { error: 'unauthorized' }, 401); return; }
        sendJson(response, app.snapshot());
        return;
    }

    if (pathname === '/__lite/events') {
        if (!authorized(request)) { sendJson(response, { error: 'unauthorized' }, 401); return; }
        response.writeHead(200, {
            'Content-Type': 'text/event-stream; charset=utf-8',
            'Cache-Control': 'no-store',
            Connection: 'keep-alive',
        });
        response.write('retry: 1000\n\n');
        clients.add(response);
        request.on('close', () => clients.delete(response));
        return;
    }

    if (pathname === '/__lite/call' && request.method === 'POST') {
        if (!authorized(request)) { sendJson(response, { error: 'unauthorized' }, 401); return; }
        const body = await readBody(request);
        let payload = {};
        try { payload = JSON.parse(body || '{}'); } catch { /* ignore */ }
        let result = null;
        try {
            result = await app.call(String(payload.method || ''), Array.isArray(payload.args) ? payload.args : []);
        } catch (error) {
            result = { error: String(error?.message || error) };
        }
        sendJson(response, { ok: true, result: result ?? null });
        return;
    }

    if (pathname.startsWith('/__lite/cover/')) {
        if (!authorized(request)) { response.writeHead(401); response.end(); return; }
        const key = pathname.slice('/__lite/cover/'.length).replace(/[^a-f0-9]/g, '');
        const file = path.join(DIRS.covers, key + '.img');
        if (!fs.existsSync(file)) { response.writeHead(404); response.end(); return; }
        const head = fs.readFileSync(file).subarray(0, 8);
        let mime = 'image/jpeg';
        if (head[0] === 0x89 && head[1] === 0x50) mime = 'image/png';
        else if (head[0] === 0x52 && head[1] === 0x49) mime = 'image/webp';
        serveFile(response, file, mime, true);
        return;
    }

    if (pathname.startsWith('/mods/')) {
        const file = safeJoin(DIRS.mods, pathname.slice('/mods/'.length));
        if (!file) { response.writeHead(404); response.end(); return; }
        serveFile(response, file, undefined, false);
        return;
    }

    const localRoots = [
        ['/user/', DIRS.user],
        ['/font/', DIRS.font],
        ['/video/', DIRS.video],
        ['/spectrum/', DIRS.spectrum],
    ];
    for (const [prefix, root] of localRoots) {
        if (!pathname.startsWith(prefix)) continue;
        if (!authorized(request)) { response.writeHead(401); response.end(); return; }
        const file = safeJoin(root, pathname.slice(prefix.length));
        if (!file) { response.writeHead(404); response.end(); return; }
        serveFile(response, file, undefined, false);
        return;
    }

    // 静态资源
    const file = safeJoin(DIST, pathname);
    if (file && fs.existsSync(file) && fs.statSync(file).isFile()) {
        const cacheable = pathname.includes('/assets/') && /\.[0-9a-zA-Z_-]{8,}\./.test(pathname);
        serveFile(response, file, STATIC_MIME[path.extname(file).toLowerCase()], cacheable);
        return;
    }
    if (!path.extname(pathname)) {
        const html = renderIndex();
        response.writeHead(200, {
            'Content-Type': 'text/html; charset=utf-8',
            'Cache-Control': 'no-store',
            'Set-Cookie': 'lite_token=' + TOKEN + '; Path=/; SameSite=Lax',
        });
        response.end(html);
        return;
    }
    response.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
    response.end('not found');
});

// SSE 心跳 + 差量推送：state 每 400ms 变，lyric 只在 revision 变化时发。
const tick = () => {
    if (!clients.size) return;
    const snapshot = app.snapshot();
    const patch = {};
    for (const key of ['state', 'lyric', 'queue', 'mods', 'font', 'video', 'themeCache', 'ai', 'spectrum', 'cappella', 'modsPath', 'aiThemes', 'apps']) {
        const value = snapshot[key];
        const encoded = typeof value === 'string' ? value : JSON.stringify(value);
        if (lastPatch[key] !== encoded) {
            patch[key] = value;
            lastPatch[key] = encoded;
        }
    }
    const searches = Object.fromEntries(app.searches);
    const previews = Object.fromEntries(app.previews);
    for (const [token, value] of Object.entries(searches)) {
        if (lastPatch['search:' + token] !== value) {
            patch.searches = { ...(patch.searches || {}), [token]: value };
            lastPatch['search:' + token] = value;
        }
    }
    for (const [token, value] of Object.entries(previews)) {
        if (lastPatch['preview:' + token] !== value) {
            patch.previews = { ...(patch.previews || {}), [token]: value };
            lastPatch['preview:' + token] = value;
        }
    }
    if (!Object.keys(patch).length) return;
    const data = 'event: patch\ndata: ' + JSON.stringify({ patch }) + '\n\n';
    for (const client of clients) client.write(data);
};
setInterval(tick, 400).unref?.();

server.listen(PORT, '127.0.0.1', () => {
    const address = server.address();
    const port = typeof address === 'object' && address ? address.port : PORT;
    const url = 'http://127.0.0.1:' + port + '/';
    console.log('[server] Folia-Lite Win ' + APP_VERSION + ' listening on ' + url + (DEMO ? ' (demo)' : ''));
    console.log('[server] token cookie 已按页面请求下发；webdist=' + DIST);
    if (!args.includes('--no-open')) {
        setTimeout(() => {
            try { import('node:child_process').then(cp => cp.spawn('rundll32.exe', ['url.dll,FileProtocolHandler', url], { detached: true, stdio: 'ignore' }).unref()); } catch { /* ignore */ }
        }, 400);
    }
});

process.on('SIGINT', () => { app.stop(); process.exit(0); });
process.on('SIGTERM', () => { app.stop(); process.exit(0); });
