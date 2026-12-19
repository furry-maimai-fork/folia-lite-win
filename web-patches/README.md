# Folia-Lite-Win：删除唤起功能，仅保留播放音乐提示

日期：2026-12-19。改动只在 `D:\folia\Folia-Lite\web\src` 临时进行，构建后已还原到 HEAD `0dd9e1f`；
产物在 `D:\buildtmp2\webdist-nowake`。**没有改 `Folia-Lite-Win\webdist`、`shell/*`、`Program`、README。**

本目录：
- `no-wake.patch`：`git diff -- web/src`，8 个文件，+38/-327，可在干净 `Folia-Lite` 上 `git apply`。
- `postbuild-windows.mjs`：把 Android 品牌文案替换成 Windows 文案，并复制 favicon。
- 本说明。

## 改了什么

### 1. 无歌提示：只留一张静态文案卡

`web/src/app/useLiteNoTrackBanner.ts` 重写为小 hook（`useLiteNoTrackBanner(hasTrack, enabled = true)`）：
- 当 `hasTrack === false` 且 `enabled` 为真时，用 `updateStatusChannel('playback-load', ...)` 挂一张
  `type:'info'`、`persistent:true` 的卡，文案 `lt('noTrack.idle', '请使用任意音乐播放器播放音乐')`。
- 没有 `actionLabel` / `cancelLabel` / `countdown` / `onAction` / `onCancel`，没有定时器；
  不再 import 或调用 `resumeSystemPlayback`、`bringToFront`、`openPermission` 及 loading 系列 helper。
  不会自动拉起播放器，不会把窗口拉回前台。
- 读到歌（`hasTrack` 变 true）或卸载时 `dismissStatusChannel('playback-load')` 收起卡片。
- `enabled` 由 `LiteApp` 传 `!permissionBlocked`：通知使用权未给且不是接收模式时，整页仍是 `LitePermissionGate`，
  不叠这张卡（Windows 的 `notificationAccess` 恒为 true，所以 Windows 上总是会显示）。
- `useEffect` 依赖 `i18n.language`，切语言时提示文案同步更新。

`web/src/app/LiteApp.tsx`：调用改为 `useLiteNoTrackBanner(hasTrack, !permissionBlocked)`；不再传
`isPlaying` / `autoWakeOnStart` / `notificationAccess` / `apiReceiveMode`。

`web/src/i18n/liteLocales.ts`：`noTrack.idle` 六语言文案更新：
zh-CN `请使用任意音乐播放器播放音乐`；zh-TW `請使用任意音樂播放器播放音樂`；
en `Please play music in any music player`；in `Silakan putar musik di pemutar musik apa pun`；
vi `Hãy phát nhạc bằng bất kỳ trình phát nhạc nào`；miao `请用任意音乐播放器放首歌吧喵`。

`web/src/app/LiteStatusToast.tsx`、`web/src/lite.css`：只改注释。无歌卡仍按 `channel === 'playback-load'`
隐藏右上角关闭按钮（`[data-lite-no-track] .status-toast-close { display:none }`），保持「到有歌为止」。

### 2. 设置页的唤起开关一并删除

`web/src/panel/LiteSettingsTab.tsx`：
- 删「播放与屏幕」里的「进入后自动拉起播放」（`autoWakeOnStart`）Toggle、state 和 `setAutoWakeOnStart` 调用。
- 删「悬浮窗与唤醒」里的「固定唤醒平台」Toggle 与应用列表（`fixedWake` / `knownApps` / `fixedPackage` /
  `applyFixedWake` / 同步 effect / `setFixedWakePlatform`）。它只服务于已删除的 `resumeSystemPlayback()`，留着是死开关。
- 该分区改名为「悬浮窗与歌词」（新 key `lite.settings.overlaySection`）；分区里的悬浮窗、状态栏歌词等保留。
- 从 bridge import 去掉 `setAutoWakeOnStart`、`setFixedWakePlatform`。

