// Development-only checks on a packaged isolated Studio. Store aggregate metrics only.
const assert = require('node:assert/strict');
const path = require('node:path');
const { createRequire } = require('node:module');
const { chromium } = createRequire(path.resolve(__dirname, '../../src/AccessRelayStudio/DesktopUi/package.json'))('@playwright/test');
const argument = name => process.argv[process.argv.indexOf(name) + 1];
const endpoint = argument('--endpoint');
assert.equal(new URL(endpoint).hostname, '127.0.0.1');
assert(process.argv.includes('--data-root'));
const root = path.resolve(argument('--data-root'));
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const recovery = process.argv.includes('--recovery-accessibility');
if (recovery) {
  assert(process.argv.includes('--isolated-browser'));
  require('./Benchmarks/VerifiedListener.cjs')(new URL(endpoint).port, argument('--isolated-browser'));
}

// Exercise the packaged renderer and the real Stop All acknowledgement. The preview
// intentionally has no native commands. No system display preferences are changed.
async function verifyRecovery(page, home, appDirectory) {
  const fs = require('node:fs');
  const moduleName = argument('--withheld-voice');
  assert(/^VoicePage-[\w-]+\.js$/.test(moduleName), 'Supply the withheld module from a disposable publication.');
  const candidate = path.join(root, 'Run');
  assert.equal(path.resolve(appDirectory), candidate);
  const source = path.join(root, moduleName);
  const destination = path.join(candidate, 'DesktopUi', 'assets', moduleName);
  assert.equal(fs.realpathSync(path.dirname(destination)), path.dirname(destination));
  assert.equal(fs.realpathSync(source), source);
  assert(!fs.existsSync(destination));
  const client = await page.context().newCDPSession(page);
  const key = 'accessrelay-switch-navigation-v1';
  assert.equal(await page.evaluate(key => localStorage.getItem(key), key), null, 'Use a new verification profile.');
  const target = page.locator('.scan-target');
  const confirmation = page.getByText('Playback, capture, voice, scripts and controller output stopped.', { exact: true });
  const select = async name => {
    const button = page.getByRole('button', { name, exact: true });
    for (let step = 0; step < 24; step++) {
      if (await button.evaluate(el => el.classList.contains('scan-target'))) {
        assert.equal(await target.count(), 1);
        assert(await button.evaluate(el => {
          const rect = el.getBoundingClientRect(), style = getComputedStyle(el);
          const center = document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2);
          return el === document.activeElement && !el.disabled && el.contains(center) &&
            rect.left >= 0 && rect.top >= 0 && rect.right <= innerWidth && rect.bottom <= innerHeight &&
            style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) > 0;
        }), 'The selected control must be focused, outlined and unobscured.');
        await page.keyboard.press('Space');
        return step;
      }
      await sleep(90); // Longer than the synthetic profile's 50 ms debounce.
      await page.keyboard.press('Enter');
    }
    throw new Error('Scanner did not reach ' + name);
  };
  try {
    await client.send('Emulation.setDeviceMetricsOverride', { width: 800, height: 600, deviceScaleFactor: 2, mobile: false });
    await page.emulateMedia({ forcedColors: 'active', reducedMotion: 'reduce' });
    await page.evaluate(key => localStorage.setItem(key, JSON.stringify({
      mode: 'step', source: 'keyboard', intervalMs: 300, debounceMs: 50,
      stepKey: 'Enter', activateKey: 'Space', step: 'dPadRight', activate: 'a'
    })), key);
    await page.reload();
    await home.waitFor();
    assert.deepEqual(await page.evaluate(() => [innerWidth, innerHeight, devicePixelRatio,
      matchMedia('(forced-colors: active)').matches, matchMedia('(prefers-reduced-motion: reduce)').matches]),
      [800, 600, 2, true, true]);
    await page.getByRole('button', { name: 'Dashboard', exact: true }).focus();
    assert(await page.evaluate(() => document.hasFocus() && !document.hidden), 'Keep verification Studio in front.');
    await page.keyboard.press('F8');
    await target.waitFor();
    const stepsToVoice = await select('Audio & Captions');
    const retry = page.getByRole('button', { name: 'Try opening this workspace again' });
    await retry.waitFor();
    assert.equal(await page.getByText('Your microphone', { exact: true }).count(), 0);
    const stepsToStop = await select('Stop All');
    await confirmation.waitFor({ state: 'attached' });
    await target.waitFor({ state: 'detached' });
    console.log(JSON.stringify({ stepsToVoice, stepsToStop, acknowledged: true }));

    // Restore the missing file in this disposable publication only. Exercise
    // Retry in the same document, then use a fresh default scanning profile.
    fs.writeFileSync(destination, fs.readFileSync(source), { flag: 'wx' });
    await retry.click();
    await page.getByText('Your microphone', { exact: true }).first().waitFor();
    console.log('PASS Voice recovered in place after restoring the local file.');
    await page.evaluate(key => localStorage.removeItem(key), key);
    await page.reload();
    await home.waitFor();
    await page.getByRole('button', { name: 'Audio & Captions', exact: true }).click();
    await page.getByText('Your microphone', { exact: true }).first().waitFor();
    assert.equal(await confirmation.count(), 0);
    await page.keyboard.press('F8');
    await target.waitFor();
    const first = await target.getAttribute('aria-label');
    assert(first);
    await page.waitForFunction(first => {
      const current = document.querySelector('.scan-target');
      return current && current === document.activeElement && current.getAttribute('aria-label') !== first;
    }, first);
    await page.keyboard.press('F9');
    await confirmation.waitFor({ state: 'attached' });
    await target.waitFor({ state: 'detached' });
    console.log('SUCCESS Packaged two-switch recovery and automatic scanning stopped through the native bridge at 2x with forced colors and reduced motion.');
  } finally {
    await page.evaluate(key => localStorage.removeItem(key), key);
    await page.emulateMedia({ forcedColors: null, reducedMotion: null });
    await client.send('Emulation.clearDeviceMetricsOverride');
    await client.detach();
  }
}

