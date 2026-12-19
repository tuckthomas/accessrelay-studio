// Only the fixture-compiled desktop and a fresh verification root are accepted.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { createRequire } = require('node:module');
const { chromium } = createRequire(path.resolve(__dirname, '../../src/AccessRelayStudio/DesktopUi/package.json'))('@playwright/test');
const [endpoint, root, mode, addonTest] = process.argv.slice(2);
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
    if (mode === 'models') {
      await until(() => fs.existsSync(path.join(root, 'fixture-scanning')));
      assert.equal(home.vision.modelScanComplete, false);
      try {
        await invoke('vision.captureMode', { id: 'xbox' });
        await until(async () => (await state()).consoleId);
        await invoke('vision.xboxConnect');
        const live = (await snapshot()).vision;
        assert.notEqual(live.settings.captureSourceKey, home.vision.settings.captureSourceKey);
        assert.equal(live.modelScanComplete, false);
        fs.unlinkSync(path.join(root, 'fixture-hold-scan'));
        await until(async () => (await snapshot()).vision.modelScanComplete);
        assert((await state()).connected);
      } finally { await invoke('app.stopAll'); }
      return;
    }
    if (mode === 'restoreEditor') {
      assert(home.vision.xbox.direct && !home.vision.xbox.connected && !home.settings.startupError);
      await page.getByRole('button', { name: 'Live Gameplay', exact: true }).click();
      await until(async () => {
        const x = await state();
        return x.direct && x.signedIn && !x.discovering && x.consoleId === 'alternative' && !x.connected;
      });
      const picker = name => page.getByRole('combobox', { name, exact: true }).textContent();
      await until(async () => (await picker('Capture source')).includes('Direct Xbox Remote Play') &&
        (await picker('Xbox console')).includes('Second verification player') &&
        page.getByRole('button', { name: 'Connect Xbox', exact: true }).isEnabled());
      return;
    }
    if (mode === 'picker' || mode === 'choose' || mode === 'addon') {
      assert(!home.vision.xbox.direct && !home.vision.xbox.connected && !home.settings.startupError);
      const button = name => page.getByRole('button', { name, exact: true });
      const select = async (name, value) => {
        await page.getByRole('combobox', { name, exact: true }).click();
        await page.getByRole('option', { name: value }).click();
      };
      await button('Live Gameplay').click();
      if (mode === 'picker' || mode === 'addon') {
        const flag = (name, enabled) => {
          const file = path.join(root, 'fixture-' + name);
          if (enabled) fs.writeFileSync(file, '', { flag: 'wx' });
          else fs.unlinkSync(file);
        };
        const check = async predicate => until(async () => {
          const x = await state();
          return !x.discovering && predicate(x) && x;
        });
        const refresh = () => button('Refresh consoles').click();
        const connect = () => button('Connect Xbox').click();
        if (mode === 'addon') {
          try {
            assert(addonTest && path.isAbsolute(addonTest), 'Supply a trusted verification script.');
            await require(addonTest)({ root, home, page, button, select, flag, check, snapshot, until, connect, invoke });
          } catch (error) {
            await invoke('vision.diagnosticStop').catch(() => {});
            await invoke('app.stopAll').catch(() => {});
            throw error;
          }
          return;
        }
        flag('delay', true);
        await select('Capture source', 'Direct Xbox Remote Play');
        await page.getByText('Checking consoles…', { exact: true }).first().waitFor();
        await button('Cancel').click();
        await check(x => x.message === 'The operation was cancelled.' && !x.consoleId);
        flag('delay', false);
        flag('unavailable', true);
        await refresh();
        await page.getByText(/simulated network is unavailable|Xbox could not be reached/).first().waitFor();
        flag('unavailable', false);
        flag('empty', true);
        await refresh();
        await check(x => !x.consoleId && !x.consoles.length && x.message.includes('No home consoles'));
        flag('empty', false);
        flag('multiple', true);
        await refresh();
        await check(x => x.consoles.length === 2 && !x.consoleId);
        await select('Xbox console', 'Second verification player');
        await check(x => x.consoleId === 'alternative' && !x.message);
        flag('multiple', false);
        flag('reversed', true);
        await refresh();
        await check(x => x.consoleId === 'alternative' && x.consoles[0].id === 'alternative');
        // Exercise the production monotonic freshness window. No poll should
        // replace the selected row or start playback during this interval.
        flag('reversed', false);
        await wait(31000);
        const previous = await state();
        assert(previous.consoleId === 'alternative' && !previous.connected && !previous.discovering);
        await connect();
        await check(x => x.consoles.length === 1 && !x.consoleId && !x.connected);
        const saved = path.join(root, 'Preferences', 'last-xbox-console.sha256');
        assert.match(fs.readFileSync(saved, 'utf8'), /^[0-9a-f]{64}$/);
        flag('reversed', true);
        flag('watch-cut', true);
        flag('slow-close', true);
        await refresh();
        await check(x => x.consoleId === 'alternative');
        await connect();
        await check(x => x.connected && x.statistics?.renderedFrames > 0 && x.statistics.decodedAudioBuffers > 0);
        assert.match(fs.readFileSync(saved, 'utf8'), /^[0-9a-f]{64}$/);
        flag('cut', true);
        flag('release-error', true);
        await check(x => x.closing && !x.connected && !x.statistics && x.message === 'Closing Xbox Remote Play…');
        const interrupted = await check(x => !x.closing && !x.connected && !x.statistics && /choose connect/i.test(x.message));
        await page.getByText(interrupted.message, { exact: true }).first().waitFor();
        const optOut = await invoke('app.diagnostics.state');
        assert(!optOut.enabled && !optOut.failure && !optOut.performance);
        const manual = await invoke('app.diagnostics.preview', { kind: 'manual' });
        const data = JSON.parse(manual.json);
        assert.equal(data.playback.interruptions, 1);
        assert.equal(data.interfaceFailures, 0);
        // The failed release request must not replace the original media failure.
        assert(['mediaStalled', 'connectionLost', 'media', 'channelAssociation', 'channelSend', 'channelTransport']
          .includes(data.playback.lastInterruption));
        if (data.playback.lastInterruption === 'mediaStalled')
          assert.match(interrupted.message, /audio and video stopped arriving/i);
        await invoke('app.diagnostics.dismiss', { id: manual.id });
        assert(!fs.existsSync(path.join(root, 'Diagnostics', 'diagnostic-reports.json')));
        console.log('PASS retained the original interruption in a manual preview with nothing saved.');
        flag('release-error', false);
        flag('cut', false);
        flag('watch-cut', false);
        flag('slow-close', false);
        flag('reversed', false);
        await refresh();
        await check(x => x.consoles.length === 1 && !x.consoleId);
        await button('Sign out').click();
        await check(x => !x.signedIn && !x.consoleId && !x.consoles.length);
        assert(!fs.existsSync(saved));
        return;
      }
      await select('Capture source', 'Direct Xbox Remote Play');
      const initial = await until(async () => {
        const x = await state();
        return !x.discovering && x.consoles.length === 2 && x;
      });
      assert(initial.signedIn && !initial.consoleId && !initial.connected);
      await select('Xbox console', 'Second verification player');
      const saved = path.join(root, 'Preferences', 'last-xbox-console.sha256');
      await until(async () => (await state()).consoleId === 'alternative');
      assert.match(fs.readFileSync(saved, 'utf8'), /^[0-9a-f]{64}$/);
      await button('Connect Xbox').click();
      await until(async () => {
        const x = await state();
        return x.connected && x.consoleId === 'alternative' && x.statistics?.renderedFrames > 0 && x.statistics.decodedAudioBuffers > 0;
      });
      await button('Disconnect Xbox').click();
      await until(async () => !(await state()).connected);
      const digest = fs.readFileSync(saved, 'utf8');
      assert.match(digest, /^[0-9a-f]{64}$/);
      await select('Xbox console', 'Local verification player');
      const conflict = path.join(root, 'fixture-conflict');
      fs.writeFileSync(conflict, '', { flag: 'wx' });
      try {
        await button('Connect Xbox').click();
        await page.getByText(/Xbox reports another Remote Play session is active/).first().waitFor();
        assert.notEqual(fs.readFileSync(saved, 'utf8'), digest);
        assert(!(await state()).connected);
      } finally { fs.unlinkSync(conflict); }
      await select('Xbox console', 'Second verification player');
      await until(async () => (await state()).consoleId === 'alternative');
      assert.equal(fs.readFileSync(saved, 'utf8'), digest);
      return;
    }
    if (mode === 'connect') {
      assert(!home.vision.xbox.connected && !home.settings.startupError);
      const began = performance.now();
      await page.getByRole('button', { name: 'Live Gameplay', exact: true }).click();
      await page.getByRole('button', { name: 'Detach', exact: true }).waitFor();
      const opened = performance.now();
      await invoke('vision.captureMode', { id: 'xbox' });
      const { consoles } = await until(async () => {
        const x = await state();
        return !x.discovering && x.consoleId && x;
      });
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
        const button = page.getByRole('button', { name: 'Stop all', exact: true });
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
