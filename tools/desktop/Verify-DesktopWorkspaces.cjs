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
    const home = page.getByRole('heading', { name: 'Your workspace' });
    await home.waitFor();
    const { directory, trace } = await page.evaluate(() => new Promise((resolve, reject) => {
      const bridge = window.chrome.webview, id = crypto.randomUUID();
      const timer = setTimeout(() => reject(new Error('Bootstrap timeout')), 10000);
      function receive({ data }) {
        if (data.id !== id) return;
        clearTimeout(timer);
        bridge.removeEventListener('message', receive);
        resolve({
          directory: data.result?.settings?.isVerification ? data.result.controller.profileDirectory : null,
          trace: data.result?.settings?.benchmarkTrace
        });
      }
      bridge.addEventListener('message', receive);
      bridge.postMessage({ protocol: 1, id, method: 'app.bootstrap', params: {} });
    }));
    assert(directory && path.resolve(directory) === path.join(root, 'ControllerProfiles'));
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
    await button('Workspace').focus();
    await page.keyboard.press('Tab');
    assert(await button('Controller').evaluate(b => document.activeElement === b && b.matches(':focus-visible')));
    await page.keyboard.press('Enter');
    const viewer = page.frameLocator('iframe.controller-scene').getByRole('button', { name: 'Reset rotation and zoom' });
    await viewer.waitFor();
    await button('Workspace').click();
    await page.locator('iframe.controller-scene').waitFor({ state: 'detached' });
    await page.emulateMedia({ forcedColors: 'none', reducedMotion: 'no-preference' });
    await visit('Add-Ons', () => button('Open NBA 2K27').waitFor());
    await visit('Open NBA 2K27', async () => {
      await button('Back to Add-Ons').waitFor();
      await page.getByText(/Loading NBA 2K27 add-on/).waitFor({ state: 'hidden' });
      assert.equal(await button('Try loading the add-on again').count(), 0);
      assert(await page.evaluate(() => performance.getEntriesByType('resource').some(r => r.name.startsWith('https://plugins.accessrelay.test/'))));
    });
    await button('Back to Add-Ons').click();
    await visit('Live Gameplay', () => button('Detach').waitFor());
    await visit('Model Training', () => page.getByText('Training plugin', { exact: true }).first().waitFor());
    await visit('Voice', () => page.getByText('Your microphone', { exact: true }).first().waitFor());
    await visit('Settings', () => button('Switch navigation').waitFor());
    await visit('Workspace', () => home.waitFor());
    console.log(JSON.stringify({ visits }));
    const samples = [];
    for (let i = 0; i <= 20; i++) {
      if (i) {
        await button('Controller').click();
        await viewer.waitFor();
        await button('Workspace').click();
        await page.locator('iframe.controller-scene').waitFor({ state: 'detached' });
        await home.waitFor();
      }
      if (i % 5 === 0) {
        await client.send('HeapProfiler.collectGarbage');
        samples.push({ visits: i, ...await metrics() });
      }
    }
    await button('Stop All').click();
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
        const panel = document.querySelector('.workspace-resources .resource-status');
        return { top: Math.round(panel.getBoundingClientRect().top), height: innerHeight };
      });
      const initial = await counters();
      const content = page.locator('.app-main');
      const panel = page.locator('.resource-grid');
      // Constrain this verification viewport even on a tall desktop.
      await content.evaluate(el => { el.style.maxHeight = '420px'; el.scrollTop = 0; });
      await button('Workspace').focus();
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
      await button('Workspace').focus();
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
