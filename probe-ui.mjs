import pw from 'file:///D:/folia/folia-major/node_modules/playwright/index.js';
const { chromium } = pw;
import fs from 'node:fs';

const out = 'D:/folia/Folia-Lite-Win/shots';
fs.mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ channel: 'msedge', headless: true });
const page = await browser.newPage({ viewport: { width: 420, height: 860 }, deviceScaleFactor: 1 });
const logs = [];
const failed = [];
page.on('console', msg => { if (msg.type() === 'error') logs.push('console: ' + msg.text()); });
page.on('pageerror', error => logs.push('pageerror: ' + error.message));
page.on('response', res => { if (res.status() >= 400) failed.push(res.status() + ' ' + res.url()); });
await page.goto('http://127.0.0.1:8765/', { waitUntil: 'networkidle', timeout: 60000 });
await page.waitForTimeout(3500);

// 进播放页：卡片右下角的展开箭头
const expand = page.locator('.lattice-radio-card [aria-label], .lattice-radio-card button').last();
const buttons = await page.locator('.lattice-radio-card button').count();
console.log('card buttons=' + buttons);
if (buttons) {
    await page.locator('.lattice-radio-card button').nth(buttons - 1).click({ force: true }).catch(e => console.log('expand fail ' + e.message));
    await page.waitForTimeout(4000);
    await page.screenshot({ path: out + '/03-player.png' });
    console.log('url=' + page.url());
}
// 尝试点开面板（底部胶囊）
const capsule = page.locator('[data-compact-capsule]');
console.log('capsule=' + await capsule.count());
if (await capsule.count()) {
    await capsule.first().click({ force: true }).catch(() => {});
    await page.waitForTimeout(1500);
    await page.screenshot({ path: out + '/04-panel.png' });
}
console.log('--- failed ---');
console.log(failed.slice(0, 20).join('\n'));
console.log('--- logs ---');
console.log(logs.slice(0, 20).join('\n'));
await browser.close();