`web/src/i18n/liteSettingsLocales.ts`：新增 `settings.overlaySection` 六语言翻译。
`web/src/panel/liteSettingsStatic.ts`：删 `auto-wake-on-start`、`fixed-wake` 两条搜索索引；
`OVERLAY` 路径和 `section-overlay` label 同步改成 `悬浮窗与歌词`，分区注释同步。

### 没有动的（仍存在但已不可达）

- `bridge.ts` 的 `resumeSystemPlayback` / `bringToFront` / `setAutoWakeOnStart` / `setFixedWakePlatform` 和 state 字段仍在
  （桥兼容、无调用点）；构建后 `resumeSystemPlayback`、`bringToFront`、`setFixedWakePlatform` 在 bundle 中出现 **0 次**。
- `shell/*`、`webdist`、`Program`、README 未动；native 的 `autoWakeOnStart` / `fixedWake*` state 未动。
- 旧 locale 数据（`noTrack.autoWake`/`wake`/`waking`/`ready`/`manual`/`apiNoAccess`、`settings.autoWakeOnStart*`、
  `auto.48f51d41cf` 等）未删；构建产物里仍能搜到「唤起播放」「10 秒后自动唤起」「固定唤醒平台」等字符串，
  但只存在于未使用的 locale 表里，没有组件引用。`autoWakeOnStart` 只剩桥 state 默认值/比较。

## 构建与复现

环境：Node v24.21.0 / npm 11.19.0；`folia-major` 自动探测到 `D:\folia\folia-major`。构建约 2 分钟。

```powershell
# 1. 应用补丁（源目录干净时）
git -C D:\folia\Folia-Lite apply D:\folia\Folia-Lite-Win\web-patches\no-wake.patch
# 2. 构建到临时目录（不碰 webdist）
cd D:\folia\Folia-Lite\web
npx vite build --outDir D:\buildtmp2\webdist-nowake --emptyOutDir
# 3. Windows 品牌替换 + 复制 favicon（5 组替换，见脚本常量）
node D:\folia\Folia-Lite-Win\web-patches\postbuild-windows.mjs `
  D:\buildtmp2\webdist-nowake D:\folia\Folia-Lite-Win\webdist\favicon.ico
