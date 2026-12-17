// Drives only a verification host with the compiled-in synthetic account.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { randomUUID } = require('node:crypto');
const { createRequire } = require('node:module');
const { chromium } = createRequire(path.resolve(__dirname, '../../../src/AccessRelayStudio/DesktopUi/package.json'))('@playwright/test');
const [port, pid, root, duration, route, results, failure] = process.argv.slice(2);
require('./VerifiedListener.cjs')(port, pid);
const seconds = Number(duration);
assert(Number.isInteger(seconds) && seconds >= 30 && seconds <= 900);
assert(['auto', 'cpu'].includes(route) && fs.existsSync(path.join(root, 'fixture-hd')));
fs.writeFileSync(results, '', { flag: 'wx' });
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const until = async (name, f, timeout = 20000) => {
  const deadline = performance.now() + timeout;
  while (performance.now() < deadline) {
    const v = await f();
    if (v) return v;
    await wait(100);
  }
  throw new Error('Timed out waiting for ' + name);
};
const log = (stage, values = {}) => {
  fs.appendFileSync(results, JSON.stringify({ utc: new Date().toISOString(), stage, route, ...values }) + '\n');
};
const invoke = (page, method, params = {}) => page.evaluate(({ method, params }) => new Promise((resolve, reject) => {
  const bridge = window.chrome.webview, id = crypto.randomUUID();
  const timeout = setTimeout(() => { bridge.removeEventListener('message', receive); reject(new Error(method + ' timeout')); }, 30000);
  function receive({ data }) {
    if (data.type !== 'response' || data.id !== id) return;
    clearTimeout(timeout); bridge.removeEventListener('message', receive);
    data.ok ? resolve(data.result) : reject(new Error(data.error));
  }
  bridge.addEventListener('message', receive);
  bridge.postMessage({ protocol: 1, id, method, params });
}), { method, params });

