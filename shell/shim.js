// shim.js
// 在页面脚本之前注入：把 WebView2 的同步宿主对象包装成 window.FoliaNative。
// 与安卓 addJavascriptInterface 同名同签名，前端 bridge.ts 不需要改。
(function () {
    'use strict';
    var host = null;
    try {
        host = window.chrome && window.chrome.webview && window.chrome.webview.hostObjects &&
            window.chrome.webview.hostObjects.sync.FoliaNative;
    } catch (error) {
        host = null;
    }
    if (!host) {
        console.warn('[lite] FoliaNative host object is not available');
        return;
    }

    // 完整方法表：只转发宿主实际暴露的方法，旧/缺失接口保持 undefined，前端会走兼容分支。
    var methods = [
        'state', 'stateFull', 'lyric', 'lyricRaw', 'hasRoot', 'control', 'selectQueueItem', 'setPref',
        'getQueue', 'setLanguage', 'setKeepScreenOn', 'setStartInPlayer', 'setAutoWakeOnStart',
        'setSystemBarsVisible', 'setLockScreenVisualizer', 'setPlaybackGestures', 'setUiScale',
        'setForceLandscape', 'setAiLyricMatch', 'setRemoteWindow', 'setRemoteWindowStyle',
        'setRemoteWindowOptions', 'setRemoteWindowLocked', 'setRemoteDragBlocked',
        'setRemoteWindowContentWidth', 'exitLockScreen', 'closeRemoteWindow', 'setLockScreenChromeVisible',
        'setLockScreenSwipeExitEnabled', 'setFixedWake', 'setFrameRate', 'notifySettingsChanged',
        'notifyOverlayReady', 'setOverlay', 'setOverlayOpacity', 'reloadOverlay', 'setHudMode',
        'openPermission', 'requestMicrophonePermission', 'startSystemAudio', 'stopSystemAudio',
        'startMicrophoneSpectrum', 'stopMicrophoneSpectrum', 'setSpectrum', 'getSpectrumSettings',
        'setSpectrumSettings', 'pickSpectrumAudio', 'chooseRandomVisualizerMode', 'themeCache',
        'setThemeCache', 'pushTheme', 'cachedAiTheme', 'saveAiTheme', 'aiSettings', 'setAiSettings',
        'aiGenerate', 'aiCloudLookup', 'aiCloudUpload', 'aiCloudPing', 'pickFont', 'fontAsset',
        'clearFontAsset', 'pickVideo', 'videoAsset', 'clearVideoAsset', 'pickCappellaImages',
        'cappellaAssets', 'clearCappellaAssets', 'startSearch', 'pollSearch', 'startPreview',
        'pollPreview', 'applyLyric', 'clearMatch', 'clearLyricCache', 'retryLyric', 'setLyricFilter',
        'listMods', 'setModEnabled', 'removeMod', 'modsPath', 'openModsFolder', 'modMarketCatalog', 'modMarketCatalogAsync',
        'modMarketReadme', 'modMarketInstallStatus', 'installMarketMod', 'installMarketModAsync',
        'pickModZip', 'consumeCallback', 'isGeckoBuild', 'listApps', 'getAppFilter', 'setAppFilter',
        'hasUsageAccess', 'openUsageAccessSettings', 'copyText', 'toast', 'openUrl', 'openDownloadPage',
        'openFullMode', 'exitApp', 'bringToFront', 'checkUpdate', 'ignoreUpdate', 'resumeSystemPlayback',
        'desktopUiState', 'setWallpaperMode',
        'minimizeWindow', 'toggleMaximizeWindow', 'toggleFullscreenWindow', 'closeWindow',
        'openRemoteControl', 'beginWindowDrag', 'setMainWindowClickThrough', 'setTransparentBackground', 'windowChromeState',
        'setStatusBarLyricsEnabled', 'setStatusBarLyricsOptions', 'setLyricApiEnabled', 'setLyricApiMode',
        'requestIgnoreBatteryOptimization', 'shuffleFoliaQueue', 'getFoliaStatus', 'openFolia',
        'getFoliaFeatures', 'getFoliaBeats', 'lanScan', 'scanQrImage', 'lanConnect', 'lanDisconnect',
        'lanStatus', 'lanSelectPeer', 'lanSetStyle', 'lanSetBackground', 'lanSetIntensity', 'lanSetTuning',
        'lanResetStyle', 'lanSetVolume', 'lanSetMuted', 'lanHostStatus', 'lanHostPairWindow',
        'lanHostRotate', 'lanHostRevokeAll', 'lanHostRevokeClient', 'lanHostClearThemeOverride',
        'lanHostPush', 'lanHostCommands', 'lanHostAck', 'lanApplyStyle', 'lanPushTheme', 'lanPushLyrics',
        'styleSyncHello', 'styleSyncReport', 'fsList', 'fsCopy', 'fsExtractMod', 'fsInspectModZip',
        'fsZipMod', 'fsDelete', 'fsHasAllFilesAccess', 'fsRequestAllFilesAccess'
    ];

    var bridge = {};
    methods.forEach(function (name) {
        var fn = null;
        try { fn = host[name]; } catch (error) { fn = null; }
        if (typeof fn === 'function') {
            bridge[name] = function () {
                return fn.apply(host, arguments);
            };
        }
    });
    window.FoliaNative = bridge;
    window.__LITE_NATIVE = true;

    try {
        window.chrome.webview.addEventListener('message', function (event) {
            var data = event.data;
            if (!data || typeof data.eval !== 'string') return;
            try {
                (0, eval)(data.eval);
            } catch (error) {
                console.warn('[lite] eval failed', error);
            }
        });
    } catch (error) { /* ignore */ }
})();