# 4. 还原源码
git -C D:\folia\Folia-Lite checkout -- web/src
```

干净基线构建（对比用）：`npx vite build --outDir D:\buildtmp2\webdist-baseline --emptyOutDir`（20:16 构建，HEAD `0dd9e1f`）。

### 线上 webdist 原有的 post-build 处理（已逆向核对）

基线 `webdist-baseline/assets/index-BtFGToTG.js` 与线上 `webdist/assets/index-BtFGToTG.js` 只差 5 组字面替换（7 处）；
替换后与线上文件**逐字节相同**（两边 4,742,336 字符，SHA-256 前 16 位 `37da76dd4dc6373f`）：
`Android 精简版`→`Windows 原生版` ×3；`Android 精簡版`→`Windows 原生版` ×1；`Android Lite`→`Windows Desktop` ×1；
`Android versi ringkas`→`Windows Native` ×1；`Bản gọn Android`→`Bản Windows` ×1。
线上 `favicon.ico` 已原样复制（76,575 bytes）。

### ⚠️ 线上 CSS 是旧的（重要，与本次功能无关）

基线对比发现线上 `style-DpCOrTKv.css` 早于 HEAD 最后两个提交，缺 `0dd9e1f` 在 `lite.css` 新增的
`.lite-player.lite-ui-hidden .lite-chrome-item *, .lite-player.lite-ui-hidden .lite-panel * { pointer-events:none!important }`，
还多一个当前源码已无的 `.bg-radial{...}`。新构建的 CSS 是新 hash，`index.html` 同步指向新 hash；
**建议整个目录替换**（index.html + assets + favicon.ico 一起），不要只换 index JS，否则 hash 引用对不上。
其余差异只是 hash 级联改名：与干净基线相比 53 个同名文件里只有 index.html 不同（其余 52 个字节相同），其它约 1798 个 chunk 因内容 hash 级联换了文件名；文件总数 1849 assets + index.html + favicon.ico = 1851，与线上一致（基线 1850 = 1849 assets + index，无 favicon）。

## 验证记录（最终构建 `D:\buildtmp2\webdist-nowake`）

- 入口 `assets/index-vgGURIVS.js`（5,386,882 bytes）；CSS `assets/style-DQ7tJp8p.css`；`index.html` 5,423 bytes；`favicon.ico` 76,575 bytes（SHA-256 与线上相同）。
- 文件数：1849 assets + index.html + favicon.ico = 1851，与线上一致。
- 品牌替换：`Android 精简版` / `Android 精簡版` / `Android Lite` / `Android versi ringkas` / `Bản gọn Android` 残留 0；
  `Windows 原生版` 4 次、`Windows Desktop` 2 次、`Windows Native` 1 次、`Bản Windows` 1 次。
- 提示文案：`请使用任意音乐播放器播放音乐` 2 次（zh-CN locale + hook fallback）；其余 5 语言各 1 次。
- 构建后 hook 源码片段（`index-vgGURIVS.js`）：

```js
function cSe(e,t=!0){let{i18n:n}=U();(0,w.useEffect)(()=>{if(e||!t)return;let n={type:`info`,text:Q(`noTrack.idle`,`请使用任意音乐播放器播放音乐`),persistent:!0,channel:PB,nonce:Date.now()};return c_(PB,()=>n),()=>l_(PB)},[e,t,n.language])}
```

  → 只有 `type/persistent/channel/nonce`；没有 action/cancel/countdown/定时器/timer。
- `resumeSystemPlayback`、`bringToFront`、`setFixedWakePlatform`：bundle 中均 **0 次**；`playback-load` 2 次（hook + LiteStatusToast 的 sticky 判断）。
- `noTrack.wake` / `noTrack.autoWake` 各 6 次（只在 6 份旧 locale 表里）；`noTrack.idle` 7 次（6 locale + hook）；
  `固定唤醒平台` 1 次、`悬浮窗与唤醒` 1 次（只剩 autoLocales 旧数据；设置页与搜索索引里已无引用）；`进入后自动拉起播放` 0 次；
  `autoWakeOnStart` 13 次（12 条旧 settings locale + bridge state 默认值），无 UI 引用。
- 搜索索引路径：`row: 悬浮窗与歌词` 1 次、`row: 悬浮窗与唤醒` 0 次。
- `index.html` 与线上长度同为 5,423，只差 7 个字符位（新 `index-vgGURIVS.js` 与新 `style-DQ7tJp8p.css` 两个 hash 引用）；
  全部 `./assets/...` 相对路径；透明背景 inline script 仍在（`params.get('mode') !== 'overlay' && params.get('lock') !== '1'` + `background:transparent!important`）。
- 新 CSS 含 HEAD `0dd9e1f` 的 `.lite-player.lite-ui-hidden ... pointer-events:none!important` 规则，无线上旧的 `.bg-radial`。
- 还原源码后 `git -C D:\folia\Folia-Lite status --porcelain -- web/src` 为空；
  `git -C D:\folia\Folia-Lite apply --check ...\web-patches\no-wake.patch` 通过。

## 交付

- 新构建：`D:\buildtmp2\webdist-nowake`（index.html / favicon.ico / assets）。
- 基线：`D:\buildtmp2\webdist-baseline`（可删）。
- 补丁：`D:\folia\Folia-Lite-Win\web-patches\no-wake.patch`。
- 还原后 `git -C D:\folia\Folia-Lite status -- web/src` 为空；`git apply --check` 通过。
