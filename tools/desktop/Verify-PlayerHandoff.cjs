// Only the fixture-compiled desktop and a fresh verification root are accepted.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { createRequire } = require('node:module');
const { chromium } = createRequire(path.resolve(__dirname, '../../src/AccessRelayStudio/DesktopUi/package.json'))('@playwright/test');
const [endpoint, root, mode] = process.argv.slice(2);
assert(/^http:\/\/127\.0\.0\.1:\d+$/.test(endpoint));
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const until = async predicate => {
  const end = Date.now() + 25000;
  while (Date.now() < end) { const result = await predicate(); if (result) return result; await wait(125); }
  throw new Error('Player handoff timed out');
};

(async () => {
  const browser = await chromium.connectOverCDP(endpoint);
  try {
    const page = await until(() => browser.contexts().flatMap(c => c.pages()).find(p => p.url() === 'https://studio.accessrelay.test/index.html'));
    const invoke = (method, params = {}, protocol = 1) => page.evaluate(({ method, params, protocol }) => new Promise((resolve, reject) => {
      const id = crypto.randomUUID(), bridge = window.chrome.webview;
      const timer = setTimeout(() => { bridge.removeEventListener('message', receive); reject(new Error('Bridge timed out')); }, 15000);
      function receive({ data }) {
        if (data.type !== 'response' || data.id !== id) return;
        clearTimeout(timer); bridge.removeEventListener('message', receive);
        data.ok ? resolve(data.result) : reject(new Error(data.error));
      }
      bridge.addEventListener('message', receive);
      bridge.postMessage({ protocol, id, method, params });
    }), { method, params, protocol });
    const snapshot = () => invoke('app.bootstrap');
    const home = await snapshot();
    assert(home.settings.isVerification && home.settings.benchmarkTrace);
    assert.equal(path.relative(root, home.controller.profileDirectory), 'ControllerProfiles');
    assert(fs.readFileSync(path.join(home.settings.appDirectory, 'AccessRelayStudio.dll')).includes('PlaybackFixture'));
    const state = async () => {
      const s = await snapshot();
      assert(!s.controller.status.outputActive && !s.vision.xbox.controllerConnected);
      return s.vision.xbox;
    };
    if (mode === 'connect') {
      assert(!home.vision.xbox.connected && !home.settings.startupError);
      const began = performance.now();
      await page.getByRole('button', { name: 'Live Gameplay', exact: true }).click();
      await page.getByRole('button', { name: 'Detach', exact: true }).waitFor();
      const opened = performance.now();
      await invoke('vision.captureMode', { id: 'xbox' });
      await invoke('vision.xboxRefresh');
      const { consoles } = await state();
      const listed = performance.now();
      assert.equal(consoles.length, 1);
      assert.equal(consoles[0].name, 'Local verification player');
      await invoke('vision.xboxConnect');
      fs.writeFileSync(path.join(root, 'editor.json'), JSON.stringify({
        openMs: opened - began, listMs: listed - opened, connectionMs: performance.now() - listed
      }), { flag: 'wx' });
      return;
    }
    if (mode === 'recovered' || mode === 'restart') {
      const s = await state();
      assert(!s.connected && !s.controllerConnected && !s.statistics);
      if (mode === 'recovered') assert(!s.signedIn && !s.consoleId && s.consoles.length === 0);
      else {
        // The fixture store starts each fresh process with a synthetic refresh token.
        assert(s.signedIn);
        await invoke('app.nativeHome');
      }
      assert(!home.vision.status.session?.running && !home.settings.startupError);
      console.log('PASS editor recovered without stale playback, armed input or output');
      return;
    }
    const live = await until(async () => {
      const s = await state();
      return s.connected && s.statistics?.renderedFrames > 0 && s.statistics.decodedAudioBuffers > 0 && s.statistics;
    });
    await assert.rejects(invoke('app.bootstrap', {}, 999), /protocol is not supported/);
    await invoke('vision.xboxConnect');
    const after = await until(async () => {
      const s = await state();
      return s.connected && s.statistics?.renderedFrames > live.renderedFrames &&
        s.statistics.decodedAudioBuffers > live.decodedAudioBuffers && s.statistics;
    });
    assert.equal(live.width, 320); assert.equal(live.height, 180);
    console.log('PASS same live player progressed across editor handoff', live.renderedFrames, after.renderedFrames);
    if (['capture', 'editorStop', 'editorKey'].includes(mode)) {
      await invoke('vision.start', { loadModel: false });
      await until(async () => (await snapshot()).vision.status.session?.frames > 3);
      if (mode !== 'capture') {
        const button = page.getByRole('button', { name: 'Stop All', exact: true });
        if (mode === 'editorKey') await button.press('F9');
        else await button.click();
        await until(async () => {
          const s = await snapshot();
          return !s.vision.status.session?.running && !s.vision.xbox.connected &&
            !s.vision.xbox.statistics && !s.controller.status.outputActive && !s.vision.xbox.controllerConnected;
        });
      }
    }
    await invoke('app.nativeHome');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