(async () => {
  const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
  let verified = false, page;
  try {
    const pages = () => browser.contexts().flatMap(c => c.pages());
    page = pages().find(p => p.url() === 'https://studio.accessrelay.test/index.html');
    assert(page);
    page.setDefaultTimeout(10000);
    const command = (method, params) => invoke(page, method, params);
    const snapshot = async () => {
      const s = await command('app.bootstrap');
      assert(!s.controller.status.outputActive && !s.vision.xbox.controllerConnected);
      return s;
    };
    const home = await snapshot();
    assert(home.settings.isVerification && home.settings.benchmarkTrace && !home.settings.startupError);
    assert.equal(path.relative(root, home.controller.profileDirectory), 'ControllerProfiles');
    assert(fs.readFileSync(path.join(home.settings.appDirectory, 'AccessRelayStudio.dll')).includes('PlaybackFixture'));
    verified = true;
    await command('app.xboxColorConversionSet', { forceCpu: route === 'cpu' });
    assert.equal((await snapshot()).settings.xboxCpuConversion, route === 'cpu');
    const nba = home.controller.trainerPacks.find(pack => pack.manifest.id === 'nba2k27');
    assert(nba);
    await command('vision.pluginSelect', { id: nba.manifest.gameId });
    await command('vision.profileSave', { profile: { id: randomUUID(), name: 'Local playback qualification',
      heightInches: 78, threePointRating: 84, base: 'Synthetic base', upperRelease1: 'Synthetic upper one',
      upperRelease2: 'Synthetic upper two', usesShotMeter: true, meterReleaseType: 'Synthetic cue',
      shotSpeed: 4, release1Percent: 35, cameraView: '2K' } });
    assert.equal((await snapshot()).vision.selectedProfile.release2Percent, 65);
    log('home');
    const opened = performance.now();
    const button = name => page.getByRole('button', { name, exact: true });
    await button('Live Gameplay').click();
    await button('Detach').waitFor();
    log('live-gameplay', { elapsedMs: performance.now() - opened });
    await command('vision.captureMode', { id: 'xbox' });
    const list = await until('automatic console discovery', async () => {
      const xbox = (await snapshot()).vision.xbox;
      return !xbox.discovering && xbox.consoleId && xbox.consoles;
    });
    assert.equal(list.length, 1); assert.equal(list[0].name, 'Local verification player');
    log('console', { elapsedMs: performance.now() - opened });
    const connect = async () => {
      const began = performance.now();
      log('connect');
      await command('vision.xboxConnect');
      log('handshake', { elapsedMs: performance.now() - began });
      const live = await until('first reported video and audio', async () => {
        const x = (await snapshot()).vision.xbox;
        return x.connected && x.statistics?.renderedFrames > 0 && x.statistics.decodedAudioBuffers > 0 && x.statistics;
      });
      assert.equal(live.width, 1920); assert.equal(live.height, 1080);
      log('reported', { elapsedMs: performance.now() - began, rendered: live.renderedFrames, buffers: live.decodedAudioBuffers });
      return live;
    };
    await connect();
    let oldVideo, oldAudio, lastAdvance = performance.now(), lastAudio = lastAdvance;
    let oldFrames = 0, lastCapture = lastAdvance;
    let started = performance.now();
    let phase = 'playback', viewer;
    const checkPreview = async (target, name) => {
      const image = target.getByRole('img', { name: 'Live gameplay capture' });
      await image.waitFor();
      const read = () => image.evaluate(el => el instanceof HTMLCanvasElement ? el.dataset.frame : 'fallback');
      const first = await until(name + ' initial frame', read);
      assert.notEqual(first, 'fallback', name + ' fell back to image URLs');
      await until(name + ' fresh frame', async () => {
        const next = await read();
        assert.notEqual(next, 'fallback', name + ' lost the shared frame');
        return next && next !== first;
      });
      log(name);
    };
    let recorded = false, stopped = false, detached = false, returned = false;
    const recordAt = Math.floor(seconds * .65), endRecord = recordAt + Math.min(10, Math.floor(seconds * .12));
    for (let i = 0; i <= seconds; i++) {
      await wait(Math.max(0, started + i * 1000 - performance.now()));
      if (i === Math.floor(seconds * .2)) {
        await command('vision.start', { loadModel: false });
        await until('capture', async () => (await snapshot()).vision.status.session?.frames > 0);
        const preview = page.getByRole('img', { name: 'Live gameplay capture' });
        await preview.waitFor();
        const surface = await until('first visible frame', () => preview.evaluate(element => element instanceof HTMLCanvasElement
          ? (element.dataset.frame && element.width > 100 && 'canvas') : (element.complete && element.naturalWidth > 100 && 'image')));
        log('surface', { surface });
        phase = 'capture';
        lastCapture = performance.now();
      }
      if (i === recordAt) {
        await command('vision.diagnosticStart');
        phase = 'record';
      }
      if (i === endRecord) {
        await command('vision.diagnosticStop');
        phase = 'capture-after';
        stopped = true;
      }
      if (i === Math.floor(seconds * .82)) {
        await button('Detach').click();
        viewer = await until('detached viewer', () => pages().find(p => p.url().endsWith('?surface=gameplay')));
        await viewer.getByRole('img', { name: 'Live gameplay capture' }).waitFor();
        await checkPreview(viewer, 'viewer-sharing');
        detached = true; phase = 'detached';
      }
      if (i === Math.floor(seconds * .92)) {
        await viewer.getByRole('button', { name: 'Bring back', exact: true }).click();
        await until('reattachment', () => viewer.isClosed());
        await checkPreview(page, 'restored-sharing');
        returned = true; phase = 'reattached';
      }
      const s = await snapshot(), x = s.vision.xbox, v = s.vision.status, stream = x.statistics;
      assert(x.connected && stream && !v.output?.armed);
      const now = performance.now(), p = v.performance, session = v.session, r = v.diagnosticRecording;
      if (stream.renderedFrames > (oldVideo ?? 0)) lastAdvance = now;
      if (stream.decodedAudioBuffers > (oldAudio ?? 0)) lastAudio = now;
      oldVideo = stream.renderedFrames; oldAudio = stream.decodedAudioBuffers;
      assert(now - lastAdvance < 6000 && now - lastAudio < 6000, 'Video or decoded audio stopped advancing.');
      if (phase !== 'playback') {
        assert(session?.running && !p?.armed);
        if (session.frames > oldFrames) lastCapture = now;
        oldFrames = session.frames;
        assert(now - lastCapture < 6000, 'Capture stopped advancing.');
      }
      recorded ||= r?.storedFrames > 0;
      if (stopped && i === seconds) assert(r?.isFinalized && !r.failed && !r.isRecording && r.storedFrames > 0);
      log('sample', { i, phase, elapsedMs: now - started, width: stream.width, height: stream.height,
        rendered: oldVideo, buffers: oldAudio, decoder: stream.videoDecoder, conversion: stream.colorConversion,
        memory: stream.videoMemory, renderDrops: stream.renderDroppedFrames, decoderDrops: stream.framesDropped,
        lost: stream.packetsLost, loss: stream.packetLossPercent, fps: stream.decodedFps, decodeMs: stream.decodeMs,
        jitterMs: stream.jitterMs, bufferMs: stream.jitterBufferMs, rttMs: stream.rttMs,
        captureFrames: session?.frames, droppedObservations: session?.droppedFrames,
        frameAgeP95: p?.frameAge?.p95Ms, processingP95: p?.processing?.p95Ms,
        readbackP95: p?.captureReadback?.p95Ms, deadlines: p?.missedDeadlines,
        releases: p?.automatedReleases, writes: stream.controllerWrites?.accepted, inputChanges: stream.controllerStateChanges,
        recordedFrames: r?.storedFrames, lostRecording: r?.droppedFrames, finalized: r?.isFinalized,
        controller: x.controllerConnected, output: s.controller.status.outputActive });
      if (i % 60 === 0) console.log('Media', route, i, phase, 'rendered', oldVideo, 'audio', oldAudio, 'captured', oldFrames);
    }
    assert(detached && returned && stopped && recorded && oldFrames > 0);
    if (failure === 'outage') {
      // Deliberately terminate only this in-process WebRTC sender.
      fs.writeFileSync(path.join(root, 'fixture-cut'), '', { flag: 'wx' });
      const cut = performance.now();
      log('cut');
      await until('media loss to release player', async () => {
        const s = await snapshot();
        return !s.vision.xbox.connected && !s.vision.xbox.statistics && !s.vision.status.session?.running;
      }, 40000);
      const releaseMs = performance.now() - cut;
      log('released-on-loss', { elapsedMs: releaseMs });
      await page.getByRole('img', { name: 'Live gameplay capture' }).waitFor({ state: 'hidden' });
      assert(releaseMs < 15000, 'Loss handling exceeded 15 seconds.');
      fs.unlinkSync(path.join(root, 'fixture-cut'));
      const fresh = await connect();
      assert(!(await snapshot()).vision.status.session?.running, 'Loss automatically restarted capture.');
      await command('vision.start', { loadModel: false });
      await checkPreview(page, 'reconnect-sharing');
      const progress = await until('new media progress', async () => {
        const state = (await snapshot()).vision, stream = state.xbox.statistics;
        assert(!state.status.output?.armed);
        const frames = state.status.session?.frames;
        if (frames > 30 && stream?.renderedFrames > fresh.renderedFrames && stream.decodedAudioBuffers > fresh.decodedAudioBuffers)
          return { frames, rendered: stream.renderedFrames, buffers: stream.decodedAudioBuffers };
      }, 8000);
      log('reconnect-progress', progress);
    }
    await command('app.stopAll');
    await until('full disconnect', async () => {
      const s = await snapshot();
      return !s.vision.status.session?.running && !s.vision.xbox.connected && !s.vision.xbox.statistics;
    });
    log('stopped');
    verified = false;
  } finally {
    if (verified) {
      await invoke(page, 'vision.diagnosticStop').catch(() => {});
      await invoke(page, 'app.stopAll').catch(() => {});
    }
    await browser.close();
  }
})().catch(error => {
  const location = /PlaybackRun\.cjs:(\d+):/.exec(error.stack ?? '')?.[1];
  log('failed', { location, kind: error.name });
  console.error(error.message);
  process.exitCode = 1;
});
