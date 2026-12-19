// server/shim.js
// 在页面脚本之前注入：定义 window.FoliaNative（与安卓 addJavascriptInterface 同名同签名）。
// 同步 getter 直接读快照；命令类走 POST；原生回调通过 SSE 的 eval 执行页面上的 __foliaXxxPicked。
(function () {
    'use strict';
    var snap = window.__LITE_INIT || {};
    var tokenSeq = 1;

    function post(method, args) {
        try {
            fetch('/__lite/call', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ method: method, args: args || [] }),
                keepalive: true,
            }).catch(function () { /* 桥断了也不影响界面 */ });
        } catch (error) { /* ignore */ }
    }

    function str(value, fallback) {
        return typeof value === 'string' && value ? value : (fallback || '');
    }

    function mergePatch(patch) {
        if (!patch) return;
        Object.keys(patch).forEach(function (key) {
            if (key === 'searches' || key === 'previews' || key === 'aiThemes' || key === 'cappella') {
                var target = snap[key] || {};
                var incoming = patch[key] || {};
                Object.keys(incoming).forEach(function (inner) { target[inner] = incoming[inner]; });
                snap[key] = target;
                return;
            }
            snap[key] = patch[key];
        });
    }

    function connect() {
        var source = new EventSource('/__lite/events');
        source.addEventListener('patch', function (event) {
            try { mergePatch(JSON.parse(event.data).patch); } catch (error) { /* ignore */ }
        });
        source.addEventListener('eval', function (event) {
            try {
                var code = JSON.parse(event.data).eval;
                (0, eval)(code);
            } catch (error) {
                console.warn('[lite] eval failed', error);
            }
        });
        source.onerror = function () {
            // 服务重启时浏览器会自动重连，这里保持安静。
        };
    }

    var bridge = {
        // ---- 同步读取 ----
        state: function () { return str(snap.state, '{}'); },
        lyric: function () { return str(snap.lyric, '{}'); },
        getQueue: function () { return str(snap.queue, '{"entries":[],"cursor":0}'); },
        listMods: function () { return str(snap.mods, '[]'); },
        listApps: function () { return str(snap.apps, '[]'); },
        fontAsset: function () { return str(snap.font, '{}'); },
        videoAsset: function () { return str(snap.video, '{}'); },
        cappellaAssets: function (kind) {
            var all = snap.cappella || {};
            return str(all[kind], '[]');
        },
        themeCache: function () { return str(snap.themeCache, ''); },
        aiSettings: function () { return str(snap.ai, '{}'); },
        getAppFilter: function () { return '{"enabled":false,"packages":""}'; },
        modsPath: function () { return str(snap.modsPath, ''); },
        getSpectrumSettings: function () { return str(snap.spectrum, '{}'); },
        cachedAiTheme: function (songKey) {
            var all = snap.aiThemes || {};
            return str(all[songKey], '');
        },
        pollSearch: function (token) {
            var all = snap.searches || {};
            return str(all[token], '{"done":true,"items":[]}');
        },
        pollPreview: function (token) {
            var all = snap.previews || {};
            return str(all[token], '');
        },
        chooseRandomVisualizerMode: function (songKey, modesJson, current) {
            try {
                var modes = JSON.parse(modesJson || '[]');
                var pool = modes.filter(function (mode) { return typeof mode === 'string' && mode !== current; });
                if (!pool.length) return current;
                return pool[Math.floor(Math.random() * pool.length)];
            } catch (error) {
                return current;
            }
        },
        checkUpdate: function () { return false; },

        // ---- 命令 ----
        control: function (action, position) { post('control', [action, position == null ? -1 : position]); },
        selectQueueItem: function (key) { post('selectQueueItem', [key]); },
        setPref: function (key, value) { post('setPref', [key, value]); },
        setKeepScreenOn: function (enabled) { post('setKeepScreenOn', [enabled]); },
        setStartInPlayer: function (enabled) { post('setStartInPlayer', [enabled]); },
        setSystemBarsVisible: function (visible) { post('setSystemBarsVisible', [visible]); },
        setLockScreenVisualizer: function (enabled) { post('setLockScreenVisualizer', [enabled]); },
        setUiScale: function (scale) { post('setUiScale', [scale]); },
        setForceLandscape: function (enabled, main, overlay, lock) { post('setForceLandscape', [enabled, main, overlay, lock]); },
        setAiLyricMatch: function (enabled, packagesJson) { post('setAiLyricMatch', [enabled, packagesJson]); },
        setRemoteWindow: function (enabled) { post('setRemoteWindow', [enabled]); },
        setRemoteWindowStyle: function (opacity, color) { post('setRemoteWindowStyle', [opacity, color]); },
        setRemoteWindowOptions: function (json) { post('setRemoteWindowOptions', [json]); },
        setRemoteWindowLocked: function (locked) { post('setRemoteWindowLocked', [locked]); },
        setRemoteDragBlocked: function (blocked) { post('setRemoteDragBlocked', [blocked]); },
        setRemoteWindowContentWidth: function (w, h) { post('setRemoteWindowContentWidth', [w, h]); },
        exitLockScreen: function () { post('exitLockScreen', []); },
        closeRemoteWindow: function () { post('closeRemoteWindow', []); },
        setLockScreenChromeVisible: function (visible) { post('setLockScreenChromeVisible', [visible]); },
        setFixedWake: function (enabled, packageName) { post('setFixedWake', [enabled, packageName]); },
        setFrameRate: function (frameRate) { post('setFrameRate', [frameRate]); },
        notifySettingsChanged: function () { post('notifySettingsChanged', []); },
        notifyOverlayReady: function () { post('notifyOverlayReady', []); },
        setOverlay: function (enabled, allApps, opacity) { post('setOverlay', [enabled, allApps, opacity]); return false; },
        setOverlayOpacity: function (opacity) { post('setOverlayOpacity', [opacity]); },
        reloadOverlay: function () { post('reloadOverlay', []); },
        setHudMode: function (enabled) { post('setHudMode', [enabled]); },
        openPermission: function (kind) { post('openPermission', [kind]); },
        requestMicrophonePermission: function () { post('requestMicrophonePermission', []); },
        startSystemAudio: function () { post('startSystemAudio', []); },
        stopSystemAudio: function () { post('stopSystemAudio', []); },
        startMicrophoneSpectrum: function () { post('startMicrophoneSpectrum', []); },
        stopMicrophoneSpectrum: function () { post('stopMicrophoneSpectrum', []); },
        setSpectrum: function (payload) { post('setSpectrum', [payload]); },
        pickSpectrumAudio: function () { post('pickSpectrumAudio', []); },
        setSpectrumSettings: function (json) {
            try {
                var current = JSON.parse(str(snap.spectrum, '{}'));
                var incoming = JSON.parse(json);
                Object.keys(incoming).forEach(function (key) { current[key] = incoming[key]; });
                current.updatedAt = Date.now();
                snap.spectrum = JSON.stringify(current);
                post('setSpectrumSettings', [json]);
                return snap.spectrum;
            } catch (error) {
                return str(snap.spectrum, '{}');
            }
        },
        setThemeCache: function (json) { snap.themeCache = json; post('setThemeCache', [json]); },
        pushTheme: function (json) { snap.themeCache = json; post('pushTheme', [json]); },
        saveAiTheme: function (key, json) {
            snap.aiThemes = snap.aiThemes || {};
            snap.aiThemes[key] = json;
            post('saveAiTheme', [key, json]);
        },
        setAiSettings: function (baseUrl, apiKey, model) { post('setAiSettings', [baseUrl, apiKey, model]); },
        aiGenerate: function (prompt, callbackId) { post('aiGenerate', [prompt, callbackId]); },
        pickFont: function (callbackId) { post('pickFont', [callbackId]); },
        clearFontAsset: function () { snap.font = '{}'; post('clearFontAsset', []); },
        pickVideo: function (callbackId) { post('pickVideo', [callbackId]); },
        clearVideoAsset: function () { snap.video = '{}'; post('clearVideoAsset', []); },
        pickCappellaImages: function (kind, callbackId) { post('pickCappellaImages', [kind, callbackId]); },
        clearCappellaAssets: function (kind) {
            snap.cappella = snap.cappella || {};
            snap.cappella[kind] = '[]';
            post('clearCappellaAssets', [kind]);
        },
        startSearch: function (query) {
            var token = tokenSeq++;
            post('startSearch', [query, token]);
            return token;
        },
        startPreview: function (candidateId) {
            var token = tokenSeq++;
            post('startPreview', [candidateId, token]);
            return token;
        },
        applyLyric: function (id) { post('applyLyric', [id]); },
        clearMatch: function () { post('clearMatch', []); },
        clearLyricCache: function () { post('clearLyricCache', []); },
        listMods: function () { return str(snap.mods, '[]'); },
        setModEnabled: function (id, enabled) { post('setModEnabled', [id, enabled]); },
        removeMod: function (id) { post('removeMod', [id]); },
        openModsFolder: function () { post('openModsFolder', []); },
        modMarketCatalog: function () {
            // 市场清单是异步抓的；先给缓存里的那一份，页面自己会再点一次刷新。
            return str(window.__LITE_MARKET_CACHE, '');
        },
        modMarketReadme: function () { return ''; },
        installMarketMod: function () { return '{"ok":false,"error":"请在市场窗口里刷新后再安装"}'; },
        pickModZip: function (callbackId) { post('pickModZip', [callbackId]); },
        listApps: function () { return '[]'; },
        getAppFilter: function () { return '{"enabled":false,"packages":""}'; },
        setAppFilter: function () { /* no-op */ },
        copyText: function (text) { post('copyText', [text]); },
        openUrl: function (url) { post('openUrl', [url]); },
        openFullMode: function () { post('openFullMode', []); },
        exitApp: function () { post('exitApp', []); },
        resumeSystemPlayback: function () { post('resumeSystemPlayback', []); return true; },
        ignoreUpdate: function (version) { post('ignoreUpdate', [version]); },
    };

    window.FoliaNative = bridge;
    window.__LITE_SNAP = snap;
    connect();
})();
