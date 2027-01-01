// Native integration verification. Refuses normal user-data sessions before any mutation.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');
const { createRequire } = require('node:module');
const { spawn } = require('node:child_process');
const frontendRequire = createRequire(path.resolve(__dirname, '../../src/AccessRelayStudio/DesktopUi/package.json'));
const { chromium } = frontendRequire('@playwright/test');
const argument = (name, fallback = '') => { const index = process.argv.indexOf(name); return index >= 0 ? process.argv[index + 1] : fallback; };
const endpoint = argument('--endpoint', 'http://127.0.0.1:9339');
const dataRoot = path.resolve(argument('--data-root'));
const sourceHelper = argument('--source-helper');
const roundTrip = argument('--playback-roundtrip');
const rustEngine = process.argv.includes('--rust-engine');
if (rustEngine) {
  assert(sourceHelper && !roundTrip && !process.argv.includes('--damaged'),
    'The Rust lifecycle check requires --source-helper and a clean isolated fixture.');
}
if (roundTrip) require('./Benchmarks/VerifiedListener.cjs')(new URL(endpoint).port, argument('--browser-pid'));
assert(argument('--data-root'), 'Provide the isolated verification data root explicitly.');
assert(['127.0.0.1', 'localhost'].includes(new URL(endpoint).hostname), 'Only a local verification host is supported.');

