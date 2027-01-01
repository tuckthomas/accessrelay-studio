// Focused native check; refuses the normal installed app's user-data session.
const assert = require('node:assert/strict');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { createRequire } = require('node:module');
const { chromium } = createRequire(path.resolve(__dirname, '../../src/AccessRelayStudio/DesktopUi/package.json'))('@playwright/test');
const arg = name => process.argv[process.argv.indexOf(name) + 1];
const endpoint = arg('--endpoint'), sourceHelper = arg('--source-helper');
assert(process.argv.includes('--endpoint') && ['127.0.0.1', 'localhost'].includes(new URL(endpoint).hostname));
const until = async predicate => {
  const deadline = Date.now() + 15000;
  while (Date.now() < deadline) { const result = await predicate(); if (result) return result; await new Promise(r => setTimeout(r, 100)); }
  throw new Error('The expected native capture-window state did not arrive.');
};
const command = (page, method, params = {}) => page.evaluate(({ method, params }) => new Promise((resolve, reject) => {
  const bridge = window.chrome.webview, id = crypto.randomUUID();
  const timer = setTimeout(() => { bridge.removeEventListener('message', receive); reject(new Error(method + ' timed out')); }, 15000);
  function receive({ data }) {
    if (data.type !== 'response' || data.id !== id) return;
    clearTimeout(timer); bridge.removeEventListener('message', receive);
    data.ok ? resolve(data.result) : reject(new Error(data.error));
  }
  bridge.addEventListener('message', receive); bridge.postMessage({ protocol: 1, id, method, params });
}), { method, params });

const fs = require('node:fs');
const { randomUUID } = require('node:crypto');
const shutdown = process.argv.includes('--shutdown');
const reopen = process.argv.includes('--reopen');
const localPlayer = process.argv.includes('--local-player');
const isolated = shutdown && path.resolve(arg('--data-root'));
const scriptName = 'Verification draft script';
const silence = 'Verification silent reference';

function seedReference() {
  const id = randomUUID(), samples = 30 * 16000;
  const folder = path.join(isolated, 'VoiceProfiles', id.replaceAll('-', ''));
  fs.mkdirSync(folder, { recursive: true });
  const wav = Buffer.alloc(44 + 2 * samples);
  wav.write('RIFF'); wav.writeUInt32LE(wav.length - 8, 4); wav.write('WAVEfmt ', 8);
  wav.writeUInt32LE(16, 16); wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22);
  wav.writeUInt32LE(16000, 24); wav.writeUInt32LE(32000, 28);
  wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34); wav.write('data', 36);
  wav.writeUInt32LE(2 * samples, 40);
  fs.writeFileSync(path.join(folder, 'reference.wav'), wav, { flag: 'wx' });
  fs.writeFileSync(path.join(folder, 'profile.json'), JSON.stringify({ version: 1, name: silence, samples }), { flag: 'wx' });
}

async function prepareShutdown(main, initial) {
  assert(process.argv.includes('--source-helper') && process.argv.includes('--data-root'));
  assert.equal(path.relative(isolated, initial.controller.profileDirectory), 'ControllerProfiles');
  assert.equal(path.relative(isolated, initial.voice.profileDirectory), 'VoiceProfiles');
  assert.equal(initial.controller.status.outputActive, false);
  assert.equal(initial.voice.status.isRunning, false);
  if (!reopen) {
    seedReference();
    await command(main, 'voice.refreshDevices');
    await command(main, 'controller.luaSave', { script: { id: randomUUID(), name: scriptName, source: 'wait(80)' } });
  }
  const state = await command(main, 'app.bootstrap');
  const script = state.controller.activeProfile.luaScripts.find(item => item.name === scriptName);
  assert(script);
  assert.equal((await command(main, 'controller.luaGet', { id: script.id })).source, 'wait(80)');
  assert(!state.controller.activeProfile.bindings.some(binding => binding.luaScriptId === script.id), 'Discarded mapping became active');
  const clip = state.voice.profiles.find(item => item.name === silence);
  assert.equal(clip?.durationMs, 30000);
  await command(main, 'voice.clipOpenProfile', { id: clip.id });
  if (reopen) console.log('PASS saved reference and script survived restart, discarded mapping absent, no output');
}

async function requestClose(main, attempt) {
  const modal = main.getByRole('dialog', { name: 'Close Studio and discard unsaved work?' });
  fs.writeFileSync(path.join(isolated, 'close-' + attempt + '.request'), 'close', { flag: 'wx' });
  await modal.waitFor({ timeout: 8000 });
  assert(await modal.getByRole('button', { name: 'Keep editing' }).isEnabled());
  return modal;
}

