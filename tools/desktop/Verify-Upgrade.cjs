// Isolated upgrade fixture only. Never launch a debugger for scored timings or a user's normal profile.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { createRequire } = require('node:module');
const { chromium } = createRequire(path.resolve(__dirname, '../../src/AccessRelayStudio/DesktopUi/package.json'))('@playwright/test');
function option(name) {
  const i = process.argv.indexOf('--' + name);
  assert(i > 0 && process.argv[i + 1], 'Missing ' + name);
  return process.argv[i + 1];
}
const endpoint = option('endpoint'), root = path.resolve(option('data-root')), mode = option('mode');
assert(['seed', 'restore', 'edit', 'keep', 'warm'].includes(mode));
assert.equal(new URL(endpoint).hostname, '127.0.0.1');
const marker = path.join(root, 'WebCache', 'studio-origin-v2');
const switches = { mode: 'step', source: 'keyboard', intervalMs: 2300, debounceMs: 250,
  stepKey: 'F13', activateKey: 'F14', step: 'dPadRight', activate: 'a' };

(async () => {
  const browser = await chromium.connectOverCDP(endpoint);
  try {
    const origin = mode === 'seed' ? 'https://studio.local' : 'https://studio.accessrelay.test';
    const deadline = Date.now() + 20000;
    let page;
    do {
      page = browser.contexts().flatMap(c => c.pages()).find(p => p.url() === origin + '/index.html');
      if (!page) await new Promise(resolve => setTimeout(resolve, 50));
    } while (!page && Date.now() < deadline);
    assert(page, 'The expected workspace did not open');
    await page.getByRole('heading', { name: 'Your workspace' }).waitFor();
    const directory = await page.evaluate(() => new Promise((resolve, reject) => {
      const bridge = window.chrome.webview, id = crypto.randomUUID();
      const timer = setTimeout(() => reject(new Error('Bootstrap timeout')), 10000);
      function receive({ data }) {
        if (data.id !== id) return;
        clearTimeout(timer);
        bridge.removeEventListener('message', receive);
        resolve(data.result?.settings?.isVerification ? data.result.controller.profileDirectory : null);
      }
      bridge.addEventListener('message', receive);
      bridge.postMessage({ protocol: 1, id, method: 'app.bootstrap', params: {} });
    }));
    assert(directory && path.resolve(directory) === path.join(root, 'ControllerProfiles'), 'Only the named verification fixture is allowed');
    if (mode === 'seed') {
      assert(!fs.existsSync(marker), 'Start with a fresh temporary fixture');
      await page.evaluate(config => {
        localStorage.setItem('accessrelay.theme', 'dark');
        localStorage.setItem('accessrelay-switch-navigation-v1', JSON.stringify(config));
        localStorage.setItem('other-legacy-setting', 'leave behind');
      }, switches);
      console.log('SUCCESS Seeded synthetic previous settings.');
      return;
    }
    const button = name => page.getByRole('button', { name, exact: true });
    if (mode === 'edit') {
      assert(!fs.existsSync(marker));
      await button('Switch to dark mode').click({ timeout: 2000 });
      await button('Switch to light mode').click({ timeout: 2000 });
      assert(!fs.existsSync(marker), 'The control must be edited before the import ends');
    }
    while (!fs.existsSync(marker) && Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 50));
    assert(fs.existsSync(marker), 'The import never completed');
    const expected = ['edit', 'keep'].includes(mode) ? 'light' : 'dark';
    await button(expected === 'dark' ? 'Switch to light mode' : 'Switch to dark mode').waitFor({ timeout: 5000 });
    assert.equal(await page.locator('html').getAttribute('data-theme'), expected);
    assert(await page.evaluate(({ expected, switches }) =>
      localStorage.getItem('accessrelay.theme') === expected &&
      localStorage.getItem('accessrelay-switch-navigation-v1') === JSON.stringify(switches) &&
      localStorage.getItem('other-legacy-setting') === null, { expected, switches }));
    await button('Settings').click();
    await button('Switch navigation').click();
    assert.equal(await page.getByLabel('Scan interval (ms)').inputValue(), '2300');
    assert.equal(await page.getByLabel('Debounce (ms)').inputValue(), '250');
    await button('Close').last().click();
    await button('Stop All').click();
    console.log('SUCCESS ' + mode + ' verified the theme, live scanner settings, storage allowlist and Stop All.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