(async () => {
  const browser = await chromium.connectOverCDP(endpoint);
  let page;
  const startupDeadline = Date.now() + 20000;
  do {
    page = browser.contexts().flatMap(context => context.pages()).find(page => page.url() === 'https://studio.accessrelay.test/index.html');
    if (page) break;
    await new Promise(resolve => setTimeout(resolve, 100));
  } while (Date.now() < startupDeadline);
  if (!page) { await browser.close(); throw new Error('The local native desktop interface did not finish opening.'); }
  let safeSession = false, sourceProcess;
  const passed = [];
  const command = (method, params = {}, protocol = 1) => page.evaluate(({ method, params, protocol }) => new Promise((resolve, reject) => {
    const bridge = window.chrome?.webview;
    if (!bridge) { reject(new Error('The native bridge is unavailable.')); return; }
    const id = 'verification-' + crypto.randomUUID();
    const timeout = setTimeout(() => { bridge.removeEventListener('message', receive); reject(new Error(method + ' timed out.')); }, 20000);
    function receive(event) {
      const value = event.data;
      if (value?.type !== 'response' || value.id !== id) return;
      clearTimeout(timeout); bridge.removeEventListener('message', receive);
      value.ok ? resolve(value.result) : reject(new Error(value.error));
    }
    bridge.addEventListener('message', receive);
    bridge.postMessage({ protocol, id, method, params });
  }), { method, params, protocol });
  const snapshot = () => command('app.bootstrap');
  const group = label => { passed.push(label); console.log('SUCCESS: ' + label); };
  const until = async predicate => {
    const began = Date.now();
    while (Date.now() - began < 12000) { const value = await predicate(); if (value) return value; await new Promise(resolve => setTimeout(resolve, 100)); }
    throw new Error('The expected native state did not arrive.');
  };
  try {
    const initial = await snapshot();
    assert(initial.settings.isVerification === true, 'Refusing to mutate a normal user-data session.');
    const relative = path.relative(dataRoot, path.resolve(initial.controller.profileDirectory));
    assert(relative && !relative.startsWith('..') && !path.isAbsolute(relative), 'The native data folder is outside the supplied isolated root.');
    if (rustEngine) {
      assert.equal(initial.settings.experimental, true, 'Expected the isolated Experimental build.');
      assert(!initial.settings.startupError, 'Experimental startup failed.');
    }
    assert.equal(initial.controller.status.outputActive, false);
    assert.equal(initial.controller.status.scriptsEnabled, false);
    assert.equal(initial.voice.status.isRunning, false);
    assert(!initial.vision.status.session?.running);
    safeSession = true;
    group('Native startup preserves stopped controller, microphone and capture state.');
    if (rustEngine) {
      await until(async () => (await snapshot()).controller.status.engine === 'rust');
      group('Experimental controller published a current snapshot with live output disabled.');
    }
    if (roundTrip) {
      assert.deepEqual(relative, 'ControllerProfiles');
      assert(fs.existsSync(path.join(dataRoot, 'fixture-rollback')));
      const fixture = require('./GameFixture.cjs')(initial);
      const setupName = 'Local rollback verification';
      const scriptName = 'Unbound playback test';
      assert(['seed', 'read'].includes(roundTrip));
      if (roundTrip === 'seed') {
        assert(!initial.controller.profiles.some(p => p.name === setupName));
        await command('controller.profileCreate', { name: setupName });
        await command('controller.deadzoneSave', { leftPercent: 9, rightPercent: 12 });
        await command('controller.luaSave', { script: { id: randomUUID(), name: scriptName, source: 'wait(80)' } });
      }
      const setup = (await snapshot()).controller;
      assert.equal(setup.activeProfile.name, setupName);
      assert.equal(setup.deadzone.leftPercent, 9);
      assert.equal(setup.deadzone.rightPercent, 12);
      const script = setup.activeProfile.luaScripts.find(s => s.name === scriptName);
      assert(script && !setup.activeProfile.bindings.some(b => b.luaScriptId === script.id));
      assert.equal((await command('controller.luaGet', { id: script.id })).source, 'wait(80)');
      await command('vision.pluginSelect', { id: fixture.gameId });
      const vision = (await snapshot()).vision;
      assert.equal(vision.selectedProfile.name, 'Local playback qualification');
      fixture.check(vision.selectedProfile);
      if (roundTrip === 'seed') {
        await command('vision.settingsSave', { settings: { ...vision.settings, correctionMs: -7, tempoCorrectionMs: 3 } });
      }
      const saved = await snapshot();
      assert.equal(saved.vision.settings.correctionMs, -7);
      assert.equal(saved.vision.settings.tempoCorrectionMs, 3);
      assert.equal(saved.vision.settings.modelManifestPath, '');
      assert(!saved.vision.status.session?.running && !saved.vision.xbox.connected && !saved.vision.xbox.controllerConnected);
      assert(!saved.controller.status.outputActive && !saved.controller.status.scriptsEnabled);
      group('Verified add-on, selected profile, correction, controller profile, deadzones, unbound Lua and inactive output.');
      return;
    }
    // An older release can accept commands the new host refuses. Keep the
    // rollback driver offline and exercise both guards on the new host here.
    await assert.rejects(command('vision.captureMode', { id: 'xbox' }), /does not access Xbox accounts/);
    await assert.rejects(command('app.bootstrap', {}, 999), /protocol is not supported/);
    const home = await command('app.bootstrap', { home: true });
    assert.equal(home.preparedPage, 'dashboard');
    assert.equal(home.controller.activeProfile.id, initial.controller.activeProfile.id);
    assert(!home.controller.profiles && !home.vision.sources && !home.gamePlugins);
    if (process.argv.includes('--damaged')) {
      assert.match(initial.controller.status.message, /Some saved setups could not be read/);
      assert.equal(home.controller.status.scriptsEnabled, false);
      assert.equal(home.controller.status.outputActive, false);
      assert.equal(home.settings.resourceMonitoringEnabled, false);
      await command('app.stopAll');
      const after = await snapshot();
      assert.equal(after.controller.status.scriptsEnabled, false);
      assert.equal(after.controller.status.outputActive, false);
      group('Damaged profile warning, paused scripts and disabled output before and after Stop All.');
      return;
    }
    await command('app.page', { page: 'dashboard', visible: false });
    // Ignore a prior update, then require the host to restore the current state on visibility.
    await page.evaluate(() => {
      const bridge = window.chrome.webview;
      function observe({ data }) {
        if (data.type !== 'snapshot') return;
        bridge.removeEventListener('message', observe);
        window.resumedPage = data.state.preparedPage;
      }
      bridge.addEventListener('message', observe);
    });
    await command('app.page', { page: 'dashboard', visible: true });
    await page.waitForFunction(() => window.resumedPage === 'dashboard', undefined, { timeout: 1500 });
    await assert.rejects(command('app.page', { page: 'missing-page' }), /available page/);
    await command('app.page', { page: 'controller', visible: true });
    const prepared = await snapshot();
    assert.equal(prepared.preparedPage, 'controller');
    assert.equal(prepared.controller.activeProfile.id, home.controller.activeProfile.id);
    await command('app.page', { page: 'dashboard', visible: true });
    group('Minimal Home, visibility recovery before the periodic snapshot, rejected page and navigation retry.');

    await command('controller.profileCreate', { name: 'Synthetic bridge verification' });
    let state = await snapshot();
    const setupId = state.controller.activeProfile.id;
    await command('controller.profileRename', { name: 'Synthetic controller setup' });
    const script = { id: randomUUID(), name: 'Synthetic Lua check', source: 'output.button("A", true)\nwait(20)\noutput.release("A")' };
    await command('controller.luaValidate', { source: script.source });
    await assert.rejects(command('controller.luaValidate', { source: 'function broken(' }));
    await command('controller.luaSave', { script });
    await command('controller.bindingSave', { control: 'a', script: 'lua', enabled: true, consume: false, luaScriptId: script.id });
    assert.equal((await command('controller.luaGet', { id: script.id })).source, script.source);
    state = await snapshot();
    assert.equal(state.controller.activeProfile.bindings.find(item => item.control === 'a').luaScriptId, script.id);
    assert.equal(state.controller.status.scriptsEnabled, false);
    const stored = JSON.parse(fs.readFileSync(path.join(initial.controller.profileDirectory, setupId.replaceAll('-', '') + '.json'), 'utf8'));
    assert.equal(stored.profile.name, 'Synthetic controller setup');
    assert.equal(stored.profile.luaScripts[script.id].source, script.source);
    group('Native controller setup, Lua validation/persistence, mappings and paused scripts.');

    // Seed only the verified isolated folder, using the application's actual persisted contract.
    const recordingId = randomUUID(), fixtureId = randomUUID();
    const empty = { buttons: 0, leftTrigger: 0, rightTrigger: 0, leftX: 0, leftY: 0, rightX: 0, rightY: 0 };
    const fixture = { id: fixtureId, name: 'Synthetic recording fixture', scriptsEnabled: false,
      bindings: { b: { script: 'recorded', recordingId, enabled: true, consume: true } },
      timings: {},
      recordings: { [recordingId]: { id: recordingId, name: 'Synthetic sweep', channels: 'rightStick', durationMs: 400,
        frames: [0, 100, 200, 300].map((timeMs, index) => ({ timeMs, state: { ...empty, rightY: [-32767, 0, 32767, 0][index] } })) } }, luaScripts: {} };
    fs.writeFileSync(path.join(initial.controller.profileDirectory, fixtureId.replaceAll('-', '') + '.json'), JSON.stringify({ version: 3, profile: fixture }), { flag: 'wx' });
    await command('controller.profileSelect', { id: fixtureId });
    const migrated = (await snapshot()).controller.activeProfile;
    const replay = await command('controller.luaGet', { id: recordingId });
    assert(replay.source.includes('output.replay(400,'));
    assert(replay.source.includes('0,0,-32767\n') && replay.source.includes('200,0,32767\n'));
    assert.equal(migrated.bindings.find(b => b.control === 'b').luaScriptId, recordingId);
    if (rustEngine) assert.equal(initial.controller.limits.maximumRecordingMs, 15000);
    const duration = rustEngine ? 15000 : 450;
    const edited = { ...replay, source: replay.source.replace('output.replay(400,', 'output.replay(' + duration + ',').replace('0,0,-32767\n', '0,1000,-32767\n') };
    await command('controller.luaSave', { script: edited });
    assert.equal((await command('controller.luaGet', { id: recordingId })).source, edited.source);
    await assert.rejects(command('controller.luaSave', { script: { ...edited, source: 'function broken(' } }));
    assert.equal((await command('controller.luaGet', { id: recordingId })).source, edited.source);
    const copy = { ...edited, id: randomUUID(), name: 'Synthetic copy' };
    await command('controller.luaSave', { script: copy });
    await command('controller.luaDelete', { id: copy.id });
    await assert.rejects(command('controller.luaGet', { id: copy.id }));
    group('Legacy binding and full-amplitude recording migration, retiming, edits, rejected writes and duplicate removal.');

    const scenario = require('./GameFixture.cjs')(initial);
    await command('vision.pluginSelect', { id: scenario.gameId });
    await command('vision.profileSave', { profile: scenario.profile('Synthetic UI profile') });
    state = await snapshot();
    scenario.check(state.vision.selectedProfile);
    await command('vision.settingsSave', { settings: { ...state.vision.settings, executionProvider: 'cpu' } });
    await assert.rejects(command('vision.armedSet', { armed: true }), /Start gameplay capture/);
    group('Add-on profile fields, native CPU setting and unvalidated-assistance rejection.');

    if (sourceHelper) {
      assert.equal(path.basename(sourceHelper).toLowerCase(), 'windowsverification.exe');
      // WGC requires a visible source; windowsHide hides the helper's first native window.
      sourceProcess = spawn(sourceHelper, ['--preview-source'], { windowsHide: false, stdio: 'ignore' });
      const source = await until(async () => {
        assert(sourceProcess.exitCode === null, 'The synthetic source helper exited before a window appeared.');
        await command('vision.sourceRefresh');
        return (await snapshot()).vision.sources.find(item => item.title === 'AccessRelay synthetic preview source'
          && (!rustEngine || item.processId === sourceProcess.pid));
      });
      await command('vision.sourceSelect', { id: source.id });
      await command('app.page', { page: 'vision', visible: true });
      await command('vision.start', { loadModel: false });
      if (rustEngine) {
        const observe = (prior = 0) => until(async () => {
          const { controller, vision } = await snapshot();
          assert.equal(controller.status.outputActive, false);
          assert.equal(controller.status.scriptsEnabled, false);
          const { session, performance } = vision.status;
          if (session?.captureFailed) throw new Error(session.message);
          if (!session?.running || !(session.frames >= 2) || !performance?.totalFrames
              || !(performance.measurementGeneration > prior)) return false;
          assert.equal(controller.status.engine, 'rust');
          assert.equal(session.canArm, false);
          assert.equal(performance.nativeEngine, true);
          assert.equal(performance.armed, false);
          assert.equal(performance.windowAllocatedBytes, null);
          assert.equal(performance.windowGen0Collections, null);
          assert.equal(performance.windowGen1Collections, null);
          assert.equal(performance.windowGen2Collections, null);
          return performance.measurementGeneration;
        });
        const generation = await observe();
        await command('vision.armedSet', { armed: false });
        await command('controller.stopAll');
        await until(async () => {
          const { controller, vision, voice } = await snapshot();
          assert.equal(controller.status.outputActive, false);
          assert.equal(controller.status.scriptsEnabled, false);
          assert.equal(voice.status.isRunning, false);
          return !vision.status.stopping && !vision.status.session?.running && !vision.status.session?.canArm;
        });
        await command('vision.start', { loadModel: false, armed: false });
        await observe(generation);
        group('Rust window capture, absent managed counters, disarm, Stop All and restart through desktop commands.');
      }
      const preview = await until(async () => (await snapshot()).vision.status.preview);
      const media = await page.evaluate(async url => {
        const response = await fetch(url), bytes = new Uint8Array(await response.arrayBuffer());
        const image = await createImageBitmap(new Blob([bytes], { type: response.headers.get('content-type') }));
        return { status: response.status, first: [...bytes.slice(0, 2)], width: image.width, height: image.height };
      }, preview.url);
      assert.equal(media.status, 200); assert.deepEqual(media.first, [66, 77]); assert(media.width > 100 && media.width <= 960);
      const frozen = await command('vision.freeze');
      await command('vision.layoutSave', { token: frozen.token, player: { left: .25, top: .2, width: .4, height: .6 },
        layout: { ...frozen.layout, hudName: 'Synthetic HUD', gameBuild: 'UI verification only', shotCategory: 'Mixed / unclassified',
          purpose: 'meterSupervisedTraining', gameplayRegion: { left: 0, top: 0, width: 1, height: 1 },
          meterRegion: { left: .7, top: .2, width: .15, height: .5 }, feedbackRegion: { left: .1, top: .05, width: .6, height: .12 } } });
      state = await snapshot(); assert.equal(state.vision.settings.trainingCapture.configured, true);
      assert.equal(state.vision.settings.trainingCapture.sourceWidth, frozen.sourceWidth);
      group('Actual synthetic-window WGC, intercepted binary preview decoded by WebView2, frozen layout and saved source geometry.');
      sourceProcess.kill(); sourceProcess = null;
      await until(async () => { await command('vision.sourceRefresh'); return (await snapshot()).vision.selectedSourceId === ''; });
      assert.equal((await snapshot()).vision.settings.trainingCapture.configured, false);
      group('Closed-source removal and capture-layout invalidation.');
    }
    await command('controller.profileSelect', { id: setupId });
    await command('controller.profileDelete', { id: fixtureId });
    console.log(JSON.stringify({ version: initial.version, passed, scope: 'Isolated native bridge and synthetic images. No live microphone, virtual output, trained model or gameplay accuracy was exercised.' }, null, 2));
  } finally {
    if (safeSession) { try { await command('app.stopAll'); } catch {} }
    sourceProcess?.kill();
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
