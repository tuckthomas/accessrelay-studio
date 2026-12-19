// Calibration only. This does not send OS-level keyboard or mouse input.
const assert = require('node:assert/strict');
const path = require('node:path');
const { createRequire } = require('node:module');
const readline = require('node:readline');
const { chromium } = createRequire(path.resolve(__dirname, '../../../src/AccessRelayStudio/DesktopUi/package.json'))('@playwright/test');
const [port, child, root] = process.argv.slice(2);
require('./VerifiedListener.cjs')(port, child);

(async () => {
  const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port, { timeout: 3000 });
  try {
    const page = browser.contexts().flatMap(c => c.pages()).find(p => p.url() === 'https://studio.accessrelay.test/index.html');
    assert(page);
    const good = await page.evaluate(() => new Promise(resolve => {
      const bridge = window.chrome.webview, id = crypto.randomUUID();
      const timer = setTimeout(() => resolve(null), 2000);
      function receive({ data }) {
        if (data.id !== id) return;
        clearTimeout(timer);
        bridge.removeEventListener('message', receive);
        resolve(data.result?.settings?.isVerification && data.result?.settings?.benchmarkTrace && data.result.controller.profileDirectory);
      }
      bridge.addEventListener('message', receive);
      bridge.postMessage({ protocol: 1, id, method: 'app.bootstrap', params: {} });
    }));
    assert(good && path.resolve(good) === path.resolve(root, 'ControllerProfiles'));
    page.setDefaultTimeout(1500);
    const button = name => page.getByRole('button', { name, exact: true });
    const source = button('Dashboard'), target = button('Controller');
    const lines = readline.createInterface({ input: process.stdin });
    console.log('ready');
    for await (const command of lines) {
      if (command === 'end') break;
      if (command === 'reset') {
        await source.focus();
        assert(await source.evaluate(b => document.activeElement === b));
      } else if (command === 'tab') {
        await page.keyboard.press('Tab');
        assert(await target.evaluate(b => document.activeElement === b && b.matches(':focus-visible')));
      } else assert.equal(command, 'ping');
      console.log(command);
    }
  } finally { await browser.close(); }
})().catch(e => { console.error(e.message); process.exitCode = 1; });
