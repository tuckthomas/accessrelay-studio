// Called only after Verify-PlayerHandoff has checked the local playback fixture,
// its private profile directory and the WebView child process.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { createHash } = require('node:crypto');

module.exports = async ({ root, home, page, button, select, flag, check, snapshot, until, connect, invoke }) => {
  const packs = path.join(root, 'GamePacks');
  const versions = fs.readdirSync(packs).map(name => name.split('@')[1]).sort((a, b) => a.localeCompare(b, 'en', { numeric: true }));
  const version = versions.at(-1);
  const manifest = fs.readFileSync(path.join(packs, 'nba2k27@' + version, 'pack.json'));
  const digest = createHash('sha256').update(manifest).digest('hex');
  const ui = home.gamePlugins.find(item => item.id === 'nba2k27');
  assert.equal(ui.version, version);
  assert.equal(ui.uiModule.toLowerCase(), 'https://plugins.accessrelay.test/plugins/nba2k27/' + digest + '/ui/index.js');
  assert(home.controller.trainerPacks.some(pack => pack.manifest.id === 'nba2k27' && pack.manifest.version === version));
  const vision = async predicate => until(async () => {
    const s = await snapshot();
    const v = s.vision;
    assert(!s.controller.status.outputActive && !v.xbox.controllerConnected && !v.status.output?.armed);
    return predicate(v) && v;
  });
  const field = name => page.getByRole('textbox', { name, exact: true });
  const preset = () => page.getByRole('heading', { name: 'Profile presets', exact: true });
  console.log('Checked NBA ' + version + ' runtime, trainer and UI against ' + versions.length + ' installed versions.');
  flag('unavailable', true);
  await select('Capture source', 'Direct Xbox Remote Play');
  await page.getByText(/simulated network is unavailable|Xbox could not be reached/).first().waitFor();
  flag('unavailable', false);
  await button('Add-Ons').click();
  await button('Open NBA 2K27').click();
  await preset().waitFor();
  assert(await page.evaluate(url => performance.getEntriesByType('resource').some(r => r.name === url), ui.uiModule));
  const current = await check(x => x.direct && x.consoleId && x.consoles.length === 1);
  assert(!current.connected && await button('Connect Xbox').isEnabled());
  await button('Back to Add-Ons').click();
  await button('Open NBA 2K27').click();
  await preset().waitFor();
  assert.equal((await check(x => !!x.consoleId)).consoleId, current.consoleId);
  console.log('Recovered automatically in the add-on and retained the selection without connecting.');
  await button('Create shot profile').click();
  for (const [name, value] of [['Shot profile name', 'Verification'], ['Base', 'Sample base'],
    ['Upper release 1', 'First release'], ['Upper release 2', 'Second release'], ['Meter release type / cue', 'Push']]) {
    await field(name).fill(value);
  }
  await button('Save shot profile').click();
  const first = (await vision(v => v.selectedProfile?.name === 'Verification')).selectedProfile;
  assert.equal(first.release2Percent, 50);
  await button('Edit profile').click();
  await field('Shot profile name').fill('Edited practice');
  await page.getByRole('slider', { name: 'Upper release 1 allocation' }).press('ArrowRight');
  await button('Save shot profile').click();
  const edited = await vision(v => v.selectedProfile?.name === 'Edited practice');
  assert.equal(edited.selectedProfile.id, first.id);
  assert.equal(edited.selectedProfile.release2Percent, 49);
  assert.equal(edited.profiles.length, 1);
  console.log('Created a shot profile, edited its blend and saved the original ID.');
  flag('watch-cut', true);
  await connect();
  await check(x => x.connected);
  flag('watch-cut', false);
  await check(x => x.connected && x.statistics?.renderedFrames > 0 && x.statistics.decodedAudioBuffers > 0);
  await button('Start preview').click();
  const capturing = v => v.status.session?.running && v.status.session.frames > 2 && !v.status.busy;
  await vision(capturing);
  console.log('Direct capture and add-on preview are active.');
  await button('Duplicate').click();
  await field('New profile name').fill('Second practice');
  await button('Save copy').click();
  const copy = await vision(v => v.selectedProfile?.name === 'Second practice' && capturing(v));
  assert.notEqual(copy.selectedProfile.id, first.id);
  assert.equal(copy.selectedProfile.release2Percent, 49);
  assert.equal(copy.settings.pluginAssistance.enabled, true);
  await select('Shot profile', 'Edited practice');
  await vision(v => v.selectedProfile?.id === first.id && v.profiles.length === 2 && capturing(v));
  console.log('Duplicated and switched profiles while retaining the live capture.');
  await page.getByText('Diagnostic recording', { exact: true }).click();
  await button('Record diagnostics').click();
  await vision(v => v.status.diagnosticRecording?.isRecording && v.status.diagnosticRecording.storedFrames > 0);
  // A direct bootstrap can see the first stored frame before the status
  // reaches the renderer. Assert the controls on the recording screen.
  await button('Stop diagnostic recording').waitFor();
  assert(await button('Duplicate').isDisabled());
  assert(await page.getByRole('combobox', { name: 'Capture source' }).isDisabled());
  await assert.rejects(invoke('vision.profileSelect', { id: copy.selectedProfile.id, restart: true }),
    /Finish saving the diagnostic recording before changing its setup/);
  await vision(v => v.selectedProfile?.id === first.id && v.status.diagnosticRecording?.isRecording && capturing(v));
  await button('Stop diagnostic recording').click();
  const completed = await vision(v => v.status.diagnosticRecording?.isFinalized);
  const recording = completed.status.diagnosticRecording;
  assert(!recording.failed && recording.storedFrames > 0);
  const folder = path.relative(path.join(root, 'VisionDiagnostics'), recording.directoryPath);
  assert(folder && !folder.startsWith('..') && !path.isAbsolute(folder));
  console.log('Saved simulated frames in isolation, keeping recording ownership and output off.');
  // A stale picker row or invalid copy name must not interrupt the current capture.
  for (const [action, args] of [
    ['profileSelect', { id: '02461af8-9834-4104-9f05-00c79793582b' }],
    ['profileDuplicate', { id: first.id, name: '   ' }],
  ]) {
    await assert.rejects(invoke('vision.' + action, { ...args, restart: true }));
    const unchanged = (await snapshot()).vision;
    assert(unchanged.status.session?.running && unchanged.selectedProfile.id === first.id,
      'Rejected ' + action + ' stopped an active preview.');
  }
  console.log('Rejected stale selections and empty copy names without interrupting the preview.');
  for (const action of ['profileSelect', 'profileDuplicate']) {
    if (action === 'profileDuplicate') {
      await button('Start preview').click();
      await vision(capturing);
    }
    flag('hold-scan', true);
    const switching = invoke('vision.' + action, { id: copy.selectedProfile.id, restart: true, name: 'Saved before Stop' })
      .then(() => null, error => error);
    try {
      await until(() => fs.existsSync(path.join(root, 'fixture-scanning')));
      await invoke('vision.stop');
    } finally { flag('hold-scan', false); }
    const result = await switching;
    if (result) assert.match(result.message, /cancel|stopped/i);
    const afterStop = await vision(v => !v.status.stopping && !v.status.busy);
    assert(!afterStop.status.session?.running, action + ' restarted preview after Stop.');
    assert(afterStop.xbox.connected && !afterStop.status.output?.armed);
    assert.equal(afterStop.selectedProfile.name, action === 'profileSelect' ? 'Second practice' : 'Saved before Stop');
    console.log('Stop cancelled the pending ' + action + ' preview restart without disconnecting the player.');
  }
  // Drop the media sender during a real recording while the local service
  // still answers. No retries or clicks until playback has actually ended.
  const reports = await invoke('app.diagnostics.state');
  assert(reports.verification && !reports.enabled && !reports.failure);
  await invoke('app.diagnostics.retention', { enabled: true });
  await button('Start preview').click();
  await vision(capturing);
  await invoke('vision.diagnosticStart');
  const beforeLoss = await vision(v => v.status.diagnosticRecording?.isRecording &&
    v.status.diagnosticRecording.storedFrames > 1);
  assert.notEqual(beforeLoss.status.diagnosticRecording.directoryPath, recording.directoryPath);
  flag('cut', true);
  try {
    const stopped = await vision(v => !v.xbox.connected && !v.xbox.closing && !v.xbox.statistics &&
      !v.status.session?.running && !v.status.stopping && v.status.diagnosticRecording?.isFinalized);
    const saved = stopped.status.diagnosticRecording;
    assert.equal(stopped.xbox.consoleId, current.consoleId);
    assert.equal(stopped.selectedProfile.id, beforeLoss.selectedProfile.id);
    assert.equal(saved.directoryPath, beforeLoss.status.diagnosticRecording.directoryPath);
    assert(!saved.failed && saved.storedFrames >= beforeLoss.status.diagnosticRecording.storedFrames);
    assert.match(stopped.xbox.message, /choose connect/i);
    console.log('Sender loss finalized the current recording, stopped capture and kept profile and console.');
  } finally { flag('cut', false); }
  const retained = await invoke('app.diagnostics.state');
  assert.equal(retained.failure, true, 'Unexpected playback loss did not produce the opted-in failure report.');
  const readFailure = async () => {
    const report = await invoke('app.diagnostics.preview', { kind: 'failure' });
    assert.equal(report.recipient, null);
    const data = JSON.parse(report.json);
    assert.equal(data.schema, 2);
    assert.equal(data.kind, 'failure');
    assert.equal(data.interfaceFailures, 0);
    assert.equal(data.lastFailure, null);
    assert.equal(data.playback.interruptions, 1);
    assert(['mediaStalled', 'connectionLost', 'channelAssociation', 'channelSend', 'channelTransport', 'media']
      .includes(data.playback.lastInterruption));
    assert.deepEqual(Object.keys(data.playback).sort(), ['interruptions', 'lastInterruption']);
    assert(!report.json.includes('practice') && !report.json.includes('fixture'));
    await invoke('app.diagnostics.dismiss', { id: report.id });
    return report.json;
  };
  const original = await readFailure();
  console.log('Reviewed the local playback report:', JSON.parse(original).playback.lastInterruption);
  await connect();
  await check(x => x.connected && x.statistics?.renderedFrames > 0 && x.statistics.decodedAudioBuffers > 0);
  const resumed = (await snapshot()).vision;
  assert(!resumed.status.session?.running && !resumed.status.diagnosticRecording?.isRecording);
  assert.equal(resumed.selectedProfile.id, beforeLoss.selectedProfile.id);
  await button('Start preview').click();
  await vision(capturing);
  await button('Stop All').click();
  await vision(v => !v.xbox.closing && !v.xbox.connected && !v.xbox.statistics && !v.status.session?.running);
  assert.equal(await readFailure(), original, 'Stop All replaced the last failure.');
  await button('Settings').click();
  await button('Review last failure').click();
  const dialog = page.getByRole('dialog', { name: 'Review diagnostic report' });
  await dialog.getByText('Remote Play interruptions', { exact: true }).waitFor();
  assert.equal(await dialog.getByLabel('Report contents').textContent(), original);
  assert.equal(await button('Open email draft').count(), 0);
  await dialog.getByRole('button', { name: 'Cancel' }).click();
  await invoke('app.diagnostics.retention', { enabled: false });
  const cleared = await invoke('app.diagnostics.state');
  assert(!cleared.enabled && !cleared.failure && !cleared.performance);
  console.log('Reconnected without rearming, stopped, reviewed the unchanged report in Settings and cleared it.');
};