async function closeActiveSession(main, viewer) {
  const snapshot = () => command(main, 'app.bootstrap');
  const button = name => main.getByRole('button', { name, exact: true });
  await button('Controller').click();
  const mapping = main.getByRole('combobox', { name: 'What should it do?' });
  await mapping.click();
  await main.getByRole('option', { name: scriptName }).click();
  await until(async () => (await mapping.innerText()).includes(scriptName));
  const draftClose = await requestClose(main, 1);
  await draftClose.getByRole('button', { name: 'Keep editing' }).click();
  await draftClose.waitFor({ state: 'hidden' });
  assert((await mapping.innerText()).includes(scriptName), 'Cancelled close lost draft');
  console.log('PASS native close rejected while mapping was dirty, draft retained');
  await button('Audio & Captions').click();
  await button('Discard changes').click();
  await main.getByLabel('Voice input microphone').waitFor();
  await command(main, 'voice.clipPlay', { positionMs: 0, isolateDialogue: false });
  await until(async () => {
    const audio = (await snapshot()).voice.status;
    if (audio.clipError) throw new Error('Silent reference failed to play');
    return audio.clipPlaying && audio.clipPositionMs > 0;
  });
  await command(main, 'vision.diagnosticStart');
  const first = await until(async () => {
    const status = (await snapshot()).vision.status.diagnosticRecording;
    return status?.isRecording && status.storedFrames > 1 && status;
  });
  const rejected = await requestClose(main, 2);
  await rejected.getByRole('button', { name: 'Keep editing' }).click();
  await rejected.waitFor({ state: 'hidden' });
  await until(async () => (await snapshot()).vision.status.diagnosticRecording.storedFrames > first.storedFrames);
  const after = await snapshot();
  assert(after.gameplayWindow.detached && after.vision.status.session.running && after.voice.status.clipPlaying);
  assert.equal(after.controller.status.outputActive, false);
  assert(!viewer.isClosed());
  if (localPlayer) {
    assert(after.vision.xbox.connected && !after.vision.xbox.controllerConnected);
    assert(after.vision.xbox.statistics.renderedFrames > 1 && after.vision.xbox.statistics.decodedAudioBuffers > 1);
  }
  const confirmed = await requestClose(main, 3);
  console.log('PASS detached capture, diagnostic recording, silent audio remained active through two rejections');
  const closed = [main.waitForEvent('close', { timeout: 15000 }), viewer.waitForEvent('close', { timeout: 15000 })];
  await confirmed.getByRole('button', { name: 'Close and discard' }).click();
  await Promise.all(closed);
  console.log('PASS accepted close retired both windows');
}

