import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

// The full publisher calls the asset build itself. CI builds standalone packages.
if (process.platform === 'win32' && process.env.CI !== 'true' && process.env.STUDIO_LOCAL_STAGE !== '1') {
  const gate = fileURLToPath(new URL('./Sync-StudioBuild.ps1', import.meta.url));
  execFileSync('pwsh.exe', ['-NoProfile', '-File', gate], { stdio: 'inherit' });
}
