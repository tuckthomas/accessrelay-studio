import { useState } from 'react';
import { Button, Card, Disclosure, Field, Icon, KeyValueList, Notice, SectionHeader, Select, SelectOption, StatusText, Tabs, type PageProps } from '../ui';
import { PoseSettings } from './settings/PoseSettings';
import { ObjectSettings } from './settings/ObjectSettings';
import { DiagnosticsSettings } from './settings/DiagnosticsSettings';
import { RecordingSettings } from './settings/RecordingSettings';
import { TrainingJobsPanel } from './TrainingJobsPanel';
import { AssistantPanel } from './AssistantPanel';
import { AiProvidersSettings } from './settings/AiProvidersSettings';
import { NarrationPanel } from './NarrationPanel';
import { AppearanceSettings } from './settings/AppearanceSettings';
import { StreamOverlaySettings } from './settings/StreamOverlaySettings';
import { NotificationSettings } from './settings/NotificationSettings';
import { ChangeLog } from './settings/ChangeLog';

export type SettingsTab = 'general' | 'notifications' | 'devices' | 'pose' | 'recording' | 'diagnostics' | 'assistant' | 'ai' | 'updates';
const settingsTabs: { id: SettingsTab; label: string }[] = [
  { id: 'general', label: 'General' }, { id: 'notifications', label: 'Notifications' },
  { id: 'devices', label: 'Devices' }, { id: 'pose', label: 'Pose Estimation' }, { id: 'recording', label: 'Recording' },
  { id: 'diagnostics', label: 'Diagnostics' }, { id: 'assistant', label: 'Assistant' }, { id: 'ai', label: 'AI Providers' }, { id: 'updates', label: 'Updates and About' },
];