(async () => {
  await until(async () => { try { return (await fetch(endpoint + '/json/version')).ok; } catch { return false; } });
  const browser = await chromium.connectOverCDP(endpoint);
  const pages = () => browser.contexts().flatMap(c => c.pages());
  const main = await until(() => pages().find(p => p.url() === 'https://studio.accessrelay.test/index.html'));
  let source, safe = false;
  try {
    const initial = await command(main, 'app.bootstrap');
    assert.equal(initial.settings.isVerification, true, 'Refusing to mutate the normal installed app.'); safe = true;
    if (localPlayer) {
      assert(shutdown && initial.settings.benchmarkTrace);
      assert(fs.existsSync(path.join(initial.settings.appDirectory, 'Fixtures', 'bars-320x180.h264')));
      assert(fs.readFileSync(path.join(initial.settings.appDirectory, 'AccessRelayStudio.dll')).includes('PlaybackFixture'));
    }
    if (shutdown) await prepareShutdown(main, initial);
    await main.getByRole('button', { name: 'Capture', exact: true }).click();
    assert.equal(await main.getByRole('button', { name: 'Record training clip' }).count(), 0);
    await main.getByRole('button', { name: 'Detach', exact: true }).click();
    let viewer = await until(() => pages().find(p => p.url().endsWith('?surface=gameplay')));
    await viewer.getByRole('button', { name: 'Bring back', exact: true }).waitFor();
    assert.equal(await viewer.locator('.sidebar').count(), 0);
    assert.equal((await command(main, 'app.bootstrap')).gameplayWindow.detached, true);
    await command(main, 'app.gameplayDetach');
    assert.equal(pages().filter(p => p.url().endsWith('?surface=gameplay')).length, 1);
    await assert.rejects(command(viewer, 'controller.outputStart'), /unavailable/);
    await assert.rejects(command(viewer, 'vision.start'), /unavailable/);
    await command(main, 'app.themeSet', { theme: 'dark' });
    await until(async () => await viewer.locator('html').getAttribute('data-theme') === 'dark');
    assert.equal((await command(main, 'app.bootstrap')).controller.status.outputActive, false);

    if (process.argv.includes('--source-helper')) {
      assert.equal(path.basename(sourceHelper).toLowerCase(), 'windowsverification.exe');
      if (localPlayer) {
        await command(main, 'vision.captureMode', { id: 'xbox' });
        const xbox = await until(async () => {
          const live = (await command(main, 'app.bootstrap')).vision.xbox;
          return !live.discovering && live.consoleId && live;
        });
        assert.equal(xbox.consoles.length, 1);
        assert.equal(xbox.consoles[0].name, 'Local verification player');
        await command(main, 'vision.xboxConnect');
        const playback = await until(async () => {
          const live = (await command(main, 'app.bootstrap')).vision.xbox;
          return live.connected && live.statistics?.renderedFrames > 0 && live.statistics.decodedAudioBuffers > 0 && live.statistics;
        });
        console.log('PASS local player rendered', playback.renderedFrames, 'video frames and decoded', playback.decodedAudioBuffers, 'silent Opus buffers');
      } else {
      // WGC needs the synthetic source's own visible window.
      source = spawn(sourceHelper, ['--preview-source'], { windowsHide: false, stdio: 'ignore' });
      const captureSource = await until(async () => {
        assert(source.exitCode === null); await command(main, 'vision.sourceRefresh');
        return (await command(main, 'app.bootstrap')).vision.sources.find(s => s.title === 'AccessRelay synthetic preview source');
      });
      await command(main, 'vision.sourceSelect', { id: captureSource.id });
      }
      await command(main, 'vision.start', { loadModel: false });
      await until(async () => await viewer.getByRole('img', { name: 'Live gameplay capture' }).count());
      const seq = (await command(viewer, 'app.bootstrap')).vision.preview.sequence;
      await main.getByRole('button', { name: 'Settings', exact: true }).click();
      await until(async () => (await command(viewer, 'app.bootstrap')).vision.preview.sequence > seq);
      const image = viewer.getByRole('img', { name: 'Live gameplay capture' });
      await until(() => image.evaluate(img => img instanceof HTMLCanvasElement
        ? img.width > 100 && !!img.dataset.frame : img.complete && img.naturalWidth > 100));
      if (await image.evaluate(img => img instanceof HTMLCanvasElement)) {
        const first = await image.evaluate(img => img.dataset.frame);
        await until(() => image.evaluate((img, old) => img instanceof HTMLCanvasElement && !!img.dataset.frame && img.dataset.frame !== old, first));
      }
      await viewer.getByRole('button', { name: 'Bring back', exact: true }).click();
      await until(() => viewer.isClosed());
      assert.equal((await command(main, 'app.bootstrap')).vision.status.session.running, true, 'Reattachment must preserve the session.');
      await main.getByRole('button', { name: 'Capture', exact: true }).click();
      await main.getByRole('img', { name: 'Live gameplay capture' }).waitFor();
      await main.getByRole('button', { name: 'Detach', exact: true }).click();
      viewer = await until(() => pages().find(p => p.url().endsWith('?surface=gameplay')));
      if (shutdown) {
        await closeActiveSession(main, viewer);
        safe = false;
        return;
      }
      await viewer.getByRole('button', { name: 'Stop capture', exact: true }).click();
      await until(async () => !(await command(main, 'app.bootstrap')).vision.status.session.running);
    }
    // A normal application shutdown closes the detached viewer too.
    const mainClosed = main.waitForEvent('close'), viewerClosed = viewer.waitForEvent('close');
    await command(main, 'app.close', { discard: true });
    await Promise.all([mainClosed, viewerClosed]); safe = false;
    console.log('SUCCESS: separate pages, one detached native viewer, restricted bridge, theme sync, shared live capture, reattachment, stop and shutdown.');
  } finally {
    if (safe && !main.isClosed()) { try { await command(main, 'app.stopAll'); await command(main, 'app.gameplayAttach'); } catch {} }
    if (safe && shutdown && !main.isClosed()) { try { await command(main, 'app.close', { discard: true }); } catch {} }
    source?.kill(); await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