(async () => {
  const browser = await chromium.connectOverCDP(endpoint);
  try {
    const deadline = Date.now() + 20000;
    let page;
    do {
      page = browser.contexts().flatMap(c => c.pages()).find(p => p.url() === 'https://studio.accessrelay.test/index.html');
      if (!page) await sleep(100);
    } while (!page && Date.now() < deadline);
    assert(page, 'Studio workspace was unavailable');
    page.setDefaultTimeout(10000);
    const home = page.getByRole('heading', { name: 'Dashboard' });
    await home.waitFor();
    const { directory, trace, appDirectory, addonTitle } = await page.evaluate(() => new Promise((resolve, reject) => {
      const bridge = window.chrome.webview, id = crypto.randomUUID();
      const timer = setTimeout(() => reject(new Error('Bootstrap timeout')), 10000);
      function receive({ data }) {
        if (data.id !== id) return;
        clearTimeout(timer);
        bridge.removeEventListener('message', receive);
        resolve({
          directory: data.result?.settings?.isVerification ? data.result.controller.profileDirectory : null,
          appDirectory: data.result?.settings?.appDirectory,
          addonTitle: data.result?.vision?.plugins?.find(plugin => data.result.gamePlugins?.some(descriptor => descriptor.id === plugin.id))?.name,
          trace: data.result?.settings?.benchmarkTrace
        });
      }
      bridge.addEventListener('message', receive);
      bridge.postMessage({ protocol: 1, id, method: 'app.bootstrap', params: {} });
    }));
    assert(directory && path.resolve(directory) === path.join(root, 'ControllerProfiles'));
    if (recovery) {
      await verifyRecovery(page, home, appDirectory);
      return;
    }
    if (process.argv.includes('--traffic'))
      assert(trace, 'Start the isolated host with ACCESSRELAY_BENCHMARK_TRACE before measuring render counts.');
    const client = await page.context().newCDPSession(page);
    await client.send('Performance.enable');
    const metrics = async () => {
      const { metrics } = await client.send('Performance.getMetrics');
      const map = Object.fromEntries(metrics.map(m => [m.name, m.value]));
      return { frames: map.Frames, documents: map.Documents, listeners: map.JSEventListeners,
        nodes: map.Nodes, heapBytes: map.JSHeapUsedSize };
    };
    const button = name => page.getByRole('button', { name, exact: true });
    const visits = {};
    const visit = async (name, ready) => {
      const start = performance.now();
      await button(name).click();
      await ready();
      visits[name] ??= Math.round(performance.now() - start);
    };
    const timing = {};
    client.on('Tracing.dataCollected', ({ value }) => {
      for (const event of value) {
        if (event.ph !== 'X' || !/^(v8\.(parse|compile)|V8\.(Parse|Compile)|ParseHTML)/.test(event.name)) continue;
        timing[event.name] = (timing[event.name] || 0) + event.dur;
      }
    });
    const traced = new Promise(resolve => client.once('Tracing.tracingComplete', resolve));
    await client.send('Tracing.start', { categories: 'devtools.timeline,v8,disabled-by-default-v8.compile', transferMode: 'ReportEvents' });
    await page.reload({ waitUntil: 'load' });
    await home.waitFor();
    await client.send('Tracing.end');
    await Promise.race([traced, sleep(3000)]);
    const navigation = await page.evaluate(() => {
      const resources = performance.getEntriesByType('resource');
      const scripts = resources.filter(item => item.name.endsWith('.js'));
      return { requests: resources.length, scripts: scripts.length, elapsedMs: Math.round(performance.now()),
        editorRequested: resources.some(item => /ControllerPage|VisionPage|GameplayPreview|TrainingJobsPanel|VoicePage|MarketplacePage|SettingsPage|GameAddonPage|scene\.accessrelay|plugins\.accessrelay/.test(item.name)) };
    });
    assert(!navigation.editorRequested && navigation.scripts > 0);
    console.log(JSON.stringify({ navigation, traceMicroseconds: timing }));
    await page.emulateMedia({ forcedColors: 'active', reducedMotion: 'reduce' });
    await button('Dashboard').focus();
    await page.keyboard.press('Tab');
    assert(await button('Controller').evaluate(b => document.activeElement === b && b.matches(':focus-visible')));
    await page.keyboard.press('Enter');
    const viewer = page.frameLocator('iframe.controller-scene').getByRole('button', { name: 'Reset rotation and zoom' });
    await viewer.waitFor();
    await button('Dashboard').click();
    await page.locator('iframe.controller-scene').waitFor({ state: 'detached' });
    await page.emulateMedia({ forcedColors: 'none', reducedMotion: 'no-preference' });
    assert(addonTitle, 'Include an installed add-on in this workspace fixture.');
    const openAddon = 'Open ' + addonTitle;
    await visit('Add-ons', () => button(openAddon).waitFor());
    await visit(openAddon, async () => {
      await button('Back to Add-ons').waitFor();
      await page.getByText('Loading ' + addonTitle + ' add-on').waitFor({ state: 'hidden' });
      assert.equal(await button('Try loading the add-on again').count(), 0);
      assert(await page.evaluate(() => performance.getEntriesByType('resource').some(r => r.name.startsWith('https://plugins.accessrelay.test/'))));
    });
    await button('Back to Add-ons').click();
    await visit('Capture', () => button('Detach').waitFor());
    await visit('Model Training', () => page.getByText('Training add-on', { exact: true }).first().waitFor());
    await visit('Audio & Captions', () => page.getByText('Your microphone', { exact: true }).first().waitFor());
    await visit('Settings', () => button('Switch navigation').waitFor());
    await visit('Dashboard', () => home.waitFor());
    console.log(JSON.stringify({ visits }));
    const samples = [];
    for (let i = 0; i <= 20; i++) {
      if (i) {
        await button('Controller').click();
        await viewer.waitFor();
        await button('Dashboard').click();
        await page.locator('iframe.controller-scene').waitFor({ state: 'detached' });
        await home.waitFor();
      }
      if (i % 5 === 0) {
        await client.send('HeapProfiler.collectGarbage');
        samples.push({ visits: i, ...await metrics() });
      }
    }
    await page.keyboard.press('F9');
    if (process.argv.includes('--traffic')) {
      const counters = () => page.evaluate(() => new Promise((resolve, reject) => {
        const bridge = window.chrome.webview, id = crypto.randomUUID();
        const timeout = setTimeout(() => { bridge.removeEventListener('message', receive); reject(new Error('Counters timeout')); }, 5000);
        function receive({ data }) {
          if (data.id !== id) return;
          clearTimeout(timeout); bridge.removeEventListener('message', receive);
          if (!data.ok) { reject(new Error('Could not read counters')); return; }
          const { system, settings } = data.result;
          resolve({ sampling: system.isSampling, count: system.samplesCollected, enabled: settings.resourceMonitoringEnabled });
        }
        bridge.addEventListener('message', receive);
        bridge.postMessage({ id, protocol: 1, method: 'app.bootstrap', params: { home: true } });
      }));
      const waitForMonitor = async running => {
        for (let i = 0; i < 25; i++) {
          const state = await counters();
          if (state.sampling === running) return state;
          await sleep(150);
        }
        throw new Error('Resource monitor did not follow viewport visibility');
      };
      const viewport = await page.evaluate(() => {
        const panel = document.querySelector('.dashboard-resources .resource-status');
        return { top: Math.round(panel.getBoundingClientRect().top), height: innerHeight };
      });
      const initial = await counters();
      const content = page.locator('.app-main');
      const panel = page.locator('.resource-grid');
      // Constrain this verification viewport even on a tall desktop.
      await content.evaluate(el => { el.style.maxHeight = '420px'; el.scrollTop = 0; });
      await button('Dashboard').focus();
      const paused = await waitForMonitor(false);
      await sleep(1250);
      assert.equal((await counters()).count, paused.count);
      assert(paused.enabled);
      await panel.scrollIntoViewIfNeeded();
      const active = await waitForMonitor(true);
      await sleep(1400);
      const next = await counters();
      assert(next.sampling && next.count > active.count);
      await content.evaluate(el => { el.scrollTop = 0; });
      await waitForMonitor(false);
      await button('Resource monitoring').focus();
      await waitForMonitor(true);
      await button('Dashboard').focus();
      await content.evaluate(el => { el.style.removeProperty('max-height'); });
      await panel.scrollIntoViewIfNeeded();
      await waitForMonitor(true);
      console.log(JSON.stringify({ viewport, initial, paused, active, next }));
      console.log('SUCCESS Offscreen counters paused, visible and keyboard controls resumed with preference unchanged.');
      // Count React commits in the isolated window without one extra bridge post per render.
      for (const enabled of [true, false]) {
        const result = await page.evaluate(async enabled => {
          const bridge = window.chrome.webview;
          const id = crypto.randomUUID();
          await new Promise((resolve, reject) => {
            const timer = setTimeout(() => reject(new Error('Monitoring timeout')), 5000);
            function response({ data }) {
              if (data.id !== id) return;
              bridge.removeEventListener('message', response);
              clearTimeout(timer);
              if (data.ok) resolve(); else reject(new Error('Could not switch monitoring'));
            }
            bridge.addEventListener('message', response);
            bridge.postMessage({ id, protocol: 1, method: 'app.resourceMonitoringSet', params: { enabled } });
          });
          await new Promise(resolve => setTimeout(resolve, 300));
          const counts = { status: 0, snapshot: 0, response: 0, renders: 0 };
          const render = () => { counts.renders++; };
          const observe = ({ data }) => { if (Object.hasOwn(counts, data.type)) counts[data.type]++; };
          window.addEventListener('accessrelay-benchmark-commit', render);
          bridge.addEventListener('message', observe);
          const begin = Date.now();
          await new Promise(resolve => setTimeout(resolve, 15000));
          const end = Date.now();
          bridge.removeEventListener('message', observe);
          window.removeEventListener('accessrelay-benchmark-commit', render);
          return { enabled, begin, end, ...counts };
        }, enabled);
        console.log(JSON.stringify({ traffic: result }));
        assert(result.renders > 0 && result.snapshot > 0);
        if (enabled) assert(result.status >= 12, 'Visible counters failed to update.');
        else {
          const disabled = await counters();
          assert(!disabled.sampling && !disabled.enabled, 'Disabled monitoring remained active.');
        }
      }
    }
    await client.detach();
    console.log(JSON.stringify({ samples }));
    console.log('SUCCESS Packaged offline workspaces, installed game, keyboard focus, forced colors, reduced motion and twenty viewer returns.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
