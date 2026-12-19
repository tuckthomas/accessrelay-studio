// Device-free browser acceptance for a recording produced by --diagnostic-recording.
const { chromium } = require('../../src/AccessRelayStudio/DesktopUi/node_modules/@playwright/test');
const fs = require('node:fs');
const path = require('node:path');
const { pathToFileURL } = require('node:url');

(async () => {
  const parent = path.resolve(process.argv[2] || 'artifacts/DiagnosticRecordingEvidence');
  const directory = fs.readdirSync(parent).sort().reverse().map(name => path.join(parent, name)).find(folder => {
    const report = path.join(folder, 'diagnostic.json');
    return fs.existsSync(path.join(folder, 'review.html')) && fs.existsSync(report) && JSON.parse(fs.readFileSync(report)).context.plugin === 'fixture';
  });
  if (!directory) throw Error('Run the native diagnostic recording checks first.');
  const browser = await chromium.launch({ headless: true, channel: 'msedge' });
  try {
    const page = await browser.newPage({ viewport: { width: 1200, height: 1000 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.goto(pathToFileURL(path.join(directory, 'review.html')).href);
    await page.locator('#folder').setInputFiles(directory);
    await page.getByText('Original captured pixels. Outline shows the detector’s meter region.').waitFor();
    if (!await page.locator('#message').textContent().then(text => text.includes('Fill velocity is not yet reliable.')))
      throw Error('Viewer lost the recorded detection decision.');
    if (!await page.locator('#details').textContent().then(text => text.includes('-32768') && text.includes('57.0%')))
      throw Error('Viewer lost physical stick or fill values.');
    const size = await page.locator('#image').evaluate(canvas => [canvas.width, canvas.height]);
    if (size.join(',') !== '16,12') throw Error('Viewer did not decode native image dimensions.');
    await page.screenshot({ path: path.join(parent, 'diagnostic-viewer.png'), fullPage: true });
    await page.setViewportSize({ width: 480, height: 900 });
    if (await page.evaluate(() => document.documentElement.scrollWidth > innerWidth))
      throw Error('Diagnostic viewer overflows a narrow window.');
    if (errors.length) throw Error(errors.join('\n'));
    console.log('SUCCESS Offline diagnostic viewer: local folder loading, lossless image decoding, detection/input alignment and narrow layout.');
    if (process.argv[3]) {
      const root = path.resolve(process.argv[3]);
      const clips = fs.readdirSync(root).sort().reverse().map(name => path.join(root, name)).find(folder => {
        const manifest = path.join(folder, 'diagnostic.json');
        return fs.existsSync(manifest) && JSON.parse(fs.readFileSync(manifest)).clips?.length === 3;
      });
      if (!clips) throw Error('Run the offline shot clip checks first.');
      await page.goto(pathToFileURL(path.join(clips, 'review.html')).href);
      await page.locator('#folder').setInputFiles(clips);
      await page.waitForFunction(() => document.querySelector('video').readyState >= 2);
      if (await page.locator('#shot option').count() !== 3 || !(await page.locator('#result').textContent()).includes('Lost meter.'))
        throw Error('Clip selection or cancellation data missing.');
      await page.locator('#next').click();
      await page.waitForFunction(() => document.querySelector('video').currentTime > 0.099);
      if (!(await page.locator('#position').textContent()).includes('Frame 3 · -200.00 ms from press'))
        throw Error('Frame stepping lost synchronization.');
      await page.locator('#shot').selectOption('2');
      await page.waitForFunction(() => document.querySelector('video').readyState >= 2 && document.querySelector('#position').textContent.includes('Frame 6 ·'));
      if (!(await page.locator('#result').textContent()).includes('No confirmed feedback')) throw Error('Previous result leaked into shot 2.');
      await page.locator('video').evaluate(async element => { element.muted = true; await element.play(); });
      await page.waitForFunction(() => Number(document.querySelector('#seek').value) > 1);
      await page.locator('video').evaluate(element => element.pause());
      if (await page.evaluate(() => document.documentElement.scrollWidth > innerWidth || getComputedStyle(document.querySelector('#overlay')).backgroundColor !== 'rgba(0, 0, 0, 0)'))
        throw Error('Shot playback is obscured or overflows the narrow layout.');
      if (errors.length || await page.locator('#error').textContent()) throw Error(errors.join('\n') || await page.locator('#error').textContent());
      console.log('SUCCESS Offline shot viewer loaded, stepped and played overlapping clips with separate results.');
    }
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