export function SettingsPage({ state, command, llmCommand, tab, onTab, openSwitchNavigation, openCapture, openThemes, openLanguageModels }: PageProps & {
  tab: SettingsTab; onTab: (tab: SettingsTab) => void; openSwitchNavigation?: () => void; openCapture?: () => void; openThemes?: () => void;
  llmCommand?: (action: string, args?: any) => Promise<any>; openLanguageModels?: () => void;
}) {
  const [result, setResult] = useState(''); const [busy, setBusy] = useState('');
  const run = async (action: string) => { setBusy(action); setResult(''); try { const value = await command(action); setResult(typeof value === 'string' ? value : value?.message || 'Done.'); } catch {} finally { setBusy(''); } };
  const updates = state.studioUpdate;
  async function pauseDevelopment(paused: boolean) {
    setBusy('developmentUpdates');
    try { await command('developmentUpdatesPaused', { paused }); }
    catch { /* The shared command handler reports host errors. */ }
    finally { setBusy(''); }
  }
  const driver = state.driverAvailable ?? state.controller?.driverAvailable;
  return <div className="page-stack">
    <SectionHeader title="Settings" />
    <Tabs ariaLabel="Settings" value={tab} onChange={value => onTab(value as SettingsTab)} items={settingsTabs} />
    {tab === 'notifications' && state.notifications && <NotificationSettings notifications={state.notifications} command={command} />}
    {tab === 'general' && <>
      <AppearanceSettings themes={state.themes} openThemes={openThemes} />
      <StreamOverlaySettings value={state.streamOverlay} command={command} />
      <NarrationPanel initial={state.narration} live={state.narrationStatus} command={command} />
      <div className="split-grid">
        <Card title="Switch and controller navigation" description="Navigate Studio with one or two switches. F8 starts or stops scanning; Escape stops it.">
          <div className="stack">
            <div className="card-footer-bar">
              <span className="saved-note">Shortcut: F8 / Escape</span>
              <Button onClick={openSwitchNavigation}>Switch navigation</Button>
            </div>
          </div>
        </Card>
        <Card title="Your saved work" description="Open the folders containing your local setups and voices.">
          <div className="stack">
            <p className="subtle">Training clips are saved in the folder you choose when recording.</p>
            <div className="card-footer-bar">
              <div className="row">
                <Button onClick={() => void run('openProfilesFolder')}><Icon name="folder" size={18} />Controller profile folder<Icon name="arrowUpRight" size={16} /></Button>
                <Button onClick={() => void run('openVoiceProfilesFolder')}><Icon name="folder" size={18} />Voice profile folder<Icon name="arrowUpRight" size={16} /></Button>
              </div>
            </div>
          </div>
        </Card>
      </div>
    </>}
    {tab === 'devices' && <div className="split-grid">
      <Card title="Virtual devices" description="Connect your controller and microphone to other Windows applications.">
        <div className="stack">
          <p className="subtle">{driver ? 'The virtual device driver is installed. Controller and voice output can start from their pages.' : 'Install the bundled driver once to enable virtual controller and microphone output. Windows will show its administrator approval prompt.'}</p>
          {result && <Notice tone="success">{result}</Notice>}
          <div className="card-footer-bar">
            <span className="saved-note">{driver ? 'Driver installed' : 'Setup required'}</span>
            <div className="row">
              {!driver && <Button variant="primary" busy={busy === 'installDriver'} onClick={() => void run('installDriver')}><Icon name="download" size={17} />Install device driver</Button>}
              <Button busy={busy === 'probeOutput'} onClick={() => void run('probeOutput')}><Icon name="refresh" size={17} />Check controller output</Button>
            </div>
          </div>
        </div>
      </Card>
      <Card title="Direct Xbox Remote Play">
        <Field label="Capture color conversion" hint="Applies the next time you connect to your Xbox.">
          <Select value={state.xboxCpuConversion ? 'cpu' : 'auto'} disabled={busy === 'xboxColorConversionSet'}
            onValueChange={async mode => {
              setBusy('xboxColorConversionSet');
              try { await command('xboxColorConversionSet', { forceCpu: mode === 'cpu' }); } catch {} finally { setBusy(''); }
            }}>
            <SelectOption value="auto">Automatic (GPU when available)</SelectOption>
            <SelectOption value="cpu">CPU</SelectOption>
          </Select>
        </Field>
      </Card>
    </div>}
    {tab === 'pose' && <><PoseSettings command={command} /><ObjectSettings command={command} /></>}
    {tab === 'recording' && <RecordingSettings openCapture={openCapture} />}
    {tab === 'diagnostics' && <DiagnosticsSettings command={command} />}
    {tab === 'assistant' && <>
      <AssistantPanel initial={state.assistant} command={command} />
      <Disclosure title="Training jobs"><TrainingJobsPanel initial={state.assistant} command={command} /></Disclosure>
    </>}
    {tab === 'ai' && llmCommand && <AiProvidersSettings command={llmCommand} openLanguageModels={openLanguageModels} />}
    {tab === 'updates' && <>
      {updates?.phase === 'local' ? <Card title="Studio updates" description="Builds from the source files saved on this PC, including uncommitted changes.">
        <div className="stack">
          <KeyValueList items={[
            { label: 'Update channel', value: 'Local build' },
            { label: 'Installed commit', value: updates.commit?.slice(0, 9) || 'Local changes', mono: true },
            ...(updates.available ? [{ label: 'Newer commit', value: updates.available.commit.slice(0, 9), mono: true }] : []),
          ]} />
          <StatusText live>{updates.message}</StatusText>
          <div className="row">
            <Button busy={updates.localUpdating} onClick={() => void command('updateLocalStudio').catch(() => {})}>
              {!updates.localUpdating && <Icon name="refresh" size={16} />}Update and restart Studio
            </Button>
          </div>
        </div>
      </Card> : updates && <Card title="Studio updates" description={updates.development
        ? 'This installation follows successful builds from main. Studio verifies each build with GitHub and installs it when you close the app.'
        : 'Studio checks for signed Windows releases automatically. Updates install after you close Studio.'}>
        <div className="stack">
          {updates.development && <KeyValueList items={[
            { label: 'Update channel', value: 'Development · main' },
            { label: 'Installed commit', value: updates.commit?.slice(0, 9) || 'Unavailable', mono: true },
          ]} />}
          <StatusText live tone={updates.phase === 'retry' ? 'warning' : 'ink'}>{updates.message}</StatusText>
          <div className="row">
            <Button onClick={() => void command('checkStudioUpdate').catch(() => {})}
              disabled={!!updates.paused || ['checking', 'downloading', 'ready', 'disabled', 'paused'].includes(updates.phase)}>
              <Icon name="refresh" size={16} />Check for Studio updates
            </Button>
            {updates.development && <Button busy={busy === 'developmentUpdates'} disabled={!!busy}
              onClick={() => void pauseDevelopment(!updates.paused)}>
              {updates.paused ? 'Resume development updates' : 'Pause development updates'}
            </Button>}
          </div>
        </div>
      </Card>}
      <Card title="About this Studio" description="A local workspace for controller input, gameplay capture and voice.">
        <div className="stack">
          <KeyValueList items={[
            { label: 'Installed build', value: state.version || 'Local build' },
            { label: 'Platform', value: state.platform || 'Windows x64' },
            { label: 'Interface', value: 'Local desktop interface' },
          ]} />
          <ChangeLog command={command} />
          <p className="subtle">Experimental vision: Capture and evidence collection are available. Automatic assistance still requires a compatible model and validated timing evidence.</p>
          <Disclosure title="Storage and application details">
            <KeyValueList items={[
              { label: 'Controller profiles', value: state.profileDirectory || state.controller?.profileDirectory || 'Not available', mono: true },
              { label: 'Application folder', value: state.appDirectory || 'Not available', mono: true },
            ]} />
          </Disclosure>
        </div>
      </Card>
    </>}
  </div>;
}
